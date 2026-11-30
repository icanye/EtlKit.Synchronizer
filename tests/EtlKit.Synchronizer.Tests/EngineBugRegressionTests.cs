using System.Data;
using System.Data.SqlTypes;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using EtlKit.Synchronizer.Engine.Adapters.Doris;
using EtlKit.Synchronizer.Engine.Adapters.MySql;
using EtlKit.Synchronizer.Engine.Adapters.Oracle;
using EtlKit.Synchronizer.Engine.Adapters.Postgres;
using EtlKit.Synchronizer.Engine.Adapters.SqlServer;
using EtlKit.Synchronizer.Engine.Pipeline;
using EtlKit.Synchronizer.Engine.Schema;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 针对 <c>BUG-ENG-01</c> 至 <c>BUG-ENG-19</c> 的全量回归测试套件，
/// 涵盖 Oracle 两阶段切换、Doris 2PC 与 TCP 探测解耦、5x5 跨库类型往返 Diff、SSRF/SQLi 护栏、水位线绑定及五库读写边界。
/// </summary>
public sealed class EngineBugRegressionTests
{
    private readonly IConnectionStringGuard _guard = new ConnectionStringGuard();

    // =========================================================================
    // BUG-ENG-01: Oracle FullOverwrite 两阶段原子重命名与失败回滚保护
    // =========================================================================

    /// <summary>
    /// 验证 Oracle FullOverwrite 两阶段切换正常路径：live -&gt; backup，staging -&gt; live，随后以 CancellationToken.None 静默清理 backup。
    /// </summary>
    [Fact]
    public async Task BugEng01_OracleTwoPhaseSwap_HappyPath_ShouldRenameLiveToBackup_StagingToLive_ThenDropBackup()
    {
        var executed = new List<(string Sql, bool CanBeCanceled)>();

        await OracleTargetWriter.ExecuteTwoPhaseSwapAsync(
            (sql, token) =>
            {
                executed.Add((sql, token.CanBeCanceled));
                return Task.CompletedTask;
            },
            "\"HR\".\"ORDERS\"",
            "\"HR\".\"ORDERS__stg_11111111\"",
            "\"HR\".\"ORDERS__bak_22222222\"",
            "\"ORDERS\"",
            "\"ORDERS__bak_22222222\"",
            NullLogger.Instance,
            new CancellationTokenSource().Token);

        Assert.Equal(3, executed.Count);
        Assert.Equal("ALTER TABLE \"HR\".\"ORDERS\" RENAME TO \"ORDERS__bak_22222222\"", executed[0].Sql);
        Assert.Equal("ALTER TABLE \"HR\".\"ORDERS__stg_11111111\" RENAME TO \"ORDERS\"", executed[1].Sql);
        Assert.Equal("DROP TABLE \"HR\".\"ORDERS__bak_22222222\" PURGE", executed[2].Sql);
        Assert.False(executed[2].CanBeCanceled, "清理 backup 必须使用 CancellationToken.None");
    }

    /// <summary>
    /// 验证 Oracle FullOverwrite 第二步（staging -&gt; live）失败时：必须立即回滚 backup -&gt; live 且绝不删除 staging。
    /// </summary>
    [Fact]
    public async Task BugEng01_OracleTwoPhaseSwap_WhenStep2Fails_ShouldRollbackBackupToLive_AndNeverDropStaging()
    {
        var executed = new List<string>();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OracleTargetWriter.ExecuteTwoPhaseSwapAsync(
                (sql, token) =>
                {
                    executed.Add(sql);
                    if (sql.Contains("ORDERS__stg_11111111", StringComparison.Ordinal) && sql.Contains("RENAME TO", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("ORA-00054: resource busy");
                    }

                    return Task.CompletedTask;
                },
                "\"HR\".\"ORDERS\"",
                "\"HR\".\"ORDERS__stg_11111111\"",
                "\"HR\".\"ORDERS__bak_22222222\"",
                "\"ORDERS\"",
                "\"ORDERS__bak_22222222\"",
                NullLogger.Instance,
                cts.Token));

        Assert.Equal(3, executed.Count);
        Assert.Equal("ALTER TABLE \"HR\".\"ORDERS\" RENAME TO \"ORDERS__bak_22222222\"", executed[0]);
        Assert.Equal("ALTER TABLE \"HR\".\"ORDERS__stg_11111111\" RENAME TO \"ORDERS\"", executed[1]);
        Assert.Equal("ALTER TABLE \"HR\".\"ORDERS__bak_22222222\" RENAME TO \"ORDERS\"", executed[2]);
        Assert.DoesNotContain(executed, s => s.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 验证 Oracle FullOverwrite 第一步（live -&gt; backup）失败时：仅安全清理 staging，不触碰 live。
    /// </summary>
    [Fact]
    public async Task BugEng01_OracleTwoPhaseSwap_WhenStep1Fails_ShouldOnlyDropStaging()
    {
        var executed = new List<string>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OracleTargetWriter.ExecuteTwoPhaseSwapAsync(
                (sql, token) =>
                {
                    executed.Add(sql);
                    if (sql.StartsWith("ALTER TABLE \"HR\".\"ORDERS\" RENAME TO", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("ORA-00054");
                    }

                    return Task.CompletedTask;
                },
                "\"HR\".\"ORDERS\"",
                "\"HR\".\"ORDERS__stg_11111111\"",
                "\"HR\".\"ORDERS__bak_22222222\"",
                "\"ORDERS\"",
                "\"ORDERS__bak_22222222\"",
                NullLogger.Instance,
                CancellationToken.None));

        Assert.Equal(2, executed.Count);
        Assert.Equal("DROP TABLE \"HR\".\"ORDERS__stg_11111111\" PURGE", executed[1]);
    }

    // =========================================================================
    // BUG-ENG-02: Doris TwoPhaseCommit (_stream_load_2pc) 完整提交与失败中止
    // =========================================================================

    /// <summary>
    /// 验证 Doris 启用 TwoPhaseCommit = true 时，多批次写入后统一调用 _stream_load_2pc (txn_operation: commit) 提交全部 TxnId。
    /// </summary>
    [Fact]
    public async Task BugEng02_DorisTwoPhaseCommit_ShouldCommitAllPreCommittedTxns_OnSuccess()
    {
        var commitTxns = new List<string>();
        long nextTxnId = 9001;

        var handler = new DelegatingTestHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/_stream_load", StringComparison.Ordinal))
            {
                Assert.True(req.Headers.TryGetValues("two_phase_commit", out var tpcVals));
                Assert.Equal("true", tpcVals.Single());
                long txn = nextTxnId++;
                return Task.FromResult(JsonOk(new { TxnId = txn, Status = "Success", NumberLoadedRows = 2, NumberFilteredRows = 0 }));
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/_stream_load_2pc", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Put, req.Method);
                Assert.NotNull(req.Headers.Authorization);
                Assert.Equal("Basic", req.Headers.Authorization.Scheme);
                string txnId = req.Headers.GetValues("txn_id").Single();
                string op = req.Headers.GetValues("txn_operation").Single();
                Assert.Equal("commit", op);
                commitTxns.Add(txnId);
                return Task.FromResult(JsonOk(new { status = "Success", msg = $"transaction [{txnId}] commit successfully" }));
            }

            throw new InvalidOperationException($"Unexpected path: {req.RequestUri}");
        });

        using var httpClient = new HttpClient(handler);
        var streamClient = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);
        var writer = new DorisTargetWriter(_guard, streamClient, NullLogger<DorisTargetWriter>.Instance);

