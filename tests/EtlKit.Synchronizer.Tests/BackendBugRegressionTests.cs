using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Orchestration;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 后端 v1.0 缺陷全量回归测试套件：逐项覆盖 BUG-API-01 ~ BUG-API-17 与 BUG-FE-01（后端契约与安全门控）。
/// </summary>
public sealed class BackendBugRegressionTests : IClassFixture<OpenApiIntegrationTests.CustomWebApplicationFactory>
{
    private readonly OpenApiIntegrationTests.CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    /// <summary>初始化回归测试客户端（使用真实登录接口获取管理员 Bearer 令牌）。</summary>
    public BackendBugRegressionTests(OpenApiIntegrationTests.CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthenticatedAdminClient();
    }

    /// <summary>
    /// BUG-API-01 &amp; BUG-FE-01：编辑态留空密码复用 ExistingDataSourceId 时，修改引擎/主机/端口/用户名/环境或降级 SSL 必须被 400 拦截，
    /// 绝不向新端点发起连接或外泄已保存明文密码；未改动上述参数时允许复用已保存密文发起测试连接。
    /// </summary>
    [Fact]
    public async Task CredentialReuseGate_ShouldBlockEndpointTamperingAndSslDowngrade_AndAllowUnchangedEndpoint()
    {
        // 启动本地伪造 Postgres 监听端口用于验证：篡改端口时绝不会收到任何 TCP 连接；未篡改时才会发起连接并复用密文。
        using var trapListener = new TcpListener(IPAddress.Loopback, 0);
        trapListener.Start();
        int trapPort = ((IPEndPoint)trapListener.LocalEndpoint).Port;

        using var legitListener = new TcpListener(IPAddress.Loopback, 0);
        legitListener.Start();
        int legitPort = ((IPEndPoint)legitListener.LocalEndpoint).Port;

        var saved = await CreateDataSourceAsync(
            name: $"CredGate_{Guid.NewGuid():N}",
            engine: DbEngine.Postgres,
            host: "127.0.0.1",
            port: legitPort,
            username: "pg_admin",
            password: "TopSecretProdPassword!",
            environmentKey: "Dev",
            useSsl: true);

        // 1. 篡改任意寻址/认证参数或将 UseSsl 从 true 降级为 false -> /test 与 /databases 均须返回 400 ProblemDetails
        (string Label, Func<TestAdHocDataSourceRequest> BuildTest, Func<DiscoverDatabasesRequest> BuildDiscover)[] tamperedCases =
        [
            ("ChangedHost",
                () => BuildAdHocTest(saved.Id, DbEngine.Postgres, "127.0.0.2", legitPort, "pg_admin", "Dev", useSsl: true),
                () => BuildDiscoverReq(saved.Id, DbEngine.Postgres, "127.0.0.2", legitPort, "pg_admin", "Dev", useSsl: true)),
            ("ChangedPort",
                () => BuildAdHocTest(saved.Id, DbEngine.Postgres, "127.0.0.1", trapPort, "pg_admin", "Dev", useSsl: true),
                () => BuildDiscoverReq(saved.Id, DbEngine.Postgres, "127.0.0.1", trapPort, "pg_admin", "Dev", useSsl: true)),
            ("ChangedEngine",
                () => BuildAdHocTest(saved.Id, DbEngine.MySql, "127.0.0.1", legitPort, "pg_admin", "Dev", useSsl: true),
                () => BuildDiscoverReq(saved.Id, DbEngine.MySql, "127.0.0.1", legitPort, "pg_admin", "Dev", useSsl: true)),
            ("ChangedUsername",
                () => BuildAdHocTest(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "other_user", "Dev", useSsl: true),
                () => BuildDiscoverReq(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "other_user", "Dev", useSsl: true)),
            ("ChangedEnvironment",
                () => BuildAdHocTest(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "pg_admin", "Prod", useSsl: true),
                () => BuildDiscoverReq(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "pg_admin", "Prod", useSsl: true)),
            ("DowngradedSsl",
                () => BuildAdHocTest(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "pg_admin", "Dev", useSsl: false),
                () => BuildDiscoverReq(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "pg_admin", "Dev", useSsl: false))
        ];

        foreach (var (_, buildTest, buildDiscover) in tamperedCases)
        {
            var testResp = await _client.PostAsJsonAsync("/api/datasources/test", buildTest());
            Assert.Equal(HttpStatusCode.BadRequest, testResp.StatusCode);
            AssertProblemJson(testResp);

            var discoverResp = await _client.PostAsJsonAsync("/api/datasources/databases", buildDiscover());
            Assert.Equal(HttpStatusCode.BadRequest, discoverResp.StatusCode);
            AssertProblemJson(discoverResp);
        }

        // 确认恶意监听端口未收到任何连接
        Assert.False(trapListener.Pending());

        // 2. 未修改寻址/认证参数且未降级 SSL 时，POST /api/datasources/test 放行并复用已保存密码（本地假端口立即断连返回连接测试结果而非 400）
        Task acceptOnce = Task.Run(async () =>
        {
            using TcpClient accepted = await legitListener.AcceptTcpClientAsync();
            accepted.Close();
        });

        var unchangedReq = BuildAdHocTest(saved.Id, DbEngine.Postgres, "127.0.0.1", legitPort, "pg_admin", "Dev", useSsl: true);
        var unchangedResp = await _client.PostAsJsonAsync("/api/datasources/test", unchangedReq);
        Assert.NotEqual(HttpStatusCode.BadRequest, unchangedResp.StatusCode);
        await acceptOnce.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// BUG-API-02：取消仍在排队中的 Run A 后立即启动同作业 Run B，后续消费旧 Run A 不得误删 Run B 防重入锁或抛出 ObjectDisposedException。
    /// </summary>
    [Fact]
    public async Task Orchestrator_CancelQueuedRun_ShouldNotStealNextRunLockOrThrowDisposed()
    {
        await using IsolatedOrchestratorFixture fixture = await IsolatedOrchestratorFixture.CreateAsync(queueCapacity: 16);
        Guid jobId = await fixture.SeedSimpleJobAsync();

        // 触发 Run A（未启动后台消费者，因此 A 保持 Queued）
        SyncRun runA = await fixture.Orchestrator.TriggerJobAsync(jobId, "Manual");
        Assert.True(fixture.Orchestrator.IsJobActive(jobId));

        // 取消排队中的 Run A，释放 A 持有的作业锁但不销毁 CTS
        bool cancelled = await fixture.Orchestrator.CancelRunAsync(runA.Id);
        Assert.True(cancelled);
        Assert.False(fixture.Orchestrator.IsJobActive(jobId));

        // 立即触发同作业 Run B
        SyncRun runB = await fixture.Orchestrator.TriggerJobAsync(jobId, "Manual");
        Assert.NotEqual(runA.Id, runB.Id);
        Assert.True(fixture.Orchestrator.IsJobActive(jobId));

        // 模拟工作协程消费队列中的旧 Run A：必须平滑跳过且绝不抹除 Run B 的防重入锁
        await fixture.Orchestrator.ProcessQueuedRunAsync(runA.Id, CancellationToken.None);
        Assert.True(fixture.Orchestrator.IsJobActive(jobId));

        // 再次触发 Run C 必须被 Run B 的防重入锁拒绝
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Orchestrator.TriggerJobAsync(jobId, "Manual"));
    }

