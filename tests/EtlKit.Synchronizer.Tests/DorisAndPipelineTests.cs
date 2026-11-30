using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Doris;
using EtlKit.Synchronizer.Engine.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 单元测试套件：验证 Doris Stream Load 客户端（307 重定向、重试回退、SSRF 拦截、确定性 label 幂等）与 EtlKit 批次数据管道流转。
/// </summary>
public sealed class DorisAndPipelineTests
{
    private static readonly ColumnSchema IdCol = new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true };
    private static readonly ColumnSchema TextCol = new() { Name = "text_val", CanonicalType = CanonicalDataType.String };
    private static readonly ColumnSchema DateCol = new() { Name = "ts", CanonicalType = CanonicalDataType.DateTimeUtc };

    /// <summary>
    /// 测试 Doris Stream Load：FE 307 重定向到 BE 自动保留 Authorization 头并转发 ReadOnlyMemoryContent。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldFollow307Redirect_AndRetainAuthHeader()
    {
        var testHandler = new DelegatingTestHandler(async (req, ct) =>
        {
            if (req.RequestUri!.Port == 8030)
            {
                var redirectResp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirectResp.Headers.Location = new Uri("http://127.0.0.1:8040/api/test_db/test_tbl/_stream_load");
                return redirectResp;
            }

            // BE 8040 接收请求：验证 Authorization 头与内容
            Assert.Equal(8040, req.RequestUri.Port);
            Assert.NotNull(req.Headers.Authorization);
            Assert.Equal("Basic", req.Headers.Authorization.Scheme);

            string body = await req.Content!.ReadAsStringAsync(ct);
            Assert.Contains("Hello Doris", body);

            var okResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        Status = "Success",
                        NumberLoadedRows = 1,
                        NumberFilteredRows = 0,
                        LoadBytes = 100,
                        LoadTimeMs = 15
                    }),
                    Encoding.UTF8,
                    "application/json")
            };
            return okResp;
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);

        var target = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = "127.0.0.1",
            Port = 9030,
            Username = "root",
            DecryptedPassword = "dorisPassword",
            Options = new DriverProfileOptions
            {
                Doris = new DorisDriverOptions { FeHttpPort = 8030, BeHttpPort = 8040 }
            }
        };

        var batch = new RowBatch(
            [IdCol, TextCol],
            [[1L, "Hello Doris"]],
            1,
            64);

        var result = await client.SendBatchAsync(target, "test_db", "test_tbl", batch, "label_123", isUniqueKeyMerge: false);

        Assert.Equal("Success", result.Status);
        Assert.Equal(1, result.NumberLoadedRows);
    }

    /// <summary>
    /// 测试 Doris Stream Load：外部容器 BE 连接超时/失败时，自动回退改写为 feHost:8040 并复用完全相同的确定性 label。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldFallbackToFeHost_WhenBeUnreachable()
    {
        string expectedLabel = DorisStreamLoadClient.BuildDeterministicLabel(Guid.NewGuid(), Guid.NewGuid(), 1);
        var observedLabels = new List<string>();

        var testHandler = new DelegatingTestHandler((req, ct) =>
        {
            if (req.Headers.TryGetValues("label", out var labels))
            {
                observedLabels.Add(labels.Single());
            }

            if (req.RequestUri!.Port == 8030)
            {
                var redirectResp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                // 模拟 FE 返回 Docker 容器内部 IP 172.17.0.2:8040
                redirectResp.Headers.Location = new Uri("http://172.17.0.2:8040/api/test_db/test_tbl/_stream_load");
                return Task.FromResult(redirectResp);
            }

            if (req.RequestUri.Host == "172.17.0.2")
            {
                // 模拟容器内部网络不可达，抛出 SocketException
                throw new SocketException((int)SocketError.ConnectionRefused);
            }

            // 回退到 feHost (10.0.0.5:8040)
            Assert.Equal("10.0.0.5", req.RequestUri.Host);
            Assert.Equal(8040, req.RequestUri.Port);

            var okResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        Status = "Success",
                        NumberLoadedRows = 5,
                        NumberFilteredRows = 0,
                        LoadBytes = 500,
                        LoadTimeMs = 25
                    }),
                    Encoding.UTF8,
                    "application/json")
            };
            return Task.FromResult(okResp);
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);

        var target = new ResolvedConnectionContext
        {
            DataSourceId = Guid.NewGuid(),
            Engine = DbEngine.Doris,
            Host = "10.0.0.5",
            Port = 9030,
            Username = "root",
            DecryptedPassword = "dorisPassword",
            Options = new DriverProfileOptions
            {
                Doris = new DorisDriverOptions
                {
                    FeHttpPort = 8030,
                    BeHttpPort = 8040,
                    ProbeConnectTimeoutMilliseconds = 500
                }
            }
        };

        var batch = new RowBatch([IdCol], [[1L], [2L], [3L], [4L], [5L]], 1, 128);
        var result = await client.SendBatchAsync(target, "test_db", "test_tbl", batch, expectedLabel, isUniqueKeyMerge: false);

        Assert.Equal("Success", result.Status);
        Assert.Equal(5, result.NumberLoadedRows);
        Assert.Equal("DorisStreamLoad:FeHostRewrite", result.RouteStrategyUsed);
        // FE 首跳、容器 BE 探测与 feHost:8040 回退三次请求必须携带完全相同的确定性 label
        Assert.Equal(3, observedLabels.Count);
        Assert.All(observedLabels, lbl => Assert.Equal(expectedLabel, lbl));
    }

    /// <summary>
    /// 测试 Doris Stream Load：拦截云元数据 169.254.169.254 SSRF 重定向。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldBlockSSRFRedirect()
    {
        var testHandler = new DelegatingTestHandler((req, ct) =>
        {
            var redirectResp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            redirectResp.Headers.Location = new Uri("http://169.254.169.254:8040/latest/meta-data/");
            return Task.FromResult(redirectResp);
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);

        var target = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = "10.0.0.5",
            Port = 9030,
            Username = "root",
            DecryptedPassword = "pwd",
            Options = new DriverProfileOptions
            {
                Doris = new DorisDriverOptions { FeHttpPort = 8030, BeHttpPort = 8040 }
            }
        };

        var batch = new RowBatch([IdCol], [[1L]], 1, 32);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendBatchAsync(target, "db", "tbl", batch, "label_ssrf", false));

        Assert.Contains("SSRF", ex.Message);
    }

    /// <summary>
    /// 测试 Doris Stream Load：Label Already Exists 且 ExistingJobStatus == FINISHED 视为幂等成功。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldTreatFinishedLabelAsSuccess()
    {
        var testHandler = new DelegatingTestHandler((req, ct) =>
        {
            var okResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        Status = "Label Already Exists",
                        ExistingJobStatus = "FINISHED",
                        NumberLoadedRows = 10,
                        NumberFilteredRows = 0
                    }),
                    Encoding.UTF8,
                    "application/json")
            };
            return Task.FromResult(okResp);
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);

        var target = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = "127.0.0.1",
            Port = 9030,
            Username = "root",
            DecryptedPassword = "pwd"
        };

        var batch = new RowBatch([IdCol], [[1L]], 1, 32);
        var result = await client.SendBatchAsync(target, "db", "tbl", batch, "idempotent_lbl", false);

        Assert.True(result.IsIdempotentReplay);
        Assert.Equal("Label Already Exists", result.Status);
    }

    /// <summary>
    /// 测试 Doris Stream Load：即使 HTTP 返回 200 OK，当 JSON Status 为 Fail 时抛出 DorisStreamLoadException 并抓取脱敏后的 ErrorURL 诊断摘要。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldThrowWithSanitizedErrorUrlExcerpt_WhenStatusFail()
    {
        const string secretPwd = "DorisUltraSecret#99";
        var testHandler = new DelegatingTestHandler((req, ct) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("error_log", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"Line 42 column mismatch near token {secretPwd}", Encoding.UTF8, "text/plain")
                });
            }

            var failResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        Status = "Fail",
                        Message = $"[DATA_QUALITY_ERROR] auth failed with {secretPwd}",
                        ErrorURL = "http://10.0.0.8:8040/api/_load_error_log?file=error_log_1"
                    }),
                    Encoding.UTF8,
                    "application/json")
            };
            return Task.FromResult(failResp);
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);

        var target = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = "10.0.0.8",
            Port = 9030,
            Username = "root",
            DecryptedPassword = secretPwd,
            Options = new DriverProfileOptions
            {
                Doris = new DorisDriverOptions { FeHttpPort = 8030, BeHttpPort = 8040 }
            }
        };

        var batch = new RowBatch([IdCol], [[1L]], 1, 32);

        var ex = await Assert.ThrowsAsync<DorisStreamLoadException>(() =>
            client.SendBatchAsync(target, "db", "tbl", batch, "fail_lbl_1", false));

        Assert.Equal("Fail", ex.Status);
        Assert.Equal("fail_lbl_1", ex.Label);
        Assert.NotNull(ex.DiagnosticExcerpt);
        Assert.Contains("Line 42 column mismatch", ex.DiagnosticExcerpt);
        // 脱敏校验：明文密码绝不能出现在异常诊断摘要中
        Assert.DoesNotContain(secretPwd, ex.DiagnosticExcerpt);
        Assert.DoesNotContain(secretPwd, ex.Message);
    }

    /// <summary>
    /// 测试 Doris Stream Load：UniqueKey Upsert 模式必须发送合法的 merge_type: APPEND（严禁发送 Doris 拒绝的 UPSERT）。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldSendMergeTypeAppend_WhenUniqueKeyMergeEnabled()
    {
        string? observedMergeType = null;
        var testHandler = new DelegatingTestHandler((req, ct) =>
        {
            if (req.Headers.TryGetValues("merge_type", out var values))
            {
                observedMergeType = values.Single();
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { Status = "Success", NumberLoadedRows = 1, NumberFilteredRows = 0 }),
                    Encoding.UTF8,
                    "application/json")
            });
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);
        var target = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = "127.0.0.1",
            Port = 9030,
            Username = "root",
            DecryptedPassword = "pwd"
        };

        var batch = new RowBatch([IdCol], [[1L]], 1, 32);
        var result = await client.SendBatchAsync(target, "db", "tbl", batch, "lbl_append", isUniqueKeyMerge: true);

        Assert.Equal("Success", result.Status);
        Assert.Equal("APPEND", observedMergeType);
    }

    /// <summary>
    /// 测试 Doris Stream Load：远端 FE 重定向至 127.0.0.1:8040 时不访问客户端本机回环而改写探测 feHost:8040；
    /// 若 feHost:8040 同样不可达则抛出 DorisBeUnreachableException 供上层切换 FE SQL 批量回退。
    /// </summary>
    [Fact]
    public async Task DorisStreamLoadClient_ShouldRewriteRemoteLoopback_AndThrowBeUnreachable_WhenFePortBlocked()
    {
        var requestedHosts = new List<string>();
        var testHandler = new DelegatingTestHandler((req, ct) =>
        {
            requestedHosts.Add(req.RequestUri!.Authority);
            if (req.RequestUri.Port == 8030)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("http://127.0.0.1:8040/api/target/Data/_stream_load");
                return Task.FromResult(redirect);
            }

            // 模拟远端防火墙隔离 :8040
            throw new SocketException((int)SocketError.TimedOut);
        });

        using var httpClient = new HttpClient(testHandler);
        var client = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);
        var target = new ResolvedConnectionContext
        {
            DataSourceId = Guid.NewGuid(),
            Engine = DbEngine.Doris,
            Host = "125.77.172.94",
            Port = 9030,
            Username = "dorisuser",
            DecryptedPassword = "pwd",
            Options = new DriverProfileOptions
            {
                Doris = new DorisDriverOptions { FeHttpPort = 8030, BeHttpPort = 8040, ProbeConnectTimeoutMilliseconds = 500 }
            }
        };

        var batch = new RowBatch([IdCol], [[1L]], 1, 32);
        await Assert.ThrowsAsync<DorisBeUnreachableException>(() =>
            client.SendBatchAsync(target, "target", "Data", batch, "lbl_be_blocked", isUniqueKeyMerge: true));

        // 严禁把请求发往客户端本机 127.0.0.1:8040，必须改写为远端 feHost:8040
        Assert.DoesNotContain("127.0.0.1:8040", requestedHosts);
        Assert.Contains("125.77.172.94:8030", requestedHosts);
        Assert.Contains("125.77.172.94:8040", requestedHosts);
    }

    /// <summary>
    /// 测试 RowNormalizer：Postgres 空字节剥离与 DateTimeKind.Utc 对齐，Oracle 空字符串策略。
    /// </summary>
    [Fact]
    public void RowNormalizer_ShouldNormalizeSpecialEngineTypes()
    {
        var normalizer = new RowNormalizer();
        var targetTableSchema = new TableSchema
        {
            Engine = DbEngine.Postgres,
            TableName = "pg_target",
            Columns =
            [
                new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true },
                new() { Name = "text_val", CanonicalType = CanonicalDataType.String },
                new() { Name = "ts", CanonicalType = CanonicalDataType.DateTimeUtc }
            ]
        };

        var task = new SyncTableTask
        {
            TargetTable = "pg_target"
        };

        var sourceBatch = new RowBatch(
            [IdCol, TextCol, DateCol],
            [[1L, "abc\0def", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)]],
            1,
            64);

        var normalized = normalizer.NormalizeBatch(sourceBatch, task, DbEngine.Postgres, targetTableSchema);

        Assert.Equal("abcdef", normalized.Rows[0][1]); // \0 stripped
        var dt = (DateTime)normalized.Rows[0][2]!;
        Assert.Equal(DateTimeKind.Utc, dt.Kind); // Utc aligned
    }

    /// <summary>
    /// 测试 RowNormalizer 对 Oracle 非空列空字符串采用 ReplaceWithSingleSpace 策略。
    /// </summary>
    [Fact]
    public void RowNormalizer_OracleEmptyStringPolicy_ShouldReplaceWithSpace()
    {
        var normalizer = new RowNormalizer();
        var targetTableSchema = new TableSchema
        {
            Engine = DbEngine.Oracle,
            TableName = "ORA_TARGET",
            Columns =
            [
                new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true },
                new() { Name = "text_val", CanonicalType = CanonicalDataType.String, IsNullable = false }
            ]
        };

        var task = new SyncTableTask
        {
            TargetTable = "ORA_TARGET",
            OracleEmptyStringPolicy = OracleEmptyStringPolicy.ReplaceWithSingleSpace
        };

        var sourceBatch = new RowBatch(
            [IdCol, TextCol],
            [[1L, ""]],
            1,
            32);

        var normalized = normalizer.NormalizeBatch(sourceBatch, task, DbEngine.Oracle, targetTableSchema);
        Assert.Equal(" ", normalized.Rows[0][1]);

        // FailOnEmpty 策略在非空列遇到空字符串时应抛出明确异常
        var failTask = new SyncTableTask
        {
            TargetTable = "ORA_TARGET",
            OracleEmptyStringPolicy = OracleEmptyStringPolicy.FailOnEmpty
        };
        Assert.Throws<InvalidOperationException>(() =>
            normalizer.NormalizeBatch(sourceBatch, failTask, DbEngine.Oracle, targetTableSchema));
    }

    /// <summary>
    /// 测试 EtlKitSyncPipelineRunner 端到端流式运行（支持可配 BatchSize = 1000 / 2000），验证多微批次流转与水位线高水位推进。
    /// </summary>
    [Theory]
    [InlineData(1000, 2500, 3)]
    [InlineData(2000, 2500, 2)]
    public async Task EtlKitSyncPipelineRunner_ShouldStreamBatches_AndAdvanceWatermark(int batchSize, int totalRows, int expectedBatches)
    {
        var fakeReader = new FakeDbSourceReader(totalRows, batchSize);
        var fakeWriter = new FakeDbTargetWriter();

        var fakeDialect = new FakeDbDialectSchemaProvider(new TableSchema
        {
            TableName = "source_tbl",
            Columns = [IdCol, TextCol]
        });

        var fakeSynchronizer = new FakeSchemaSynchronizer();

        var services = new ServiceCollection();
        services.AddKeyedSingleton<IDbSourceReader>(DbEngine.SqlServer, fakeReader);
        services.AddKeyedSingleton<IDbTargetWriter>(DbEngine.SqlServer, fakeWriter);
        services.AddKeyedSingleton<IDbDialectSchemaProvider>(DbEngine.SqlServer, fakeDialect);
        using var sp = services.BuildServiceProvider();

        var runner = new EtlKitSyncPipelineRunner(
            sp,
            fakeSynchronizer,
            new RowNormalizer(),
            NullLogger<EtlKitSyncPipelineRunner>.Instance);

        var source = new ResolvedConnectionContext { Engine = DbEngine.SqlServer, Host = "127.0.0.1", DatabaseName = "src" };
        var target = new ResolvedConnectionContext { Engine = DbEngine.SqlServer, Host = "127.0.0.1", DatabaseName = "dst" };

        var task = new SyncTableTask
        {
            SourceTable = "source_tbl",
            TargetTable = "target_tbl",
            BatchSize = batchSize,
            WatermarkColumn = "id",
            LastWatermarkValue = "0"
        };

        var result = await runner.ExecuteTableSyncAsync(source, target, task);

        Assert.Equal(totalRows, result.RowsRead);
        Assert.Equal(totalRows, result.RowsWritten);
        Assert.Equal(expectedBatches, result.BatchesProcessed);
        Assert.Equal(totalRows.ToString(), result.NewWatermarkValue);
    }

    /// <summary>
    /// 测试 EtlKitSyncPipelineRunner 在流式传输中途触发 CancellationToken 能够快速中止且不吞掉取消异常。
    /// </summary>
    [Fact]
    public async Task EtlKitSyncPipelineRunner_ShouldAbortMidStream_WhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var fakeReader = new FakeDbSourceReader(totalRows: 5000, batchSize: 1000, cancelAfterBatch: 1, ctsToCancel: cts);
        var fakeWriter = new FakeDbTargetWriter();
        var fakeDialect = new FakeDbDialectSchemaProvider(new TableSchema
        {
            TableName = "source_tbl",
            Columns = [IdCol, TextCol]
        });

        var services = new ServiceCollection();
        services.AddKeyedSingleton<IDbSourceReader>(DbEngine.SqlServer, fakeReader);
        services.AddKeyedSingleton<IDbTargetWriter>(DbEngine.SqlServer, fakeWriter);
        services.AddKeyedSingleton<IDbDialectSchemaProvider>(DbEngine.SqlServer, fakeDialect);
        using var sp = services.BuildServiceProvider();

        var runner = new EtlKitSyncPipelineRunner(
            sp,
            new FakeSchemaSynchronizer(),
            new RowNormalizer(),
            NullLogger<EtlKitSyncPipelineRunner>.Instance);

        var source = new ResolvedConnectionContext { Engine = DbEngine.SqlServer, Host = "127.0.0.1", DatabaseName = "src" };
        var target = new ResolvedConnectionContext { Engine = DbEngine.SqlServer, Host = "127.0.0.1", DatabaseName = "dst" };
        var task = new SyncTableTask { SourceTable = "source_tbl", TargetTable = "target_tbl", BatchSize = 1000 };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.ExecuteTableSyncAsync(source, target, task, ct: cts.Token));
    }

    private sealed class DelegatingTestHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegatingTestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    private sealed class FakeDbSourceReader : IDbSourceReader
    {
        private readonly int _totalRows;
        private readonly int _batchSize;
        private readonly int? _cancelAfterBatch;
        private readonly CancellationTokenSource? _ctsToCancel;

        public FakeDbSourceReader(int totalRows, int batchSize, int? cancelAfterBatch = null, CancellationTokenSource? ctsToCancel = null)
        {
            _totalRows = totalRows;
            _batchSize = batchSize;
            _cancelAfterBatch = cancelAfterBatch;
            _ctsToCancel = ctsToCancel;
        }

        public DbEngine Engine => DbEngine.SqlServer;

        public async IAsyncEnumerable<RowBatch> ReadBatchesAsync(
            ResolvedConnectionContext source,
            SyncTableTask task,
            TableSchema sourceSchema,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            long seq = 0;
            for (int offset = 0; offset < _totalRows; offset += _batchSize)
            {
                ct.ThrowIfCancellationRequested();
                seq++;
                int count = Math.Min(_batchSize, _totalRows - offset);
                var rows = new List<object?[]>(count);
                for (int i = 0; i < count; i++)
                {
                    long id = offset + i + 1;
                    rows.Add([id, $"row-{id}"]);
                }

                yield return new RowBatch([IdCol, TextCol], rows, seq, count * 32L);
                if (_cancelAfterBatch.HasValue && seq >= _cancelAfterBatch.Value && _ctsToCancel is not null)
                {
                    await _ctsToCancel.CancelAsync();
                }

                await Task.Yield();
            }
        }
    }

    private sealed class FakeDbTargetWriter : IDbTargetWriter
    {
        public DbEngine Engine => DbEngine.SqlServer;

        public async Task<TargetWriteSummary> WriteBatchesAsync(
            ResolvedConnectionContext target,
            SyncTableTask task,
            TableSchema targetSchema,
            IAsyncEnumerable<RowBatch> batches,
            Action<SyncBatchProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            long written = 0;
            int count = 0;
            await foreach (var b in batches.WithCancellation(ct))
            {
                written += b.RowCount;
                count++;
            }

            return new TargetWriteSummary
            {
                RowsWritten = written,
                BatchesProcessed = count
            };
        }
    }

    private sealed class FakeDbDialectSchemaProvider : IDbDialectSchemaProvider
    {
        private readonly TableSchema _schema;
        public FakeDbDialectSchemaProvider(TableSchema schema) => _schema = schema;
        public DbEngine Engine => DbEngine.SqlServer;
        public string QuoteIdentifier(string identifier) => $"[{identifier}]";
        public string FormatTableName(string? schemaName, string tableName) => tableName;
        public Task<ConnectionTestResult> TestConnectionAsync(ResolvedConnectionContext ctx, CancellationToken ct = default) =>
            Task.FromResult(new ConnectionTestResult { IsSuccess = true });
        public Task<IReadOnlyList<string>> GetDatabasesAsync(ResolvedConnectionContext ctx, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(["master"]);
        public Task<IReadOnlyList<TableSummary>> GetTablesAsync(ResolvedConnectionContext ctx, string? schemaName = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TableSummary>>([]);
        public Task<TableSchema?> InspectTableSchemaAsync(ResolvedConnectionContext ctx, string? schemaName, string tableName, CancellationToken ct = default) =>
            Task.FromResult<TableSchema?>(_schema);
        public Task<TableSchema> InspectQuerySchemaAsync(ResolvedConnectionContext ctx, string querySql, string? virtualTableName = null, CancellationToken ct = default) =>
            Task.FromResult(_schema);
        public Task<long?> GetMaxAutoIncrementValueAsync(ResolvedConnectionContext ctx, string? schemaName, string tableName, string columnName, CancellationToken ct = default) =>
            Task.FromResult<long?>(null);
        public Task<string> GenerateHomogeneousCreateTableDdlAsync(ResolvedConnectionContext sourceConnection, ResolvedConnectionContext targetConnection, TableSchema sourceSchema, string? targetSchemaName, string targetTableName, long? autoIncrementSeed = null, CancellationToken ct = default) =>
            Task.FromResult("CREATE TABLE target_tbl (id bigint)");
        public Task<string> GenerateHeterogeneousCreateTableDdlAsync(ResolvedConnectionContext targetConnection, TableSchema targetSchema, OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability, long? autoIncrementSeed = null, CancellationToken ct = default) =>
            Task.FromResult("CREATE TABLE target_tbl (id bigint)");
        public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(TableSchema desiredTargetSchema, TableSchema existingTargetSchema) =>
            [];
    }

    private sealed class FakeSchemaSynchronizer : ISchemaSynchronizer
    {
        public Task<SchemaSyncPlan> BuildSyncPlanAsync(ResolvedConnectionContext source, ResolvedConnectionContext target, SyncTableTask task, TableSchema? explicitSourceSchema = null, CancellationToken ct = default) =>
            Task.FromResult(new SchemaSyncPlan
            {
                TargetTable = task.TargetTable,
                EffectiveTargetSchema = explicitSourceSchema ?? new TableSchema { TableName = task.TargetTable }
            });

        public Task<SchemaSyncPlan> EnsureTargetSchemaAsync(ResolvedConnectionContext source, ResolvedConnectionContext target, SyncTableTask task, TableSchema? explicitSourceSchema = null, CancellationToken ct = default) =>
            BuildSyncPlanAsync(source, target, task, explicitSourceSchema, ct);
    }
}