        var target = BuildDorisContext(twoPhaseCommit: true);
        var task = new SyncTableTask { TargetTable = "events", SyncMode = SyncMode.IncrementalAppend };
        var schema = new TableSchema
        {
            Engine = DbEngine.Doris,
            SchemaName = "analytics",
            TableName = "events",
            Columns = [new ColumnSchema { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true }]
        };

        var batches = ToAsyncEnumerable(
            new RowBatch(schema.Columns, [[1L], [2L]], 1, 32),
            new RowBatch(schema.Columns, [[3L], [4L]], 2, 32));

        var summary = await writer.WriteBatchesAsync(target, task, schema, batches);

        Assert.Equal(4, summary.RowsWritten);
        Assert.Equal(2, summary.BatchesProcessed);
        Assert.Equal(["9001", "9002"], commitTxns);
    }

    /// <summary>
    /// 验证 Doris 2PC 写入第 2 批失败时，自动调用 _stream_load_2pc (txn_operation: abort) 中止第 1 批预提交事务；且 2PC 307 重定向同样受 SSRF 校验保护。
    /// </summary>
    [Fact]
    public async Task BugEng02_DorisTwoPhaseCommit_ShouldAbortPreCommittedTxns_OnFailure_AndEnforce307Ssrf()
    {
        var abortedTxns = new List<string>();
        int batchAttempt = 0;

        var handler = new DelegatingTestHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/_stream_load", StringComparison.Ordinal))
            {
                batchAttempt++;
                if (batchAttempt == 1)
                {
                    return Task.FromResult(JsonOk(new { TxnId = 7701L, Status = "Success", NumberLoadedRows = 1, NumberFilteredRows = 0 }));
                }

                return Task.FromResult(JsonOk(new { Status = "Fail", Message = "DATA_QUALITY_ERROR" }));
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/_stream_load_2pc", StringComparison.Ordinal))
            {
                string op = req.Headers.GetValues("txn_operation").Single();
                Assert.Equal("abort", op);
                abortedTxns.Add(req.Headers.GetValues("txn_id").Single());
                return Task.FromResult(JsonOk(new { status = "Success", msg = "aborted" }));
            }

            throw new InvalidOperationException($"Unexpected URI: {req.RequestUri}");
        });

        using var httpClient = new HttpClient(handler);
        var streamClient = new DorisStreamLoadClient(httpClient, NullLogger<DorisStreamLoadClient>.Instance);
        var writer = new DorisTargetWriter(_guard, streamClient, NullLogger<DorisTargetWriter>.Instance);

        var target = BuildDorisContext(twoPhaseCommit: true);
        var task = new SyncTableTask { TargetTable = "events", SyncMode = SyncMode.IncrementalAppend };
        var schema = new TableSchema
        {
            Engine = DbEngine.Doris,
            SchemaName = "analytics",
            TableName = "events",
            Columns = [new ColumnSchema { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true }]
        };

        var batches = ToAsyncEnumerable(
            new RowBatch(schema.Columns, [[1L]], 1, 16),
            new RowBatch(schema.Columns, [[2L]], 2, 16));

        await Assert.ThrowsAsync<DorisStreamLoadException>(() => writer.WriteBatchesAsync(target, task, schema, batches));
        Assert.Equal(["7701"], abortedTxns);

        // 同时验证 2PC 307 重定向至云元数据地址被 SSRF 拦截
        var ssrfHandler = new DelegatingTestHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            resp.Headers.Location = new Uri("http://[::ffff:169.254.169.254]:8040/api/analytics/events/_stream_load_2pc");
            return Task.FromResult(resp);
        });
        using var ssrfHttp = new HttpClient(ssrfHandler);
        var ssrfClient = new DorisStreamLoadClient(ssrfHttp, NullLogger<DorisStreamLoadClient>.Instance);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ssrfClient.CommitTransactionAsync(target, "analytics", "events", 7701));
        Assert.Contains("SSRF", ex.Message);
    }

    // =========================================================================
    // BUG-ENG-03 & BUG-ENG-09: 5x5 Run 1 建表 -> Run 2 Schema Diff 往返一致性
    // =========================================================================

    /// <summary>
    /// 验证所有 5 个目标引擎在 Run 1 异构自动建表后，模拟目标库 Run 2 探查回读再做 GenerateAdditiveAlterDdl，
    /// 全部 16 种跨库类型零阻断、零误判 TypeNarrowingOrMismatch。
    /// </summary>
    [Theory]
    [InlineData(DbEngine.SqlServer)]
    [InlineData(DbEngine.MySql)]
    [InlineData(DbEngine.Doris)]
    [InlineData(DbEngine.Oracle)]
    [InlineData(DbEngine.Postgres)]
    public async Task BugEng03_FiveByFiveRoundTrip_Run1CreateToRun2Diff_ShouldHaveZeroBlockingDiffs(DbEngine targetEngine)
    {
        var normalizer = new RowNormalizer();
        var sourceSchema = new TableSchema
        {
            Engine = targetEngine == DbEngine.SqlServer ? DbEngine.Postgres : DbEngine.SqlServer,
            SchemaName = "src",
            TableName = "all_types",
            Columns =
            [
                new() { Name = "id", Ordinal = 0, CanonicalType = CanonicalDataType.Int16, IsPrimaryKey = true, PrimaryKeyOrdinal = 1, IsAutoIncrement = true },
                new() { Name = "flag", Ordinal = 1, CanonicalType = CanonicalDataType.Boolean },
                new() { Name = "i32", Ordinal = 2, CanonicalType = CanonicalDataType.Int32 },
                new() { Name = "i64", Ordinal = 3, CanonicalType = CanonicalDataType.Int64 },
                new() { Name = "big128", Ordinal = 4, CanonicalType = CanonicalDataType.Int128 },
                new() { Name = "f32", Ordinal = 5, CanonicalType = CanonicalDataType.Float },
                new() { Name = "f64", Ordinal = 6, CanonicalType = CanonicalDataType.Double },
                new() { Name = "amt", Ordinal = 7, CanonicalType = CanonicalDataType.Decimal, Precision = 18, Scale = 4 },
                new() { Name = "short_str", Ordinal = 8, CanonicalType = CanonicalDataType.String, MaxLength = 50, IsNullable = true },
                new() { Name = "long_str", Ordinal = 9, CanonicalType = CanonicalDataType.String, MaxLength = -1, IsNullable = true },
                new() { Name = "raw_bin", Ordinal = 10, CanonicalType = CanonicalDataType.Bytes, IsNullable = true },
                new() { Name = "d_only", Ordinal = 11, CanonicalType = CanonicalDataType.DateOnly, IsNullable = true },
                new() { Name = "t_only", Ordinal = 12, CanonicalType = CanonicalDataType.TimeOnly, IsNullable = true },
                new() { Name = "dt_local", Ordinal = 13, CanonicalType = CanonicalDataType.DateTimeUnspecified, IsNullable = true },
                new() { Name = "dt_utc", Ordinal = 14, CanonicalType = CanonicalDataType.DateTimeUtc, IsNullable = true },
                new() { Name = "uid", Ordinal = 15, CanonicalType = CanonicalDataType.Guid, IsNullable = true },
                new() { Name = "payload", Ordinal = 16, CanonicalType = CanonicalDataType.Json, IsNullable = true }
            ]
        };

        var task = new SyncTableTask
        {
            SourceTable = "all_types",
            TargetTable = "all_types",
            SyncMode = SyncMode.FullOverwrite,
            OracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability
        };

        // Run 1: 推导目标结构并生成异构建表 DDL
        var desired = normalizer.ProjectTargetSchema(sourceSchema, task, targetEngine, "dst");
        var provider = CreateDialectProvider(targetEngine);
        var ctx = new ResolvedConnectionContext { Engine = targetEngine, Host = string.Empty, DatabaseName = "dst", Username = "sa" };
        string ddl = await provider.GenerateHeterogeneousCreateTableDdlAsync(ctx, desired);
        Assert.NotEmpty(ddl);

        // Run 2: 按目标引擎真实的落盘与 InspectTableSchemaAsync 读回映射构造 existingTargetSchema
        var existing = SimulateInspectedTargetSchemaAfterRun1(targetEngine, desired);

        var diffs = provider.GenerateAdditiveAlterDdl(desired, existing);
        Assert.Empty(diffs);
    }

    /// <summary>
    /// 验证 BUG-ENG-09：目标字符串更宽不误判缩窄、Doris 同构 VARCHAR(300) 不 ×3 膨胀、MySQL/Doris 阻断 DECIMAL 精度缩窄。
    /// </summary>
    [Fact]
    public void BugEng09_MySqlAndDorisDiff_ShouldAllowWiderTarget_PreventDoris3xBloat_AndBlockDecimalNarrowing()
    {
        var mysql = new MySqlSchemaProvider(_guard, NullLogger<MySqlSchemaProvider>.Instance);
        var doris = new DorisSchemaProvider(_guard, NullLogger<DorisSchemaProvider>.Instance);

        // 1. 源 VARCHAR(50) -> 既有 MySQL VARCHAR(200) / Doris STRING：目标更宽，应为 0 diffs
        var desiredNarrowStr = new TableSchema
        {
            Engine = DbEngine.MySql,
            SourceEngine = DbEngine.SqlServer,
            TableName = "t",
            Columns = [new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 50 }]
        };
        var existingMySqlWide = new TableSchema
        {
            Engine = DbEngine.MySql,
            TableName = "t",
            Columns = [new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 200, NativeType = "varchar(200)" }]
        };
        Assert.Empty(mysql.GenerateAdditiveAlterDdl(desiredNarrowStr, existingMySqlWide));

        var desiredForDoris = new TableSchema
        {
            Engine = DbEngine.Doris,
            SourceEngine = DbEngine.SqlServer,
            TableName = "t",
            Columns = [new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 50 }]
        };
        var existingDorisString = new TableSchema
        {
            Engine = DbEngine.Doris,
            TableName = "t",
            Columns = [new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = -1, NativeType = "string" }]
        };
        Assert.Empty(doris.GenerateAdditiveAlterDdl(desiredForDoris, existingDorisString));

        // 2. Doris -> Doris 同构同步 VARCHAR(300) -> 0 diffs（绝不再输出 VARCHAR(900)）
        var dorisSource = new TableSchema
        {
            Engine = DbEngine.Doris,
            SourceEngine = DbEngine.Doris,
            TableName = "t",
            Columns = [new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 300, NativeType = "varchar(300)" }]
        };
        var dorisExisting = new TableSchema
        {
            Engine = DbEngine.Doris,
            TableName = "t",
            Columns = [new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 300, NativeType = "varchar(300)" }]
        };
        Assert.Empty(doris.GenerateAdditiveAlterDdl(dorisSource, dorisExisting));

        // 3. MySQL & Doris: 源 DECIMAL(18,4) -> 既有 DECIMAL(10,2) 必须熔断为 TypeNarrowingOrMismatch
        var desiredDec = new TableSchema
        {
            Engine = DbEngine.MySql,
            TableName = "t",
            Columns = [new() { Name = "amount", CanonicalType = CanonicalDataType.Decimal, Precision = 18, Scale = 4 }]
        };
        var existingDecNarrow = new TableSchema
        {
            Engine = DbEngine.MySql,
            TableName = "t",
            Columns = [new() { Name = "amount", CanonicalType = CanonicalDataType.Decimal, Precision = 10, Scale = 2, NativeType = "decimal(10,2)" }]
        };

        var mysqlDiff = Assert.Single(mysql.GenerateAdditiveAlterDdl(desiredDec, existingDecNarrow));
        Assert.True(mysqlDiff.IsDestructive);
        Assert.Equal(SchemaDiffType.TypeNarrowingOrMismatch, mysqlDiff.DiffType);

        var dorisDiff = Assert.Single(doris.GenerateAdditiveAlterDdl(desiredDec, existingDecNarrow));
        Assert.True(dorisDiff.IsDestructive);
        Assert.Equal(SchemaDiffType.TypeNarrowingOrMismatch, dorisDiff.DiffType);
    }

    // =========================================================================
    // BUG-ENG-04: PostgreSQL ID = 0 序列校准 SQL 防止 22023 越界
    // =========================================================================

    [Fact]
    public void BugEng04_PostgresCalibrateSequenceSql_ShouldGuardMaxIdGreaterOrEqualToOne()
    {
        string sql = PostgresTargetWriter.BuildCalibrateSequenceSql("\"public\".\"items\"", "\"id\"");
        Assert.Contains("MAX(\"id\") IS NOT NULL AND MAX(\"id\") >= 1", sql, StringComparison.Ordinal);
        Assert.Contains("setval(seq.seq_name, 1, false)", sql, StringComparison.Ordinal);
    }

    // =========================================================================
    // BUG-ENG-05: Doris 307 SSRF 防护 IPv4-mapped IPv6 与 0.0.0.0 / ::
    // =========================================================================

    [Theory]
    [InlineData("http://[::ffff:169.254.169.254]:8040/latest/meta-data/")]
    [InlineData("http://[::ffff:100.100.100.200]:8040/latest/meta-data/")]
    [InlineData("http://0.0.0.0:8040/api/db/tbl/_stream_load")]
    [InlineData("http://[::]:8040/api/db/tbl/_stream_load")]
    [InlineData("http://[::ffff:127.0.0.1]:8040/api/db/tbl/_stream_load")]
    public void BugEng05_DorisRedirectValidation_ShouldBlockIpv4MappedIpv6AndUnspecifiedAddresses(string maliciousUrl)
    {
        var target = BuildDorisContext(host: "10.0.0.5");
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DorisStreamLoadClient.ValidateAndResolveRedirectUri(new Uri(maliciousUrl), target));
        Assert.True(
            ex.Message.Contains("SSRF", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("环回", StringComparison.Ordinal),
            $"未按安全护栏拦截: {ex.Message}");
    }

    // =========================================================================
    // BUG-ENG-06: ParameterizedFilterSql 防 # 注释截断与 UNION SELECT 注入
    // =========================================================================

    [Theory]
    [InlineData("1=1) #")]
    [InlineData("status = 1 # comment")]
    [InlineData("1=0) UNION SELECT user,authentication_string FROM mysql.user WHERE (1=1")]
    [InlineData("1=1 AND SLEEP(5) = 0")]
    [InlineData("1=1; WAITFOR DELAY '0:0:5'")]
    [InlineData("status = 'a\\' OR 1=1")]
    [InlineData("status = 'unclosed")]
    [InlineData("(a = 1")]
    [InlineData("a = 1)")]
    public void BugEng06_ValidateParameterizedFilterSql_ShouldRejectCommentUnionAndParenBreakout(string maliciousFilter)
    {
        Assert.Throws<ArgumentException>(() => SqlDialectHelper.ValidateParameterizedFilterSql(maliciousFilter));
    }

    [Fact]
    public void BugEng06_ValidateParameterizedFilterSql_ShouldAllowLegitimatePredicates()
    {
        string? safe = SqlDialectHelper.ValidateParameterizedFilterSql(
            "status = 'ACTIVE' AND (amount >= 100 OR tenant_id IN (1, 2, 3)) AND note <> 'it''s ok'");
        Assert.NotNull(safe);
    }

    // =========================================================================
    // BUG-ENG-07: Doris BE TCP 探测与 600s 大载荷 PUT 超时解耦
    // =========================================================================

    [Fact]
    public async Task BugEng07_DorisStreamLoad_ShouldNotAbortSlowPutWithShortProbeTimeout()
    {
        var probedEndpoints = new List<(string Host, int Port)>();
        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            if (req.RequestUri!.Port == 8030)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("http://10.0.0.9:8040/api/db/tbl/_stream_load");
                return redirect;
            }

            // 模拟大微批 PUT 上传耗时（250ms）显著超过配置的短探测超时（60ms），不应被误杀触发降级
            await Task.Delay(250, ct);
            return JsonOk(new { Status = "Success", NumberLoadedRows = 5000, NumberFilteredRows = 0 });
        });

        using var httpClient = new HttpClient(handler);
        var client = new DorisStreamLoadClient(
            httpClient,
            NullLogger<DorisStreamLoadClient>.Instance,
            tcpProbeAsync: (host, port, _, _) =>
            {
                probedEndpoints.Add((host, port));
                return Task.FromResult(true);
            });

        var target = BuildDorisContext(host: "10.0.0.8", probeMs: 60, streamTimeoutSec: 30);
        var batch = new RowBatch([new ColumnSchema { Name = "id", CanonicalType = CanonicalDataType.Int64 }], [[1L]], 1, 64);

        var result = await client.SendBatchAsync(target, "db", "tbl", batch, "lbl_slow_put", isUniqueKeyMerge: false);
        Assert.Equal("Success", result.Status);
        Assert.Equal("DorisStreamLoad:DirectBe", result.RouteStrategyUsed);
        Assert.Single(probedEndpoints);
        Assert.Equal(("10.0.0.9", 8040), probedEndpoints[0]);
    }

    // =========================================================================
    // BUG-ENG-08: 无物理主键 + LogicalKeyColumns 同步既有无主键目标表
    // =========================================================================

    [Fact]
    public async Task BugEng08_SchemaSynchronizer_KeylessTableWithLogicalKey_ShouldNotBlockOrForgePrimaryKey()
    {
        var sourceSchema = new TableSchema
        {
            Engine = DbEngine.SqlServer,
            SchemaName = "dbo",
            TableName = "events",
            Columns =
            [
                new() { Name = "biz_id", Ordinal = 0, CanonicalType = CanonicalDataType.String, MaxLength = 64, IsNullable = true, IsPrimaryKey = false },
                new() { Name = "payload", Ordinal = 1, CanonicalType = CanonicalDataType.String, MaxLength = 200, IsNullable = true, IsPrimaryKey = false }
            ]
        };

        var existingPgTarget = new TableSchema
        {
            Engine = DbEngine.Postgres,
            SchemaName = "public",
            TableName = "events",
            Columns =
            [
                new() { Name = "biz_id", Ordinal = 0, NativeType = "character varying(64)", CanonicalType = CanonicalDataType.String, MaxLength = 64, IsNullable = true, IsPrimaryKey = false },
                new() { Name = "payload", Ordinal = 1, NativeType = "character varying(200)", CanonicalType = CanonicalDataType.String, MaxLength = 200, IsNullable = true, IsPrimaryKey = false }
            ]
        };

        var services = new ServiceCollection();
        services.AddKeyedSingleton<IDbDialectSchemaProvider>(DbEngine.SqlServer, new StubDialectProvider(DbEngine.SqlServer, sourceSchema, new SqlServerSchemaProvider(_guard, NullLogger<SqlServerSchemaProvider>.Instance)));
        services.AddKeyedSingleton<IDbDialectSchemaProvider>(DbEngine.Postgres, new StubDialectProvider(DbEngine.Postgres, existingPgTarget, new PostgresSchemaProvider(_guard, NullLogger<PostgresSchemaProvider>.Instance)));
        using var sp = services.BuildServiceProvider();

        var synchronizer = new SchemaSynchronizer(sp, _guard, NullLogger<SchemaSynchronizer>.Instance);
        var task = new SyncTableTask
        {
            SourceTable = "events",
            TargetTable = "events",
            SyncMode = SyncMode.IncrementalUpsert,
            LogicalKeyColumns = ["biz_id"],
            SchemaSyncPolicy = SchemaSyncPolicy.AutoSyncSafeAdditive
        };

        var plan = await synchronizer.BuildSyncPlanAsync(
            new ResolvedConnectionContext { Engine = DbEngine.SqlServer, Host = "127.0.0.1", DatabaseName = "src" },
            new ResolvedConnectionContext { Engine = DbEngine.Postgres, Host = "127.0.0.1", DatabaseName = "dst" },
            task,
            preloadedSourceSchema: sourceSchema);

        Assert.True(plan.CanProceed, $"不应报 PrimaryKeyMismatch 阻断: {string.Join("; ", plan.BlockingDiffs.Select(d => d.Description))}");
        Assert.Empty(plan.BlockingDiffs);
        Assert.False(plan.EffectiveTargetSchema.HasPrimaryKey, "EffectiveTargetSchema 不得伪造 IsPrimaryKey = true");
    }

    // =========================================================================
    // BUG-ENG-10: Oracle NUMBER(4/9/18) 边界映射与 OracleDecimal.Parse 适配
    // =========================================================================

    [Theory]
    [InlineData(1, 0, CanonicalDataType.Boolean)]
    [InlineData(4, 0, CanonicalDataType.Int16)]
    [InlineData(5, 0, CanonicalDataType.Int32)]
    [InlineData(9, 0, CanonicalDataType.Int32)]
    [InlineData(10, 0, CanonicalDataType.Int64)]
    [InlineData(18, 0, CanonicalDataType.Int64)]
    [InlineData(19, 0, CanonicalDataType.Decimal)]
    [InlineData(38, 0, CanonicalDataType.Decimal)]
    public void BugEng10_OracleNumberMapping_ShouldAvoidIntegerOverflow(int precision, int scale, CanonicalDataType expected)
    {
        Assert.Equal(expected, OracleSchemaProvider.MapOracleToCanonicalType("NUMBER", precision, scale));
    }

    [Fact]
    public void BugEng10_OracleParameterCoercion_ShouldParseHighPrecisionOracleDecimal_AndHandleDateTimeOffsetAndTimeSpan()
    {
        const string big38 = "12345678901234567890123456789012345678";
        object coercedStr = OracleTargetWriter.CoerceForOracleParameter(big38, OracleDbType.Decimal);
        Assert.IsType<OracleDecimal>(coercedStr);
        Assert.Equal(big38, ((OracleDecimal)coercedStr).ToString());

        object coercedInt128 = OracleTargetWriter.CoerceForOracleParameter(Int128.Parse("999999999999999999999999999999999"), OracleDbType.Decimal);
        Assert.IsType<OracleDecimal>(coercedInt128);

        var dto = new DateTimeOffset(2025, 5, 1, 12, 0, 0, TimeSpan.FromHours(8));
        object tsVal = OracleTargetWriter.CoerceForOracleParameter(dto, OracleDbType.TimeStamp);
        Assert.Equal(new DateTime(2025, 5, 1, 4, 0, 0, DateTimeKind.Utc), Assert.IsType<DateTime>(tsVal));

        object spanVal = OracleTargetWriter.CoerceForOracleParameter(new TimeSpan(14, 30, 45), OracleDbType.Varchar2);
        Assert.Equal("14:30:45", Assert.IsType<string>(spanVal));
    }

    // =========================================================================
    // BUG-ENG-11: 水位线 UTC AssumeUniversal、Int128、SqlDbType 显式绑定与高水位不回退
    // =========================================================================

    [Fact]
    public void BugEng11_WatermarkParsingBindingAndTracker_ShouldPreservePrecisionTimezoneAndMonotonicity()
    {
        // 1. 无时区 DateTimeUtc 强制 AssumeUniversal，绝不受 UTC+8 宿主机偏移
        object parsedUtc = SqlDialectHelper.ParseWatermarkValue("2025-01-01T00:00:00", CanonicalDataType.DateTimeUtc);
        var dto = Assert.IsType<DateTimeOffset>(parsedUtc);
        Assert.Equal(TimeSpan.Zero, dto.Offset);
        Assert.Equal(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), dto.UtcDateTime);

        // 2. 33 位 Int128 不抛 28 位 OverflowException
        object parsedInt128 = SqlDialectHelper.ParseWatermarkValue("123456789012345678901234567890123", CanonicalDataType.Int128);
        Assert.Equal(Int128.Parse("123456789012345678901234567890123"), Assert.IsType<Int128>(parsedInt128));

        // 3. SQL Server 显式绑定 SqlDbType.DateTime2 / DateTimeOffset / Date / Decimal(SqlDecimal)
        using var sqlCmd = new SqlCommand();
        SqlServerSourceReader.BindWatermarkParameter(
            sqlCmd,
            new DateTime(2025, 1, 1, 0, 0, 0, 123).AddTicks(4560),
            new ColumnSchema { Name = "updated_at", NativeType = "datetime2(6)", CanonicalType = CanonicalDataType.DateTimeUnspecified });
        Assert.Equal(SqlDbType.DateTime2, sqlCmd.Parameters["@watermark"].SqlDbType);

        using var sqlCmdDto = new SqlCommand();
        SqlServerSourceReader.BindWatermarkParameter(
            sqlCmdDto,
            dto,
            new ColumnSchema { Name = "updated_utc", NativeType = "datetimeoffset(6)", CanonicalType = CanonicalDataType.DateTimeUtc });
        Assert.Equal(SqlDbType.DateTimeOffset, sqlCmdDto.Parameters["@watermark"].SqlDbType);

        using var sqlCmd128 = new SqlCommand();
        SqlServerSourceReader.BindWatermarkParameter(
            sqlCmd128,
            parsedInt128,
            new ColumnSchema { Name = "big_id", NativeType = "decimal(38,0)", CanonicalType = CanonicalDataType.Int128 });
        Assert.Equal(SqlDbType.Decimal, sqlCmd128.Parameters["@watermark"].SqlDbType);
        Assert.IsType<SqlDecimal>(sqlCmd128.Parameters["@watermark"].Value);

        // 4. Oracle 显式绑定 TimeStampTZ
        using var oraCmd = new OracleCommand();
        OracleSourceReader.BindWatermarkParameter(
            oraCmd,
            dto,
            new ColumnSchema { Name = "UPDATED_UTC", NativeType = "TIMESTAMP(6) WITH TIME ZONE", CanonicalType = CanonicalDataType.DateTimeUtc });
        Assert.Equal(OracleDbType.TimeStampTZ, oraCmd.Parameters["watermark"].OracleDbType);

        // 5. WatermarkHighWaterTracker 初始高水位不向后回退
        var wmCol = new ColumnSchema { Name = "id", CanonicalType = CanonicalDataType.Int64 };
        var tracker = new EtlKitSyncPipelineRunner.WatermarkHighWaterTracker("id", CanonicalDataType.Int64, "100");
        tracker.ObserveBatch(new RowBatch([wmCol], [[50L], [80L]], 1, 32));
        Assert.Equal("100", tracker.CurrentFormattedWatermark);
        tracker.ObserveBatch(new RowBatch([wmCol], [[120L]], 2, 16));
        Assert.Equal("120", tracker.CurrentFormattedWatermark);
    }

    // =========================================================================
    // BUG-ENG-12: MySqlBulkCopy 反引号转义与 DateTimeOffset 归一化
    // =========================================================================

    [Fact]
    public void BugEng12_MySqlBulkCopy_ShouldQuoteReservedColumns_AndNormalizeDateTimeOffset()
    {
        var cols = new List<ColumnSchema>
        {
            new() { Name = "order", CanonicalType = CanonicalDataType.Int64 },
            new() { Name = "group`key", CanonicalType = CanonicalDataType.String },
            new() { Name = "ts", CanonicalType = CanonicalDataType.DateTimeUtc }
        };

        var mappings = MySqlTargetWriter.BuildBulkCopyColumnMappings(cols);
        Assert.Equal("`order`", mappings[0].DestinationColumn);
        Assert.Equal("`group``key`", mappings[1].DestinationColumn);
        Assert.Equal("`ts`", mappings[2].DestinationColumn);

        var dto = new DateTimeOffset(2025, 3, 15, 16, 30, 0, TimeSpan.FromHours(8));
        var batch = new RowBatch(cols, [[1L, "v", dto]], 1, 64);

        using var reader = new MySqlTargetWriter.RowBatchDbDataReader(batch);
        Assert.True(reader.Read());
        Assert.Equal(new DateTime(2025, 3, 15, 8, 30, 0, DateTimeKind.Utc), reader.GetDateTime(2));

        // 同时验证 RowNormalizer 对目标 MySQL 的 DateTimeOffset 归一化
        var normalizer = new RowNormalizer();
        var targetSchema = new TableSchema { Engine = DbEngine.MySql, TableName = "t", Columns = cols };
        var normalized = normalizer.NormalizeBatch(batch, new SyncTableTask { TargetTable = "t" }, DbEngine.MySql, targetSchema);
        Assert.Equal(new DateTime(2025, 3, 15, 8, 30, 0, DateTimeKind.Utc), Assert.IsType<DateTime>(normalized.Rows[0][2]));
    }

    // =========================================================================
    // BUG-ENG-13: RowNormalizer 高小数位极小数 scale > 28 与 FailOnOverflow
    // =========================================================================

    [Fact]
    public void BugEng13_RowNormalizer_ShouldRoundHighScaleTinyNumber_AndEnforceFailOnOverflow()
    {
        const string tinyHighScale = "0.00000000000000000000000000000012345678901234567890123456789";
        const string tinyFewSigDigits = "0.000000000000000000000000000000123";

        var normalizer = new RowNormalizer();
        var decCol = new ColumnSchema { Name = "val", CanonicalType = CanonicalDataType.Decimal, Precision = 38, Scale = 35 };
        var schema = new TableSchema { Engine = DbEngine.Postgres, TableName = "t", Columns = [decCol] };

        // RoundToDecimal28 不应误抛 OverflowException
        var roundTask = new SyncTableTask { TargetTable = "t", HighPrecisionNumericPolicy = HighPrecisionNumericPolicy.RoundToDecimal28 };
        var rounded = normalizer.NormalizeBatch(new RowBatch([decCol], [[tinyHighScale]], 1, 64), roundTask, DbEngine.Postgres, schema);
        Assert.Equal(0m, Assert.IsType<decimal>(rounded.Rows[0][0]));

        // FailOnOverflow 对 scale > 28 的极小数必须抛 OverflowException，绝不能静默归零
        var failTask = new SyncTableTask { TargetTable = "t", HighPrecisionNumericPolicy = HighPrecisionNumericPolicy.FailOnOverflow };
        Assert.Throws<OverflowException>(() =>
            normalizer.NormalizeBatch(new RowBatch([decCol], [[tinyFewSigDigits]], 1, 64), failTask, DbEngine.Postgres, schema));
    }

    // =========================================================================
    // BUG-ENG-14: BuildStagingTableName UTF-8 字节截断保护
    // =========================================================================

    [Fact]
    public void BugEng14_BuildStagingTableName_ShouldRespectUtf8ByteLimit_ForChineseTableNames()
    {
        string chinese24 = "订单流水明细汇总分析基础数据表超长中文名称测试表"; // 24 Chinese chars = 72 UTF-8 bytes
        string pgStaging = SqlDialectHelper.BuildStagingTableName(chinese24, maxIdentifierLength: 63);
        Assert.True(Encoding.UTF8.GetByteCount(pgStaging) <= 63, $"超出 PG 63 字节限制: {Encoding.UTF8.GetByteCount(pgStaging)}");
        Assert.Contains("__stg_", pgStaging, StringComparison.Ordinal);

        string oraStaging = SqlDialectHelper.BuildStagingTableName(new string('表', 50), maxIdentifierLength: 116);
        Assert.True(Encoding.UTF8.GetByteCount(oraStaging) <= 116);
        Assert.Contains("__stg_", oraStaging, StringComparison.Ordinal);
    }

    // =========================================================================
    // BUG-ENG-15: SQL Server 二级索引重建 SQL
    // =========================================================================

    [Fact]
    public void BugEng15_SqlServerBuildCreateSecondaryIndexSql_ShouldPreserveUniqueIncludeAndFilter()
    {
        string sql = SqlServerTargetWriter.BuildCreateSecondaryIndexSql(
            "[dbo].[Orders__stg_12345678]",
            "IX_Orders_Tenant",
            isUnique: true,
            typeDesc: "NONCLUSTERED",
            keyColumns: [("TenantId", false), ("CreatedAt", true)],
            includeColumns: ["TotalAmount"],
            filterDefinition: "([IsDeleted]=(0))");

        Assert.Equal(
            "CREATE UNIQUE NONCLUSTERED INDEX [IX_Orders_Tenant] ON [dbo].[Orders__stg_12345678] ([TenantId] ASC, [CreatedAt] DESC) INCLUDE ([TotalAmount]) WHERE ([IsDeleted]=(0));",
            sql);
    }

    // =========================================================================
    // BUG-ENG-16: 三库 TestConnectionAsync 透传 OperationCanceledException 与脱敏
    // =========================================================================

    [Theory]
    [InlineData(DbEngine.SqlServer)]
    [InlineData(DbEngine.Postgres)]
    [InlineData(DbEngine.Oracle)]
    public async Task BugEng16_TestConnectionAsync_ShouldPropagateCancellation_AndSanitizeErrors(DbEngine engine)
    {
        var provider = CreateDialectProvider(engine);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var ctx = new ResolvedConnectionContext
        {
            Engine = engine,
            Host = "127.0.0.1",
            Port = 1,
            DatabaseName = "testdb",
            Username = "sa",
            DecryptedPassword = "SuperSecretPassword!42"
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.TestConnectionAsync(ctx, cts.Token));
        Assert.Equal("Login failed for ******", SqlDialectHelper.SanitizeErrorMessage("Login failed for SuperSecretPassword!42", "SuperSecretPassword!42"));
    }

    // =========================================================================
    // BUG-ENG-17: MySQL ADD COLUMN DEFAULT 子句 & Doris BeHostMap :80/:443 端口保留
    // =========================================================================

    [Fact]
    public void BugEng17_MySqlAddColumnWithDefault_AndDorisPort80Mapping_ShouldWork()
    {
        var mysql = new MySqlSchemaProvider(_guard, NullLogger<MySqlSchemaProvider>.Instance);
        var desired = new TableSchema
        {
            Engine = DbEngine.MySql,
            SchemaName = "app",
            TableName = "orders",
            Columns =
            [
                new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true, PrimaryKeyOrdinal = 1 },
                new() { Name = "status", CanonicalType = CanonicalDataType.Int32, IsNullable = false, DefaultExpression = "0" }
            ]
        };
        var existing = new TableSchema
        {
            Engine = DbEngine.MySql,
            SchemaName = "app",
            TableName = "orders",
            Columns = [new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true, PrimaryKeyOrdinal = 1 }]
        };

        var addDiff = Assert.Single(mysql.GenerateAdditiveAlterDdl(desired, existing));
        Assert.Contains("NOT NULL DEFAULT 0", addDiff.SqlStatement, StringComparison.Ordinal);

        // Doris BeHostMap 显式映射至 :80 / :443 端口不应被覆盖为 8040
        var target = BuildDorisContext(host: "10.0.0.5");
        target.Options.Doris.BeHostMap["172.17.0.2"] = "be.internal:80";
        target.Options.Doris.BeHostMap["172.17.0.3"] = "https://be-tls.internal:443";

        Uri resolved80 = DorisStreamLoadClient.ValidateAndResolveRedirectUri(
            new Uri("http://172.17.0.2:8040/api/db/tbl/_stream_load"),
            target);
        Assert.Equal("be.internal", resolved80.Host);
        Assert.Equal(80, resolved80.Port);

        Uri resolved443 = DorisStreamLoadClient.ValidateAndResolveRedirectUri(
            new Uri("http://172.17.0.3:8040/api/db/tbl/_stream_load"),
            target);
        Assert.Equal("be-tls.internal", resolved443.Host);
        Assert.Equal(443, resolved443.Port);
    }

    // =========================================================================
    // BUG-ENG-18: PostgreSQL timetz、Upsert 临时表与二进制 Bytea/Time 文本兼容
    // =========================================================================

    [Fact]
    public void BugEng18_PostgresTimetzTempTableAndBinaryCoercion_ShouldWork()
    {
        Assert.True(PostgresSourceReader.IsTimeWithTimeZone(new ColumnSchema { Name = "t", NativeType = "time(6) with time zone", CanonicalType = CanonicalDataType.TimeOnly }));
        Assert.True(PostgresSourceReader.IsTimeWithTimeZone(new ColumnSchema { Name = "t", NativeType = "timetz", CanonicalType = CanonicalDataType.TimeOnly }));
        Assert.False(PostgresSourceReader.IsTimeWithTimeZone(new ColumnSchema { Name = "t", NativeType = "time(6) without time zone", CanonicalType = CanonicalDataType.TimeOnly }));

        string tempSql = PostgresTargetWriter.BuildUpsertTempTableSql("\"public\".\"orders\"", "\"stg_12345678\"", ["id", "title"]);
        Assert.Equal("CREATE TEMP TABLE \"stg_12345678\" ON COMMIT DROP AS SELECT \"id\", \"title\" FROM \"public\".\"orders\" WHERE FALSE;", tempSql);

        byte[] expectedBytes = [0xDE, 0xAD, 0xBE, 0xEF];
        Assert.Equal(expectedBytes, PostgresTargetWriter.CoerceToByteArray(Convert.ToBase64String(expectedBytes)));
        Assert.Equal(expectedBytes, PostgresTargetWriter.CoerceToByteArray("0xDEADBEEF"));
        Assert.Equal(new TimeOnly(14, 30, 45, 123), PostgresTargetWriter.CoerceToTimeOnly("14:30:45.123"));
        Assert.Equal(new TimeOnly(8, 15, 0), PostgresTargetWriter.CoerceToTimeOnly(new TimeSpan(8, 15, 0)));
    }

    // =========================================================================
    // BUG-ENG-19: Oracle InspectTableSchemaAsync 排除视图/精确优先 & NormalizeMetadataDdl
    // =========================================================================

    [Fact]
    public void BugEng19_OracleInspectSqlAndNormalizeMetadataDdl_ShouldIsolateCaseSensitiveTablesAndCloneCleanly()
    {
        string exactSql = OracleSchemaProvider.BuildInspectTableColumnsSql(exactMatch: true);
        Assert.Contains("FROM ALL_TABLES t", exactSql, StringComparison.Ordinal);
        Assert.DoesNotContain("OR UPPER(c.TABLE_NAME)", exactSql, StringComparison.OrdinalIgnoreCase);

        var provider = new OracleSchemaProvider(_guard, NullLogger<OracleSchemaProvider>.Instance);
        const string rawDdl = """
            CREATE TABLE "HR"."ORDERS" (
                "ID" NUMBER(19) GENERATED ALWAYS AS IDENTITY MINVALUE 1 MAXVALUE 999999 START WITH 1 NOT NULL ENABLE,
                "NAME" VARCHAR2(100 CHAR) CONSTRAINT "NN_ORDERS_NAME" NOT NULL,
                CONSTRAINT "PK_ORDERS" PRIMARY KEY ("ID")
            ) TABLESPACE "USERS";
            """;

        // sourceOwner 为空场景 & 同 Schema 克隆 HR.ORDERS -> HR.ORDERS_BAK + 自增种子 500
        string normalized = provider.NormalizeMetadataDdl(rawDdl, "HR", "ORDERS_BAK", autoIncrementSeed: 500);

        Assert.StartsWith("CREATE TABLE \"HR\".\"ORDERS_BAK\"", normalized, StringComparison.Ordinal);
        Assert.Contains("GENERATED BY DEFAULT AS IDENTITY", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("GENERATED ALWAYS", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PK_ORDERS", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("NN_ORDERS_NAME", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("TABLESPACE", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("START WITH 500", normalized, StringComparison.Ordinal);
        Assert.False(normalized.EndsWith(';'));
    }

    // =========================================================================
    // 辅助方法
    // =========================================================================

    private IDbDialectSchemaProvider CreateDialectProvider(DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => new SqlServerSchemaProvider(_guard, NullLogger<SqlServerSchemaProvider>.Instance),
        DbEngine.MySql => new MySqlSchemaProvider(_guard, NullLogger<MySqlSchemaProvider>.Instance),
        DbEngine.Doris => new DorisSchemaProvider(_guard, NullLogger<DorisSchemaProvider>.Instance),
        DbEngine.Oracle => new OracleSchemaProvider(_guard, NullLogger<OracleSchemaProvider>.Instance),
        DbEngine.Postgres => new PostgresSchemaProvider(_guard, NullLogger<PostgresSchemaProvider>.Instance),
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };

    private static TableSchema SimulateInspectedTargetSchemaAfterRun1(DbEngine targetEngine, TableSchema desired)
    {
        var cols = desired.Columns.Select(c =>
        {
            return targetEngine switch
            {
                DbEngine.SqlServer => new ColumnSchema
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    IsPrimaryKey = c.IsPrimaryKey,
                    PrimaryKeyOrdinal = c.PrimaryKeyOrdinal,
                    IsAutoIncrement = c.IsAutoIncrement,
                    IsNullable = c.IsNullable,
                    CanonicalType = c.CanonicalType switch
                    {
                        CanonicalDataType.Int128 => CanonicalDataType.Decimal,
                        CanonicalDataType.Json => CanonicalDataType.String,
                        var other => other
                    },
                    Precision = c.CanonicalType == CanonicalDataType.Int128 ? 38 : c.Precision,
                    Scale = c.CanonicalType == CanonicalDataType.Int128 ? 0 : c.Scale,
                    MaxLength = c.CanonicalType == CanonicalDataType.Json ? -1 : c.MaxLength
                },
                DbEngine.Postgres => new ColumnSchema
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    IsPrimaryKey = c.IsPrimaryKey,
                    PrimaryKeyOrdinal = c.PrimaryKeyOrdinal,
                    IsAutoIncrement = c.IsAutoIncrement,
                    IsNullable = c.IsNullable,
                    CanonicalType = c.CanonicalType == CanonicalDataType.Int128 ? CanonicalDataType.Decimal : c.CanonicalType,
                    Precision = c.CanonicalType == CanonicalDataType.Int128 ? 38 : c.Precision,
                    Scale = c.CanonicalType == CanonicalDataType.Int128 ? 0 : c.Scale,
                    MaxLength = c.MaxLength
                },
                DbEngine.MySql => new ColumnSchema
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    IsPrimaryKey = c.IsPrimaryKey,
                    PrimaryKeyOrdinal = c.PrimaryKeyOrdinal,
                    IsAutoIncrement = c.IsAutoIncrement,
                    IsNullable = c.IsNullable,
                    CanonicalType = c.CanonicalType switch
                    {
                        CanonicalDataType.DateTimeUtc => CanonicalDataType.DateTimeUnspecified,
                        CanonicalDataType.Guid => CanonicalDataType.String,
                        CanonicalDataType.Int128 => CanonicalDataType.Decimal,
                        var other => other
                    },
                    Precision = c.CanonicalType == CanonicalDataType.Int128 ? 38 : c.Precision,
                    Scale = c.CanonicalType == CanonicalDataType.Int128 ? 0 : c.Scale,
                    MaxLength = c.CanonicalType == CanonicalDataType.Guid ? 36 : c.MaxLength
                },
                DbEngine.Doris => new ColumnSchema
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    IsPrimaryKey = c.IsPrimaryKey,
                    PrimaryKeyOrdinal = c.PrimaryKeyOrdinal,
                    IsAutoIncrement = c.IsAutoIncrement,
                    IsNullable = c.IsNullable,
                    CanonicalType = c.IsAutoIncrement
                        ? CanonicalDataType.Int64
                        : c.CanonicalType switch
                        {
                            CanonicalDataType.DateTimeUtc => CanonicalDataType.DateTimeUnspecified,
                            CanonicalDataType.Guid => CanonicalDataType.String,
                            CanonicalDataType.TimeOnly => CanonicalDataType.String,
                            CanonicalDataType.Bytes => CanonicalDataType.String,
                            var other => other
                        },
                    Precision = c.Precision,
                    Scale = c.Scale,
                    MaxLength = c.CanonicalType switch
                    {
                        CanonicalDataType.Guid => 36,
                        CanonicalDataType.TimeOnly => 32,
                        CanonicalDataType.Bytes => -1,
                        CanonicalDataType.String when c.MaxLength is > 0 => c.MaxLength.Value * 3,
                        _ => c.MaxLength
                    }
                },
                DbEngine.Oracle => new ColumnSchema
                {
                    Name = c.Name,
                    Ordinal = c.Ordinal,
                    IsPrimaryKey = c.IsPrimaryKey,
                    PrimaryKeyOrdinal = c.PrimaryKeyOrdinal,
                    IsAutoIncrement = c.IsAutoIncrement,
                    IsNullable = c.IsNullable,
                    CanonicalType = c.CanonicalType switch
                    {
                        // Oracle 异构建表 Int16->NUMBER(5), Int32->NUMBER(10), Int64->NUMBER(19), Int128->NUMBER(38)
                        // 二次探查按 BUG-ENG-10 (<=4/<=9/<=18) 分别回读为 Int32, Int64, Decimal(19,0), Decimal(38,0)
                        CanonicalDataType.Int16 => CanonicalDataType.Int32,
                        CanonicalDataType.Int32 => CanonicalDataType.Int64,
                        CanonicalDataType.Int64 => CanonicalDataType.Decimal,
                        CanonicalDataType.Int128 => CanonicalDataType.Decimal,
                        CanonicalDataType.DateOnly => CanonicalDataType.DateTimeUnspecified,
                        CanonicalDataType.TimeOnly => CanonicalDataType.String,
                        CanonicalDataType.Guid => CanonicalDataType.String,
                        CanonicalDataType.Json => CanonicalDataType.String,
                        var other => other
                    },
                    Precision = c.CanonicalType switch
                    {
                        CanonicalDataType.Int64 => 19,
                        CanonicalDataType.Int128 => 38,
                        _ => c.Precision
                    },
                    Scale = c.CanonicalType is CanonicalDataType.Int64 or CanonicalDataType.Int128 ? 0 : c.Scale,
                    MaxLength = c.CanonicalType switch
                    {
                        CanonicalDataType.TimeOnly => 32,
                        CanonicalDataType.Guid => 36,
                        CanonicalDataType.Json => null,
                        CanonicalDataType.String when c.MaxLength is null or <= 0 or > 1000 => null,
                        _ => c.MaxLength
                    }
                },
                _ => c
            };
        }).ToList();

        return new TableSchema
        {
            Engine = targetEngine,
            SchemaName = desired.SchemaName,
            TableName = desired.TableName,
            Columns = cols
        };
    }

    private static ResolvedConnectionContext BuildDorisContext(
        string host = "127.0.0.1",
        bool twoPhaseCommit = false,
        int probeMs = 500,
        int streamTimeoutSec = 600) =>
        new()
        {
            DataSourceId = Guid.NewGuid(),
            Engine = DbEngine.Doris,
            Host = host,
            Port = 9030,
            DatabaseName = "analytics",
            Username = "root",
            DecryptedPassword = "dorisPassword",
            Options = new DriverProfileOptions
            {
                Doris = new DorisDriverOptions
                {
                    FeHttpPort = 8030,
                    BeHttpPort = 8040,
                    TwoPhaseCommit = twoPhaseCommit,
                    ProbeConnectTimeoutMilliseconds = probeMs,
                    StreamLoadTimeoutSeconds = streamTimeoutSec
                }
            }
        };

    private static HttpResponseMessage JsonOk(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private static async IAsyncEnumerable<RowBatch> ToAsyncEnumerable(params RowBatch[] batches)
    {
        foreach (var b in batches)
        {
            yield return b;
            await Task.Yield();
        }
    }

    private sealed class DelegatingTestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StubDialectProvider(DbEngine engine, TableSchema? inspectResult, IDbDialectSchemaProvider inner) : IDbDialectSchemaProvider
    {
        public DbEngine Engine => engine;
        public string QuoteIdentifier(string identifier) => inner.QuoteIdentifier(identifier);
        public string FormatTableName(string? schemaName, string tableName) => inner.FormatTableName(schemaName, tableName);
        public Task<ConnectionTestResult> TestConnectionAsync(ResolvedConnectionContext connection, CancellationToken ct = default) => Task.FromResult(new ConnectionTestResult { IsSuccess = true });
        public Task<IReadOnlyList<string>> GetDatabasesAsync(ResolvedConnectionContext connection, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<TableSummary>> GetTablesAsync(ResolvedConnectionContext connection, string? schemaName = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TableSummary>>([]);
        public Task<TableSchema?> InspectTableSchemaAsync(ResolvedConnectionContext connection, string? schemaName, string tableName, CancellationToken ct = default) => Task.FromResult(inspectResult);
        public Task<TableSchema> InspectQuerySchemaAsync(ResolvedConnectionContext connection, string querySql, string? virtualTableName = null, CancellationToken ct = default) =>
            Task.FromResult(inspectResult ?? new TableSchema { Engine = engine, TableName = virtualTableName ?? "custom_query" });
        public Task<long?> GetMaxAutoIncrementValueAsync(ResolvedConnectionContext connection, string? schemaName, string tableName, string autoIncrementColumn, CancellationToken ct = default) => Task.FromResult<long?>(null);
        public Task<string> GenerateHomogeneousCreateTableDdlAsync(ResolvedConnectionContext sourceConnection, ResolvedConnectionContext targetConnection, TableSchema sourceSchema, string? targetSchemaName, string targetTableName, long? autoIncrementSeed = null, CancellationToken ct = default) =>
            inner.GenerateHomogeneousCreateTableDdlAsync(sourceConnection, targetConnection, sourceSchema, targetSchemaName, targetTableName, autoIncrementSeed, ct);
        public Task<string> GenerateHeterogeneousCreateTableDdlAsync(ResolvedConnectionContext targetConnection, TableSchema targetSchema, OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability, long? autoIncrementSeed = null, CancellationToken ct = default) =>
            inner.GenerateHeterogeneousCreateTableDdlAsync(targetConnection, targetSchema, oracleEmptyStringPolicy, autoIncrementSeed, ct);
        public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(TableSchema desiredTargetSchema, TableSchema existingTargetSchema) =>
            inner.GenerateAdditiveAlterDdl(desiredTargetSchema, existingTargetSchema);
    }
}