    /// <summary>
    /// BUG-API-03：超长 ExtraSafeParameters 键名必须被拦截并返回 400，不得触发无界 stackalloc StackOverflowException。
    /// </summary>
    [Fact]
    public async Task ConnectionStringGuard_ShouldRejectOverlongExtraParameterKeySafely()
    {
        var guard = new ConnectionStringGuard();
        string hugeKey = new('a', 200_000);
        var ctx = new ResolvedConnectionContext
        {
            Engine = DbEngine.Postgres,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "postgres",
            DecryptedPassword = "pwd",
            Options = new DriverProfileOptions
            {
                ExtraSafeParameters = new Dictionary<string, string> { [hugeKey] = "true" }
            }
        };

        var ex = Assert.Throws<ArgumentException>(() => guard.BuildSafeConnectionString(ctx));
        Assert.Contains("maximum allowed limit", ex.Message);

        var req = new UpsertDataSourceRequest
        {
            Name = $"OverlongKey_{Guid.NewGuid():N}",
            Engine = DbEngine.Postgres,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "postgres",
            Password = "pwd",
            Options = new DriverProfileOptionsDto
            {
                ExtraSafeParameters = new Dictionary<string, string> { [new string('k', 256)] = "1" }
            }
        };

        var resp = await _client.PostAsJsonAsync("/api/datasources", req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        AssertProblemJson(resp);
    }

    /// <summary>
    /// BUG-API-04：Chunked 可选 JSON 请求体不得被静默忽略，畸形 JSON 必须返回 400 ProblemDetails，
    /// 空请求体继续兼容，且 /openapi/v1.json 须包含完整 requestBody 与 DTO Schema。
    /// </summary>
    [Fact]
    public async Task OptionalBodyEndpoints_ShouldSupportChunkedAndEmptyBodies_RejectBadJsonWith400_AndExposeOpenApiSchemas()
    {
        // 1. 验证 OpenAPI 文档暴露 TriggerJobRequest / TestSavedDataSourceRequest / TestAdHocDataSourceRequest 及 requestBody
        string openApiJson = await _client.GetStringAsync("/openapi/v1.json");
        using (var doc = JsonDocument.Parse(openApiJson))
        {
            JsonElement paths = doc.RootElement.GetProperty("paths");
            Assert.True(paths.GetProperty("/api/jobs/{id}/trigger").GetProperty("post").TryGetProperty("requestBody", out _));
            Assert.True(paths.GetProperty("/api/datasources/{id}/test").GetProperty("post").TryGetProperty("requestBody", out _));

            JsonElement schemas = doc.RootElement.GetProperty("components").GetProperty("schemas");
            Assert.True(schemas.TryGetProperty("TriggerJobRequest", out _));
            Assert.True(schemas.TryGetProperty("TestSavedDataSourceRequest", out _));
            Assert.True(schemas.TryGetProperty("TestAdHocDataSourceRequest", out JsonElement adHocSchema));
            Assert.True(adHocSchema.GetProperty("properties").TryGetProperty("existingDataSourceId", out _));
        }

        // 准备数据源与作业
        var ds = await CreateDataSourceAsync($"OptBodyDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");
        var job = await CreateJobAsync($"OptBodyJob_{Guid.NewGuid():N}", ds.Id, ds.Id);

        // 2. Chunked（无 Content-Length）发送不存在环境覆盖 -> 必须解析生效并返回 400（而非忽略后返回 202）
        using var chunkedTriggerReq = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{job.Id}/trigger")
        {
            Content = CreateChunkedJsonContent("{\"environmentKey\":\"NonExistentChunkedEnv\"}")
        };
        var chunkedTriggerResp = await _client.SendAsync(chunkedTriggerReq);
        Assert.Equal(HttpStatusCode.BadRequest, chunkedTriggerResp.StatusCode);
        AssertProblemJson(chunkedTriggerResp);
        Assert.Contains("NonExistentChunkedEnv", await chunkedTriggerResp.Content.ReadAsStringAsync());

        using var chunkedTestDsReq = new HttpRequestMessage(HttpMethod.Post, $"/api/datasources/{ds.Id}/test")
        {
            Content = CreateChunkedJsonContent("{\"environmentKey\":\"NonExistentChunkedEnv\"}")
        };
        var chunkedTestDsResp = await _client.SendAsync(chunkedTestDsReq);
        Assert.Equal(HttpStatusCode.BadRequest, chunkedTestDsResp.StatusCode);
        AssertProblemJson(chunkedTestDsResp);

        // 3. 畸形 JSON -> 返回 400 ProblemDetails（而非 500）
        using var badTriggerContent = new StringContent("{bad json", Encoding.UTF8, "application/json");
        var badTriggerResp = await _client.PostAsync($"/api/jobs/{job.Id}/trigger", badTriggerContent);
        Assert.Equal(HttpStatusCode.BadRequest, badTriggerResp.StatusCode);
        AssertProblemJson(badTriggerResp);

        using var badDsTestContent = new StringContent("{bad json", Encoding.UTF8, "application/json");
        var badDsTestResp = await _client.PostAsync($"/api/datasources/{ds.Id}/test", badDsTestContent);
        Assert.Equal(HttpStatusCode.BadRequest, badDsTestResp.StatusCode);
        AssertProblemJson(badDsTestResp);

        // 4. 空请求体仍可正常触发（202 Accepted），并取消收尾
        var emptyTriggerResp = await _client.PostAsync($"/api/jobs/{job.Id}/trigger", content: null);
        Assert.Equal(HttpStatusCode.Accepted, emptyTriggerResp.StatusCode);
        var triggeredRun = await emptyTriggerResp.Content.ReadFromJsonAsync<SyncRunSummaryResponse>();
        Assert.NotNull(triggeredRun);
        await _client.PostAsync($"/api/runs/{triggeredRun.Id}/cancel", content: null);
    }

    /// <summary>
    /// BUG-API-05：验证 FilterSqlGuard 拦截 # 注释、UNION/SELECT/CALL/OUTFILE/WAITFOR/SLEEP/SHUTDOWN 及括号逃逸，并放行合法只读谓词。
    /// </summary>
    [Theory]
    [InlineData("1=0) UNION ALL SELECT 1 #", false)]
    [InlineData("status = 1 # comment", false)]
    [InlineData("1=1) OR (1=1", false)]
    [InlineData("(status = 1", false)]
    [InlineData("name = 'unclosed", false)]
    [InlineData("id IN (SELECT id FROM users)", false)]
    [InlineData("1=1 AND SLEEP(5) = 0", false)]
    [InlineData("1=1 AND BENCHMARK(1000000, MD5('a')) = 0", false)]
    [InlineData("CALL sp_hack()", false)]
    [InlineData("1=1 INTO OUTFILE '/tmp/pwn'", false)]
    [InlineData("1=1 INTO DUMPFILE '/tmp/pwn'", false)]
    [InlineData("LOAD_FILE('/etc/passwd') IS NOT NULL", false)]
    [InlineData("REPLACE(a, 'x', 'y') = 'y'", false)]
    [InlineData("SET @x = 1", false)]
    [InlineData("DECLARE @x INT", false)]
    [InlineData("OPENROWSET('SQLNCLI', 'x')", false)]
    [InlineData("WAITFOR DELAY '0:0:5'", false)]
    [InlineData("SHUTDOWN", false)]
    [InlineData("status = 'active' AND (amount > 100 OR note = 'O''Brien)test')", true)]
    [InlineData("created_at >= '2026-01-01' AND region IN ('CN', 'US')", true)]
    public void FilterSqlGuard_ShouldEnforceStrictReadOnlyPredicates(string sql, bool expectedValid)
    {
        string? error = FilterSqlGuard.Validate(sql);
        if (expectedValid)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.NotNull(error);
        }
    }

    /// <summary>
    /// BUG-API-06：输入 null 字段、数值溢出、null 数组元素及重复/跨作业 Task.Id 均不得触发 500 崩溃。
    /// </summary>
    [Fact]
    public async Task NullInputs_Overflow_AndDuplicateOrCrossJobTaskIds_ShouldReturn400OrGenerateFreshIds()
    {
        // 1. host/name 为 null -> 400
        using var nullDsJson = new StringContent(
            """{"name":null,"engine":"Postgres","host":null,"port":5432,"databaseName":null,"username":null}""",
            Encoding.UTF8,
            "application/json");
        var nullDsResp = await _client.PostAsync("/api/datasources", nullDsJson);
        Assert.Equal(HttpStatusCode.BadRequest, nullDsResp.StatusCode);

        // 2. extraSafeParameters 数值溢出 -> 400（非 500）
        var overflowDs = new UpsertDataSourceRequest
        {
            Name = $"Overflow_{Guid.NewGuid():N}",
            Engine = DbEngine.SqlServer,
            Host = "127.0.0.1",
            Port = 1433,
            DatabaseName = "testdb",
            Username = "sa",
            Password = "pwd",
            Options = new DriverProfileOptionsDto
            {
                ExtraSafeParameters = new Dictionary<string, string> { ["Max Pool Size"] = "99999999999999999999" }
            }
        };
        var overflowResp = await _client.PostAsJsonAsync("/api/datasources", overflowDs);
        Assert.Equal(HttpStatusCode.BadRequest, overflowResp.StatusCode);

        var ds = await CreateDataSourceAsync($"NullGuardDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");

        // 3. tasks 包含 null 元素 -> 400
        using var nullTaskJson = new StringContent(
            """{"name":"NullTaskJob","environmentKey":"Dev","tasks":[null]}""",
            Encoding.UTF8,
            "application/json");
        var nullTaskResp = await _client.PostAsync("/api/jobs", nullTaskJson);
        Assert.Equal(HttpStatusCode.BadRequest, nullTaskResp.StatusCode);

        // 4. logicalKeyColumns 包含 null -> 400
        using var nullKeyJson = new StringContent(
            $$"""{"name":"NullKeyJob","environmentKey":"Dev","tasks":[{"sourceDataSourceId":"{{ds.Id}}","sourceTable":"t1","targetDataSourceId":"{{ds.Id}}","targetTable":"t2","logicalKeyColumns":[null]}]}""",
            Encoding.UTF8,
            "application/json");
        var nullKeyResp = await _client.PostAsync("/api/jobs", nullKeyJson);
        Assert.Equal(HttpStatusCode.BadRequest, nullKeyResp.StatusCode);

        // 5. 同请求重复 Task.Id -> 400
        Guid dupTaskId = Guid.NewGuid();
        var dupTaskReq = new UpsertSyncJobRequest
        {
            Name = $"DupTaskJob_{Guid.NewGuid():N}",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest { Id = dupTaskId, SourceDataSourceId = ds.Id, SourceTable = "a", TargetDataSourceId = ds.Id, TargetTable = "a_out" },
                new UpsertSyncTableTaskRequest { Id = dupTaskId, SourceDataSourceId = ds.Id, SourceTable = "b", TargetDataSourceId = ds.Id, TargetTable = "b_out" }
            ]
        };
        var dupTaskResp = await _client.PostAsJsonAsync("/api/jobs", dupTaskReq);
        Assert.Equal(HttpStatusCode.BadRequest, dupTaskResp.StatusCode);

        // 6. 新建作业传入其他作业的 Task.Id -> 后端忽略客户端 ID 重新生成，避免跨作业主键冲突
        var existingJob = await CreateJobAsync($"FirstJob_{Guid.NewGuid():N}", ds.Id, ds.Id);
        Guid foreignTaskId = existingJob.Tasks[0].Id;

        var crossJobReq = new UpsertSyncJobRequest
        {
            Name = $"SecondJob_{Guid.NewGuid():N}",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest { Id = foreignTaskId, SourceDataSourceId = ds.Id, SourceTable = "src_x", TargetDataSourceId = ds.Id, TargetTable = "dst_x" }
            ]
        };
        var crossJobResp = await _client.PostAsJsonAsync("/api/jobs", crossJobReq);
        Assert.Equal(HttpStatusCode.Created, crossJobResp.StatusCode);
        var createdSecond = await crossJobResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>();
        Assert.NotNull(createdSecond);
        Assert.NotEqual(foreignTaskId, createdSecond.Tasks[0].Id);
    }

    /// <summary>
    /// BUG-API-07：活跃作业禁止更新（409 Conflict）；跨 Schema 同表名兜底匹配不得串用他人水位线；
    /// 水位线列变更时后台不得把旧列水位线写回新列。
    /// </summary>
    [Fact]
    public async Task UpdateJob_AndWatermarkGuards_ShouldPreventActiveMutationAndCrossSchemaLeakage()
    {
        var ds = await CreateDataSourceAsync($"ActiveUpdDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");
        var job = await CreateJobAsync($"ActiveUpdJob_{Guid.NewGuid():N}", ds.Id, ds.Id);

        // 1. 插入一条 Running 态 SyncRun -> UpdateJobAsync 必须返回 409 Conflict
        Guid runningId = Guid.NewGuid();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            db.SyncRuns.Add(new SyncRun
            {
                Id = runningId,
                SyncJobId = job.Id,
                JobNameSnapshot = job.Name,
                EnvironmentKey = "Dev",
                TriggerSource = "Manual",
                Status = SyncRunStatus.Running,
                TotalTables = 1,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var updateReq = new UpsertSyncJobRequest
        {
            Name = job.Name,
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    Id = job.Tasks[0].Id,
                    SourceDataSourceId = ds.Id,
                    SourceTable = "src_tbl",
                    TargetDataSourceId = ds.Id,
                    TargetTable = "dst_tbl"
                }
            ]
        };

        var conflictResp = await _client.PostAsJsonAsync($"/api/jobs/{job.Id}/update", updateReq);
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        AssertProblemJson(conflictResp);

        // 将该运行置为终态便于后续清理
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            var r = await db.SyncRuns.SingleAsync(x => x.Id == runningId);
            r.Status = SyncRunStatus.Succeeded;
            await db.SaveChangesAsync();
        }

        // 2. 验证 ApiDtoMapper.ToTaskEntity 跨 Schema 兜底匹配不串用他人水位线
        var existingTasks = new List<SyncTableTask>
        {
            new()
            {
                Id = Guid.NewGuid(),
                SyncJobId = job.Id,
                SourceDataSourceId = ds.Id,
                TargetDataSourceId = ds.Id,
                SourceSchema = "schema_a",
                SourceTable = "orders",
                TargetSchema = "ods_a",
                TargetTable = "orders",
                WatermarkColumn = "updated_at",
                LastWatermarkValue = "2026-01-01T00:00:00Z"
            }
        };

        var schemaBRequest = new UpsertSyncTableTaskRequest
        {
            SourceDataSourceId = ds.Id,
            TargetDataSourceId = ds.Id,
            SourceSchema = "schema_b",
            SourceTable = "orders",
            TargetSchema = "ods_b",
            TargetTable = "orders",
            WatermarkColumn = "updated_at"
        };

        SyncTableTask mappedSchemaB = ApiDtoMapper.ToTaskEntity(schemaBRequest, job.Id, existingTasks: existingTasks);
        Assert.Null(mappedSchemaB.LastWatermarkValue);
        Assert.NotEqual(existingTasks[0].Id, mappedSchemaB.Id);

        // 3. 验证 SyncRunStateStore.PersistTableSuccessAndWatermarkAsync 核对 WatermarkColumn
        await using IsolatedOrchestratorFixture fixture = await IsolatedOrchestratorFixture.CreateAsync();
        Guid isolatedJobId = await fixture.SeedSimpleJobAsync(watermarkColumn: "new_wm_col");
        SyncTableTask persistedTask;
        Guid logId = Guid.NewGuid();
        await using (var db = await fixture.DbContextFactory.CreateDbContextAsync())
        {
            persistedTask = await db.SyncTableTasks.FirstAsync(t => t.SyncJobId == isolatedJobId);
            var run = new SyncRun
            {
                Id = Guid.NewGuid(),
                SyncJobId = isolatedJobId,
                JobNameSnapshot = "wm-test",
                EnvironmentKey = "Dev",
                TriggerSource = "Manual",
                Status = SyncRunStatus.Running,
                TotalTables = 1,
                TableLogs =
                [
                    new SyncTableRunLog
                    {
                        Id = logId,
                        SyncJobId = isolatedJobId,
                        SyncTableTaskId = persistedTask.Id,
                        EnvironmentKey = "Dev",
                        TriggerSource = "Manual",
                        SourceTable = "t1",
                        TargetTable = "t2",
                        Status = SyncRunStatus.Running
                    }
                ]
            };
            db.SyncRuns.Add(run);
            await db.SaveChangesAsync();
        }

        // 用旧快照（WatermarkColumn = "old_wm_col"）提交成功结果 -> 库中 new_wm_col 的 LastWatermarkValue 不得被旧列值覆盖
        var staleSnapshot = new SyncTableTask
        {
            Id = persistedTask.Id,
            WatermarkColumn = "old_wm_col"
        };
        await fixture.StateStore.PersistTableSuccessAndWatermarkAsync(
            staleSnapshot,
            logId,
            new TableSyncResult { RowsRead = 10, RowsWritten = 10, BatchesProcessed = 1, NewWatermarkValue = "999999" },
            sourceSecret: null,
            targetSecret: null);

        await using (var db = await fixture.DbContextFactory.CreateDbContextAsync())
        {
            SyncTableTask reloaded = await db.SyncTableTasks.SingleAsync(t => t.Id == persistedTask.Id);
            Assert.Null(reloaded.LastWatermarkValue);
        }
    }

    /// <summary>
    /// BUG-API-08：GET /api/runs 传入超大 page 时不得发生 32 位整型溢出回绕返回首页数据。
    /// </summary>
    [Fact]
    public async Task GetRuns_HugePageNumber_ShouldReturnEmptyPageInsteadOfOverflowingToZeroOffset()
    {
        var ds = await CreateDataSourceAsync($"PageOverflowDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");
        var job = await CreateJobAsync($"PageOverflowJob_{Guid.NewGuid():N}", ds.Id, ds.Id);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            db.SyncRuns.Add(new SyncRun
            {
                Id = Guid.NewGuid(),
                SyncJobId = job.Id,
                JobNameSnapshot = job.Name,
                EnvironmentKey = "Dev",
                TriggerSource = "Manual",
                Status = SyncRunStatus.Succeeded,
                TotalTables = 1,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var resp = await _client.GetAsync($"/api/runs?jobId={job.Id}&page=20000000&pageSize=200");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var paged = await resp.Content.ReadFromJsonAsync<PagedRunsResponse>();
        Assert.NotNull(paged);
        Assert.Equal(1, paged.TotalCount);
        Assert.Equal(20000000, paged.Page);
        Assert.Empty(paged.Items);
    }

    /// <summary>
    /// BUG-API-09：DataProtection 密钥缺失/失效时解密抛出语义化 CredentialDecryptionException，API 返回 422 及恢复指引而非模糊 500。
    /// </summary>
    [Fact]
    public async Task CredentialDecryptionFailure_ShouldReturn422WithActionableGuidance()
    {
        // 1. 单元测试 DataProtectionCredentialProtector 抛出 CredentialDecryptionException（使用独立临时密钥环模拟密钥丢失）
        var protector1 = new DataProtectionCredentialProtector(new EphemeralDataProtectionProvider());
        var protector2 = new DataProtectionCredentialProtector(new EphemeralDataProtectionProvider());
        string foreignCipher = protector1.Protect("Secret123!");

        var decryptEx = Assert.Throws<CredentialDecryptionException>(() => protector2.Unprotect(foreignCipher));
        Assert.Contains("App_Data/keys", decryptEx.Message);
        Assert.Contains("DataProtection", decryptEx.Message);

        // 2. 端到端 API 验证：将数据源密文替换为另一套密钥环加密的密文后调用 /{id}/test -> 返回 422 ProblemDetails
        var ds = await CreateDataSourceAsync($"BrokenKeyDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            var entity = await db.DataSourceProfiles.SingleAsync(d => d.Id == ds.Id);
            entity.EncryptedPassword = foreignCipher;
            await db.SaveChangesAsync();
        }

        var testResp = await _client.PostAsync($"/api/datasources/{ds.Id}/test", content: null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, testResp.StatusCode);
        AssertProblemJson(testResp);
        string body = await testResp.Content.ReadAsStringAsync();
        Assert.Contains("App_Data/keys", body);
        Assert.DoesNotContain("Secret123!", body);
    }

    /// <summary>
    /// BUG-API-10：SyncRunExecutor 在高频心跳后迅速完成或抛出异常时，须安全收尾在途心跳，绝不抛出 ObjectDisposedException。
    /// </summary>
    [Fact]
    public async Task SyncRunExecutor_RapidHeartbeatsFollowedByFastExit_ShouldDrainCleanlyWithoutDisposedRace()
    {
        await using IsolatedOrchestratorFixture fixture = await IsolatedOrchestratorFixture.CreateAsync(
            pipelineRunner: new RapidHeartbeatPipelineRunner(throwAfterHeartbeat: true));
        Guid jobId = await fixture.SeedSimpleJobAsync();
        SyncRun run = await fixture.Orchestrator.TriggerJobAsync(jobId, "Manual");

        await fixture.Orchestrator.ProcessQueuedRunAsync(run.Id, CancellationToken.None);

        await using var db = await fixture.DbContextFactory.CreateDbContextAsync();
        SyncRun completed = await db.SyncRuns.Include(r => r.TableLogs).SingleAsync(r => r.Id == run.Id);
        Assert.Equal(SyncRunStatus.Failed, completed.Status);
        Assert.Equal(1, completed.FailedTables);
    }

    /// <summary>
    /// BUG-API-11：SecretRedactor 在未传入具体 secrets 时也必须通过正则兜底擦除连接串密码、Basic/Bearer 认证头与 URI 凭据。
    /// </summary>
    [Fact]
    public void SecretRedactor_ShouldScrubCommonSecretPatterns_EvenWithoutExplicitSecrets()
    {
        const string raw =
            "Connection failed: Server=db;Pwd=SuperPwd123;Password=\"Quoted;Secret!\"; " +
            "Authorization: Basic dXNlcjpzZWNyZXQ=; Bearer eyJhbGciOiJIUzI1NiJ9.abc.def; " +
            "uri=postgres://admin:UriPass999@10.0.0.5:5432/prod";

        string? redacted = SecretRedactor.Redact(raw, maxLength: 1024);

        Assert.NotNull(redacted);
        Assert.DoesNotContain("SuperPwd123", redacted);
        Assert.DoesNotContain("Quoted;Secret!", redacted);
        Assert.DoesNotContain("dXNlcjpzZWNyZXQ=", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted);
        Assert.DoesNotContain("UriPass999", redacted);
        Assert.Contains("******", redacted);
    }

    /// <summary>
    /// BUG-API-12：当有界队列已满导致 TriggerJobAsync 入队被取消时，必须补偿将库中 SyncRun 及子日志标为 Cancelled，避免遗留 Queued 僵尸记录。
    /// </summary>
    [Fact]
    public async Task Orchestrator_CancelledEnqueue_ShouldCompensateDatabaseRecordToCancelled()
    {
        await using IsolatedOrchestratorFixture fixture = await IsolatedOrchestratorFixture.CreateAsync(queueCapacity: 1);
        Guid job1 = await fixture.SeedSimpleJobAsync();
        Guid job2 = await fixture.SeedSimpleJobAsync();

        // 占满唯一的队列槽位
        _ = await fixture.Orchestrator.TriggerJobAsync(job1, "Manual");

        // 队列已满，触发 job2 并快速取消，触发入队失败补偿路径
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Orchestrator.TriggerJobAsync(job2, "Manual", ct: cancelCts.Token));

        Assert.False(fixture.Orchestrator.IsJobActive(job2));

        await using var db = await fixture.DbContextFactory.CreateDbContextAsync();
        SyncRun? compensated = await db.SyncRuns
            .Include(r => r.TableLogs)
            .FirstOrDefaultAsync(r => r.SyncJobId == job2);
        Assert.NotNull(compensated);
        Assert.Equal(SyncRunStatus.Cancelled, compensated.Status);
        Assert.NotNull(compensated.FinishedAtUtc);
        Assert.All(compensated.TableLogs, l => Assert.Equal(SyncRunStatus.Cancelled, l.Status));
    }

    /// <summary>
    /// BUG-API-13：全面拦截非法枚举整数、负并发度、同阶段重复目标表、无效环境、越界驱动参数、被引用数据源篡改引擎与非法环境变量键值。
    /// </summary>
    [Fact]
    public async Task StrictValidation_ShouldRejectInvalidEnums_Options_EnvVars_AndReferencedEngineMutation()
    {
        // 1. 非法环境变量键名、空值与大小写重复键 -> 400
        using var badEnvVarsJson = new StringContent(
            """{"key":"BadVarEnv1","name":"Bad","variables":{"bad-var!":"x"}}""",
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/environments", badEnvVarsJson)).StatusCode);

        using var nullEnvVarJson = new StringContent(
            """{"key":"BadVarEnv2","name":"Bad","variables":{"NULL_VAR":null}}""",
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/environments", nullEnvVarJson)).StatusCode);

        using var dupCaseEnvVarJson = new StringContent(
            """{"key":"BadVarEnv3","name":"Bad","variables":{"db_host":"1","DB_HOST":"2"}}""",
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/environments", dupCaseEnvVarJson)).StatusCode);

        // 2. 数据源不存在环境 & 驱动参数越界 -> 400
        var missingEnvDs = new UpsertDataSourceRequest
        {
            Name = $"BadEnvDs_{Guid.NewGuid():N}",
            Engine = DbEngine.Doris,
            Host = "127.0.0.1",
            Port = 9030,
            DatabaseName = "ods",
            Username = "root",
            EnvironmentKey = "NonExistentEnv999"
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/datasources", missingEnvDs)).StatusCode);

        var badOptionsDs = new UpsertDataSourceRequest
        {
            Name = $"BadOptDs_{Guid.NewGuid():N}",
            Engine = DbEngine.Doris,
            Host = "127.0.0.1",
            Port = 9030,
            DatabaseName = "ods",
            Username = "root",
            Options = new DriverProfileOptionsDto
            {
                CommandTimeoutSeconds = -10,
                BatchSizeOverride = -5,
                Doris = new DorisDriverOptionsDto { FeHttpPort = 99999, BeHttpPort = 99999, MaxFilterRatio = -5.0 }
            }
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/datasources", badOptionsDs)).StatusCode);

        // 3. 合法数据源 + 作业 -> 非法枚举/负并发度/同阶段重复目标表 -> 400
        var ds = await CreateDataSourceAsync($"StrictValDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");
        using var badEnumJobJson = new StringContent(
            $$"""
            {
              "name": "BadEnumJob_{{Guid.NewGuid():N}}",
              "environmentKey": "Dev",
              "maxParallelTables": -5,
              "tasks": [
                {
                  "sourceDataSourceId": "{{ds.Id}}",
                  "sourceTable": "t1",
                  "targetDataSourceId": "{{ds.Id}}",
                  "targetTable": "t2",
                  "syncMode": 999,
                  "schemaSyncPolicy": 999,
                  "oracleEmptyStringPolicy": 999,
                  "highPrecisionNumericPolicy": 999
                }
              ]
            }
            """,
            Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/jobs", badEnumJobJson)).StatusCode);

        var dupTargetJob = new UpsertSyncJobRequest
        {
            Name = $"DupTargetJob_{Guid.NewGuid():N}",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest { ExecutionStage = 1, SourceDataSourceId = ds.Id, SourceTable = "s1", TargetDataSourceId = ds.Id, TargetTable = "same_dst" },
                new UpsertSyncTableTaskRequest { ExecutionStage = 1, SourceDataSourceId = ds.Id, SourceTable = "s2", TargetDataSourceId = ds.Id, TargetTable = "SAME_DST" }
            ]
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/jobs", dupTargetJob)).StatusCode);

        // 4. 被作业引用的数据源禁止修改 Engine -> 409 Conflict
        _ = await CreateJobAsync($"RefEngineJob_{Guid.NewGuid():N}", ds.Id, ds.Id);
        var changeEngineReq = new UpsertDataSourceRequest
        {
            Name = ds.Name,
            Engine = DbEngine.Oracle,
            Host = ds.Host,
            Port = 1521,
            DatabaseName = ds.DatabaseName,
            Username = ds.Username
        };
        var changeEngineResp = await _client.PostAsJsonAsync($"/api/datasources/{ds.Id}/update", changeEngineReq);
        Assert.Equal(HttpStatusCode.Conflict, changeEngineResp.StatusCode);
        AssertProblemJson(changeEngineResp);
    }

    /// <summary>
    /// BUG-API-14：GET /api/jobs 仅按 SQL 分组投影最新运行摘要，正确返回各作业最新一条运行的 ID、状态与时间。
    /// </summary>
    [Fact]
    public async Task GetJobs_ShouldProjectLatestRunPerJobAccurately()
    {
        var ds = await CreateDataSourceAsync($"LatestRunDs_{Guid.NewGuid():N}", DbEngine.Postgres, "127.0.0.1", 5432, "u", "p");
        var job = await CreateJobAsync($"LatestRunJob_{Guid.NewGuid():N}", ds.Id, ds.Id);

        Guid olderRunId = Guid.NewGuid();
        Guid newerRunId = Guid.NewGuid();
        DateTime olderTime = DateTime.UtcNow.AddMinutes(-10);
        DateTime newerTime = DateTime.UtcNow.AddMinutes(-1);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            db.SyncRuns.AddRange(
                new SyncRun
                {
                    Id = olderRunId,
                    SyncJobId = job.Id,
                    JobNameSnapshot = job.Name,
                    EnvironmentKey = "Dev",
                    TriggerSource = "Manual",
                    Status = SyncRunStatus.Failed,
                    TotalTables = 1,
                    CreatedAtUtc = olderTime,
                    DiagnosticExcerpt = new string('X', 8000)
                },
                new SyncRun
                {
                    Id = newerRunId,
                    SyncJobId = job.Id,
                    JobNameSnapshot = job.Name,
                    EnvironmentKey = "Dev",
                    TriggerSource = "Manual",
                    Status = SyncRunStatus.Succeeded,
                    TotalTables = 1,
                    CreatedAtUtc = newerTime
                });
            await db.SaveChangesAsync();
        }

        var listResp = await _client.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var jobs = await listResp.Content.ReadFromJsonAsync<List<SyncJobSummaryResponse>>();
        Assert.NotNull(jobs);
        var summary = Assert.Single(jobs, j => j.Id == job.Id);
        Assert.Equal(newerRunId, summary.LastRunId);
        Assert.Equal(SyncRunStatus.Succeeded, summary.LastRunStatus);
    }

    /// <summary>
    /// BUG-API-15：查询参数传入非法枚举字符串或越界整数必须统一返回 application/problem+json 400（禁止空体 400）。
    /// </summary>
    [Theory]
    [InlineData("/api/runs?status=Bogus")]
    [InlineData("/api/runs?status=999")]
    [InlineData("/api/datasources?engine=Bogus")]
    [InlineData("/api/datasources?engine=999")]
    public async Task InvalidQueryEnumParameters_ShouldReturnProblemDetails400(string url)
    {
        var resp = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        AssertProblemJson(resp);

        string body = await resp.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(body));
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
    }

    /// <summary>
    /// BUG-API-16：SqliteJsonValueConverters 对 null 列表必须输出 "[]" 且快照比较器不抛 JsonException。
    /// </summary>
    [Fact]
    public void SqliteJsonValueConverters_NullLists_ShouldSerializeAsEmptyJsonArrayAndSnapshotSafely()
    {
        string serializedStrings = SqliteJsonValueConverters.StringListConverter.ConvertToProviderTyped(null!);
        Assert.Equal("[]", serializedStrings);
        List<string> snapshotStrings = SqliteJsonValueConverters.StringListComparer.Snapshot(null!);
        Assert.Empty(snapshotStrings);

        string serializedMappings = SqliteJsonValueConverters.ColumnMappingsConverter.ConvertToProviderTyped(null!);
        Assert.Equal("[]", serializedMappings);
        List<ColumnMapping> snapshotMappings = SqliteJsonValueConverters.ColumnMappingsComparer.Snapshot(null!);
        Assert.Empty(snapshotMappings);
    }

    /// <summary>
    /// BUG-API-17：启动崩溃自愈 CleanupStaleRunsAsync 必须重算父级 SyncRun 的 SucceededTables/FailedTables/Rows/Batches 聚合指标。
    /// </summary>
    [Fact]
    public async Task DatabaseInitializer_CleanupStaleRuns_ShouldRecalculateParentSummaryCounters()
    {
        await using IsolatedOrchestratorFixture fixture = await IsolatedOrchestratorFixture.CreateAsync();
        Guid jobId = await fixture.SeedSimpleJobAsync();
        Guid runId = Guid.NewGuid();

        await using (var db = await fixture.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncRuns.Add(new SyncRun
            {
                Id = runId,
                SyncJobId = jobId,
                JobNameSnapshot = "crash-job",
                EnvironmentKey = "Dev",
                TriggerSource = "Manual",
                Status = SyncRunStatus.Running,
                TotalTables = 3,
                SucceededTables = 0,
                FailedTables = 0,
                RowsRead = 0,
                RowsWritten = 0,
                BatchesProcessed = 0,
                TableLogs =
                [
                    new SyncTableRunLog
                    {
                        SyncJobId = jobId,
                        SyncTableTaskId = Guid.NewGuid(),
                        EnvironmentKey = "Dev",
                        TriggerSource = "Manual",
                        SourceTable = "t1",
                        TargetTable = "t1",
                        Status = SyncRunStatus.Succeeded,
                        RowsRead = 120,
                        RowsWritten = 120,
                        BatchesProcessed = 3
                    },
                    new SyncTableRunLog
                    {
                        SyncJobId = jobId,
                        SyncTableTaskId = Guid.NewGuid(),
                        EnvironmentKey = "Dev",
                        TriggerSource = "Manual",
                        SourceTable = "t2",
                        TargetTable = "t2",
                        Status = SyncRunStatus.Running,
                        RowsRead = 50,
                        RowsWritten = 40,
                        BatchesProcessed = 1
                    },
                    new SyncTableRunLog
                    {
                        SyncJobId = jobId,
                        SyncTableTaskId = Guid.NewGuid(),
                        EnvironmentKey = "Dev",
                        TriggerSource = "Manual",
                        SourceTable = "t3",
                        TargetTable = "t3",
                        Status = SyncRunStatus.Queued
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var initializer = new SynchronizerDatabaseInitializer(
            fixture.DbContextFactory,
            NullLogger<SynchronizerDatabaseInitializer>.Instance);
        await initializer.InitializeAsync();

        await using (var db = await fixture.DbContextFactory.CreateDbContextAsync())
        {
            SyncRun healed = await db.SyncRuns.Include(r => r.TableLogs).SingleAsync(r => r.Id == runId);
            Assert.Equal(SyncRunStatus.Failed, healed.Status);
            Assert.Equal(1, healed.SucceededTables);
            Assert.Equal(2, healed.FailedTables);
            Assert.Equal(170, healed.RowsRead);
            Assert.Equal(160, healed.RowsWritten);
            Assert.Equal(4, healed.BatchesProcessed);
            Assert.Contains(SynchronizerDatabaseInitializer.HostRestartErrorSummary, healed.ErrorSummary);
        }
    }

    private static TestAdHocDataSourceRequest BuildAdHocTest(
        Guid existingId,
        DbEngine engine,
        string host,
        int port,
        string username,
        string? envKey,
        bool useSsl) =>
        new()
        {
            ExistingDataSourceId = existingId,
            Engine = engine,
            Host = host,
            Port = port,
            DatabaseName = "testdb",
            Username = username,
            Password = null,
            EnvironmentKey = envKey,
            Options = new DriverProfileOptionsDto { UseSsl = useSsl, ConnectTimeoutSeconds = 2 }
        };

    private static DiscoverDatabasesRequest BuildDiscoverReq(
        Guid existingId,
        DbEngine engine,
        string host,
        int port,
        string username,
        string? envKey,
        bool useSsl) =>
        new()
        {
            ExistingDataSourceId = existingId,
            Engine = engine,
            Host = host,
            Port = port,
            DatabaseName = "testdb",
            Username = username,
            Password = null,
            EnvironmentKey = envKey,
            Options = new DriverProfileOptionsDto { UseSsl = useSsl, ConnectTimeoutSeconds = 2 }
        };

    private static HttpContent CreateChunkedJsonContent(string json)
    {
        var content = new PushStreamContentLike(json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    private static void AssertProblemJson(HttpResponseMessage response)
    {
        Assert.Contains(
            "problem+json",
            response.Content.Headers.ContentType?.MediaType ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DataSourceResponse> CreateDataSourceAsync(
        string name,
        DbEngine engine,
        string host,
        int port,
        string username,
        string password,
        string? environmentKey = null,
        bool useSsl = false)
    {
        var req = new UpsertDataSourceRequest
        {
            Name = name,
            Engine = engine,
            Host = host,
            Port = port,
            DatabaseName = "testdb",
            Username = username,
            Password = password,
            EnvironmentKey = environmentKey,
            Options = new DriverProfileOptionsDto { UseSsl = useSsl }
        };
        var resp = await _client.PostAsJsonAsync("/api/datasources", req);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<DataSourceResponse>())!;
    }

    private async Task<SyncJobDetailResponse> CreateJobAsync(string name, Guid sourceDsId, Guid targetDsId)
    {
        var req = new UpsertSyncJobRequest
        {
            Name = name,
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = sourceDsId,
                    SourceTable = "src_tbl",
                    TargetDataSourceId = targetDsId,
                    TargetTable = "dst_tbl",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        };
        var resp = await _client.PostAsJsonAsync("/api/jobs", req);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SyncJobDetailResponse>())!;
    }

    /// <summary>
    /// 不提供 Content-Length 的流式 JSON 内容，模拟 HTTP/1.1 Transfer-Encoding: chunked 或 HTTP/2 流式请求体。
    /// </summary>
    private sealed class PushStreamContentLike(string json) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(json);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    /// <summary>
    /// 模拟高频发射心跳回调后立刻退出或抛错的测试管道执行器（用于验证 BUG-API-10 心跳收尾无释放竞态）。
    /// </summary>
    private sealed class RapidHeartbeatPipelineRunner(bool throwAfterHeartbeat) : ISyncPipelineRunner
    {
        public Task<TableSyncResult> ExecuteTableSyncAsync(
            ResolvedConnectionContext source,
            ResolvedConnectionContext target,
            SyncTableTask task,
            Action<SyncBatchProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            for (int i = 1; i <= 5; i++)
            {
                onProgress?.Invoke(new SyncBatchProgress
                {
                    BatchSequence = i,
                    BatchRows = 100,
                    CumulativeRowsWritten = i * 100,
                    EstimatedBatchBytes = 4096,
                    TimestampUtc = DateTime.UtcNow
                });
            }

            if (throwAfterHeartbeat)
            {
                throw new InvalidOperationException("Simulated deterministic pipeline failure after heartbeats.");
            }

            return Task.FromResult(new TableSyncResult { RowsRead = 500, RowsWritten = 500, BatchesProcessed = 5 });
        }
    }

    /// <summary>
    /// 隔离 SQLite 编排器测试夹具：每个测试独立建库并在结束时自动清理。
    /// </summary>
    private sealed class IsolatedOrchestratorFixture : IAsyncDisposable
    {
        private readonly string _tempDir;
        private readonly ServiceProvider _serviceProvider;

        private IsolatedOrchestratorFixture(
            string tempDir,
            ServiceProvider serviceProvider,
            IDbContextFactory<SynchronizerDbContext> dbContextFactory,
            SyncRunStateStore stateStore,
            NativeSyncJobOrchestrator orchestrator)
        {
            _tempDir = tempDir;
            _serviceProvider = serviceProvider;
            DbContextFactory = dbContextFactory;
            StateStore = stateStore;
            Orchestrator = orchestrator;
        }

        public IDbContextFactory<SynchronizerDbContext> DbContextFactory { get; }

        public SyncRunStateStore StateStore { get; }

        public NativeSyncJobOrchestrator Orchestrator { get; }

        public static async Task<IsolatedOrchestratorFixture> CreateAsync(
            int queueCapacity = 256,
            ISyncPipelineRunner? pipelineRunner = null)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"etlkit-orch-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string dbPath = Path.Combine(tempDir, "orch.db");

            var services = new ServiceCollection();
            services.AddDataProtection();
            services.AddPooledDbContextFactory<SynchronizerDbContext>(opt =>
                opt.UseSqlite($"Data Source={dbPath}"));
            services.AddSingleton<IEnvironmentInterpolator, EnvironmentInterpolator>();
            services.AddSingleton<ICredentialProtector, DataProtectionCredentialProtector>();
            services.AddSingleton<ISyncPipelineRunner>(pipelineRunner ?? new RapidHeartbeatPipelineRunner(throwAfterHeartbeat: false));

            ServiceProvider sp = services.BuildServiceProvider();
            var factory = sp.GetRequiredService<IDbContextFactory<SynchronizerDbContext>>();
            var initializer = new SynchronizerDatabaseInitializer(factory, NullLogger<SynchronizerDatabaseInitializer>.Instance);
            await initializer.InitializeAsync();

            var stateStore = new SyncRunStateStore(factory);
            var executor = new SyncRunExecutor(
                stateStore,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IEnvironmentInterpolator>(),
                sp.GetRequiredService<ICredentialProtector>(),
                NullLogger<SyncRunExecutor>.Instance);
            var orchestrator = new NativeSyncJobOrchestrator(
                factory,
                executor,
                NullLogger<NativeSyncJobOrchestrator>.Instance,
                queueCapacity);

            return new IsolatedOrchestratorFixture(tempDir, sp, factory, stateStore, orchestrator);
        }

        public async Task<Guid> SeedSimpleJobAsync(string? watermarkColumn = null)
        {
            await using var db = await DbContextFactory.CreateDbContextAsync();
            var ds = new DataSourceProfile
            {
                Id = Guid.NewGuid(),
                Name = $"IsoDs_{Guid.NewGuid():N}",
                Engine = DbEngine.Postgres,
                Host = "127.0.0.1",
                Port = 5432,
                DatabaseName = "testdb",
                Username = "u"
            };
            db.DataSourceProfiles.Add(ds);

            var job = new SyncJob
            {
                Id = Guid.NewGuid(),
                Name = $"IsoJob_{Guid.NewGuid():N}",
                EnvironmentKey = "Dev",
                MaxRetryAttempts = 0,
                Tasks =
                [
                    new SyncTableTask
                    {
                        Id = Guid.NewGuid(),
                        SourceDataSourceId = ds.Id,
                        SourceTable = "src_t",
                        TargetDataSourceId = ds.Id,
                        TargetTable = "dst_t",
                        SyncMode = SyncMode.FullOverwrite,
                        WatermarkColumn = watermarkColumn
                    }
                ]
            };
            db.SyncJobs.Add(job);
            await db.SaveChangesAsync();
            return job.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await _serviceProvider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // 忽略临时测试目录短暂占用
            }
        }
    }
}
