using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Orchestration;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 体验与安全升级后端回归测试：覆盖作业摘要数据源轻量引用去重脱敏、账号快捷启停与防自停/自降级、
/// 防爆破一键解锁、浏览器标准 IANA 时区 Cron 计算与全站 OpenAPI GET/POST 护栏。
/// </summary>
public sealed class UxBackendUpgradeTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 验证 <c>GET /api/jobs</c>、<c>POST /api/jobs/{id}/enabled</c> 与 <c>POST /api/jobs/{id}/transfer-owner</c>
    /// 均返回去重且按名称排序的 <c>sourceDataSources</c> 与 <c>targetDataSources</c>，且绝不泄露任何敏感连接字段。
    /// </summary>
    [Fact]
    public async Task JobSummaryEndpoints_ShouldReturnDistinctNonSensitiveDataSourceRefs()
    {
        using var factory = new IsolatedUpgradeWebApplicationFactory();
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory,
            IsolatedUpgradeWebApplicationFactory.AdminUsername,
            IsolatedUpgradeWebApplicationFactory.AdminPassword);

        AuthUserResponse opUser = await CreateUserAsync(adminClient, "ops_ref", "运维引用测试", "OpsRefPass!2026", UserRole.Operator);

        DataSourceResponse srcB = await CreateDataSourceAsync(
            adminClient, "B_Source_MySql", DbEngine.MySql, 3306, DataSourceShareScope.SharedReadOnly);
        DataSourceResponse srcA = await CreateDataSourceAsync(
            adminClient, "A_Source_SqlServer", DbEngine.SqlServer, 1433, DataSourceShareScope.Private);
        DataSourceResponse dstDoris = await CreateDataSourceAsync(
            adminClient, "Z_Target_Doris", DbEngine.Doris, 9030, DataSourceShareScope.SharedReadWrite);

        // 作业包含 3 个子表任务，故意重复引用 srcA 与 dstDoris 以验证后端去重与按名称升序排序。
        HttpResponseMessage createResp = await adminClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "MultiDsSummaryJob",
            EnvironmentKey = "Dev",
            IsEnabled = true,
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    ExecutionStage = 1,
                    SourceDataSourceId = srcB.Id,
                    SourceTable = "orders",
                    TargetDataSourceId = dstDoris.Id,
                    TargetTable = "ods_orders",
                    SyncMode = SyncMode.FullOverwrite
                },
                new UpsertSyncTableTaskRequest
                {
                    ExecutionStage = 1,
                    SourceDataSourceId = srcA.Id,
                    SourceTable = "customers",
                    TargetDataSourceId = dstDoris.Id,
                    TargetTable = "ods_customers",
                    SyncMode = SyncMode.FullOverwrite
                },
                new UpsertSyncTableTaskRequest
                {
                    ExecutionStage = 2,
                    SourceDataSourceId = srcA.Id,
                    SourceTable = "order_items",
                    TargetDataSourceId = dstDoris.Id,
                    TargetTable = "ods_order_items",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        SyncJobDetailResponse created = (await createResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>(JsonOptions))!;
        AssertExpectedRefs(created, srcA, srcB, dstDoris);

        // 1. GET /api/jobs 返回去重且不含敏感字段的数据源轻量引用
        HttpResponseMessage listResp = await adminClient.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        string rawListJson = await listResp.Content.ReadAsStringAsync();

        using (var doc = JsonDocument.Parse(rawListJson))
        {
            JsonElement jobElem = doc.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == created.Id);
            AssertNoSensitiveFields(jobElem.GetProperty("sourceDataSources"));
            AssertNoSensitiveFields(jobElem.GetProperty("targetDataSources"));
        }

        List<SyncJobSummaryResponse> list = JsonSerializer.Deserialize<List<SyncJobSummaryResponse>>(rawListJson, JsonOptions)!;
        SyncJobSummaryResponse listedJob = Assert.Single(list, j => j.Id == created.Id);
        AssertExpectedRefs(listedJob, srcA, srcB, dstDoris);

        // 2. POST /api/jobs/{id}/enabled 同样携带完整数据源轻量引用
        HttpResponseMessage toggleResp = await adminClient.PostAsJsonAsync(
            $"/api/jobs/{created.Id}/enabled",
            new SetJobEnabledRequest { IsEnabled = false });
        Assert.Equal(HttpStatusCode.OK, toggleResp.StatusCode);
        SyncJobSummaryResponse toggled = (await toggleResp.Content.ReadFromJsonAsync<SyncJobSummaryResponse>(JsonOptions))!;
        Assert.False(toggled.IsEnabled);
        AssertExpectedRefs(toggled, srcA, srcB, dstDoris);

        // 3. POST /api/jobs/{id}/transfer-owner 同样携带完整数据源轻量引用
        HttpResponseMessage transferResp = await adminClient.PostAsJsonAsync(
            $"/api/jobs/{created.Id}/transfer-owner",
            new TransferOwnerRequest { TargetUserId = opUser.Id });
        Assert.Equal(HttpStatusCode.OK, transferResp.StatusCode);
        SyncJobSummaryResponse transferred = (await transferResp.Content.ReadFromJsonAsync<SyncJobSummaryResponse>(JsonOptions))!;
        Assert.Equal(opUser.Id, transferred.OwnerUserId);
        AssertExpectedRefs(transferred, srcA, srcB, dstDoris);
    }

    /// <summary>
    /// 验证 <c>POST /api/users/{id}/status</c> 停用立即清空 <c>AuthSessions</c> 吊销旧 Token（401）并阻断登录（403），
    /// 重新启用恢复登录（200）并清零旧锁定态；同时验证防自停、防自降级与末管理员停用均返回 409 Conflict。
    /// </summary>
    [Fact]
    public async Task UserStatusToggle_ShouldRevokeSessionsBlockLoginReenableAndEnforceSelfAndLastAdminGuards()
    {
        using var factory = new IsolatedUpgradeWebApplicationFactory();
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory,
            IsolatedUpgradeWebApplicationFactory.AdminUsername,
            IsolatedUpgradeWebApplicationFactory.AdminPassword);

        AuthUserResponse adminMe = (await adminClient.GetFromJsonAsync<AuthUserResponse>("/api/auth/me", JsonOptions))!;
        AuthUserResponse opUser = await CreateUserAsync(adminClient, "ops_toggle", "启停测试员", "OpsToggle!2026", UserRole.Operator);
        AuthUserResponse secondAdmin = await CreateUserAsync(adminClient, "admin_second", "第二管理员", "AdminSecond!2026", UserRole.Admin);

        using HttpClient opClient = await CreateAuthenticatedClientAsync(factory, "ops_toggle", "OpsToggle!2026");
        Assert.Equal(HttpStatusCode.OK, (await opClient.GetAsync("/api/auth/me")).StatusCode);

        // 非管理员调用 /status 与 /unlock 必须返 403
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await opClient.PostAsJsonAsync($"/api/users/{opUser.Id}/status", new SetUserEnabledRequest { IsEnabled = false })).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await opClient.PostAsync($"/api/users/{opUser.Id}/unlock", content: null)).StatusCode);

        // 1. 即使存在第二管理员，当前登录管理员仍禁止通过 /status 或 /update 停用/降级自己（均返 409）
        HttpResponseMessage selfDisableStatusResp = await adminClient.PostAsJsonAsync(
            $"/api/users/{adminMe.Id}/status",
            new SetUserEnabledRequest { IsEnabled = false });
        Assert.Equal(HttpStatusCode.Conflict, selfDisableStatusResp.StatusCode);

        HttpResponseMessage selfDisableUpdateResp = await adminClient.PostAsJsonAsync(
            $"/api/users/{adminMe.Id}/update",
            new UpdateUserRequest { DisplayName = adminMe.DisplayName, Role = UserRole.Admin, IsEnabled = false });
        Assert.Equal(HttpStatusCode.Conflict, selfDisableUpdateResp.StatusCode);

        HttpResponseMessage selfDemoteUpdateResp = await adminClient.PostAsJsonAsync(
            $"/api/users/{adminMe.Id}/update",
            new UpdateUserRequest { DisplayName = adminMe.DisplayName, Role = UserRole.Operator, IsEnabled = true });
        Assert.Equal(HttpStatusCode.Conflict, selfDemoteUpdateResp.StatusCode);

        // 2. 停用第二管理员后，仅剩当前管理员时继续尝试停用自己仍返 409（同时覆盖末管理员保护）
        HttpResponseMessage disableSecondAdminResp = await adminClient.PostAsJsonAsync(
            $"/api/users/{secondAdmin.Id}/status",
            new SetUserEnabledRequest { IsEnabled = false });
        Assert.Equal(HttpStatusCode.OK, disableSecondAdminResp.StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await adminClient.PostAsJsonAsync($"/api/users/{adminMe.Id}/status", new SetUserEnabledRequest { IsEnabled = false })).StatusCode);

        // 3. 停用 Operator：立即删除 AuthSessions 中该用户全部活跃会话，旧 Token 立即 401，重新登录返 403
        HttpResponseMessage disableOpResp = await adminClient.PostAsJsonAsync(
            $"/api/users/{opUser.Id}/status",
            new SetUserEnabledRequest { IsEnabled = false });
        Assert.Equal(HttpStatusCode.OK, disableOpResp.StatusCode);
        AuthUserResponse disabledOp = (await disableOpResp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions))!;
        Assert.False(disabledOp.IsEnabled);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            int remainingSessions = await db.AuthSessions.CountAsync(s => s.UserId == opUser.Id);
            Assert.Equal(0, remainingSessions);

            // 顺带写入过期前的残留锁定记录，验证重新启用时会自动清零
            UserAccount tracked = await db.UserAccounts.SingleAsync(u => u.Id == opUser.Id);
            tracked.FailedLoginAttempts = 5;
            tracked.LockoutEndUtc = DateTime.UtcNow.AddMinutes(10);
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await opClient.GetAsync("/api/auth/me")).StatusCode);

        HttpResponseMessage disabledLoginResp = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "ops_toggle",
            Password = "OpsToggle!2026"
        });
        Assert.Equal(HttpStatusCode.Forbidden, disabledLoginResp.StatusCode);

        // 4. 重新启用 Operator：同步清理旧锁定计数，允许立即登录（200）
        HttpResponseMessage enableOpResp = await adminClient.PostAsJsonAsync(
            $"/api/users/{opUser.Id}/status",
            new SetUserEnabledRequest { IsEnabled = true });
        Assert.Equal(HttpStatusCode.OK, enableOpResp.StatusCode);
        AuthUserResponse enabledOp = (await enableOpResp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions))!;
        Assert.True(enabledOp.IsEnabled);
        Assert.False(enabledOp.IsLockedOut);
        Assert.Null(enabledOp.LockoutEndUtc);

        HttpResponseMessage reenableLoginResp = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "ops_toggle",
            Password = "OpsToggle!2026"
        });
        Assert.Equal(HttpStatusCode.OK, reenableLoginResp.StatusCode);
    }

    /// <summary>
    /// 验证连续 5 次错密触发防爆破锁定（429、用户列表展示 <c>isLockedOut: true</c> 与 <c>lockoutEndUtc</c>）后，
    /// 管理员调用 <c>POST /api/users/{id}/unlock</c> 一键解锁并立即恢复登录（200）。
    /// </summary>
    [Fact]
    public async Task BruteForceLockout_AndAdminUnlock_ShouldExposeLockoutStateAndRestoreLoginImmediately()
    {
        using var factory = new IsolatedUpgradeWebApplicationFactory();
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory,
            IsolatedUpgradeWebApplicationFactory.AdminUsername,
            IsolatedUpgradeWebApplicationFactory.AdminPassword);

        AuthUserResponse lockedCandidate = await CreateUserAsync(adminClient, "locked_user", "锁定测试员", "CorrectPass!2026", UserRole.Viewer);
        using HttpClient anonClient = factory.CreateClient();

        // 连续 4 次错密返回 401，第 5 次触发防爆破锁定返回 429
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            HttpResponseMessage failResp = await anonClient.PostAsJsonAsync("/api/auth/login", new LoginRequest
            {
                Username = "locked_user",
                Password = "WrongPassword!999"
            });
            Assert.Equal(HttpStatusCode.Unauthorized, failResp.StatusCode);
        }

        HttpResponseMessage lockResp = await anonClient.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "locked_user",
            Password = "WrongPassword!999"
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, lockResp.StatusCode);

        // 管理端用户列表实时计算 isLockedOut = true 且带非空 lockoutEndUtc
        List<AuthUserResponse> users = (await adminClient.GetFromJsonAsync<List<AuthUserResponse>>("/api/users", JsonOptions))!;
        AuthUserResponse listedLocked = Assert.Single(users, u => u.Id == lockedCandidate.Id);
        Assert.True(listedLocked.IsLockedOut);
        Assert.NotNull(listedLocked.LockoutEndUtc);
        Assert.True(listedLocked.LockoutEndUtc!.Value > DateTime.UtcNow.AddMinutes(-1));

        // 管理员调用 POST /api/users/{id}/unlock 一键解锁
        HttpResponseMessage unlockResp = await adminClient.PostAsync($"/api/users/{lockedCandidate.Id}/unlock", content: null);
        Assert.Equal(HttpStatusCode.OK, unlockResp.StatusCode);
        AuthUserResponse unlocked = (await unlockResp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions))!;
        Assert.False(unlocked.IsLockedOut);
        Assert.Null(unlocked.LockoutEndUtc);

        // 解锁不存在用户返 404
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.PostAsync($"/api/users/{Guid.NewGuid()}/unlock", content: null)).StatusCode);

        // 解锁后立即使用正确密码登录返回 200
        HttpResponseMessage loginAfterUnlock = await anonClient.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "locked_user",
            Password = "CorrectPass!2026"
        });
        Assert.Equal(HttpStatusCode.OK, loginAfterUnlock.StatusCode);
    }

    /// <summary>
    /// 验证浏览器标准 IANA 时区（<c>Asia/Shanghai</c>、<c>America/New_York</c>、<c>Europe/London</c>、<c>Asia/Tokyo</c>）
    /// 在 <see cref="CronScheduleParser"/> 与 <c>POST /api/jobs</c> 端到端链路中均能准确解析并计算 <c>nextRunAtUtc</c>。
    /// </summary>
    [Fact]
    public async Task BrowserIanaTimeZones_ShouldValidateAndComputeNextRunAtUtcAcrossUnitAndApi()
    {
        string[] browserIanaZones = ["Asia/Shanghai", "America/New_York", "Europe/London", "Asia/Tokyo", "UTC", "Etc/UTC"];
        var baselineUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        foreach (string tzId in browserIanaZones)
        {
            Assert.True(CronScheduleParser.TryResolveTimeZone(tzId, out TimeZoneInfo tz, out string? error), $"Expected {tzId} to resolve, got: {error}");
            Assert.Null(error);
            Assert.NotNull(tz);

            DateTime? nextUtc = CronScheduleParser.GetNextOccurrenceUtc("0 9 * * *", tzId, baselineUtc);
            Assert.NotNull(nextUtc);
            Assert.True(nextUtc!.Value > baselineUtc);
        }

        // 精确核对 Asia/Shanghai (UTC+8)：每天 09:00 对应 01:00 UTC
        DateTime? shanghaiNext = CronScheduleParser.GetNextOccurrenceUtc("0 9 * * *", "Asia/Shanghai", baselineUtc);
        Assert.Equal(new DateTime(2026, 6, 1, 1, 0, 0, DateTimeKind.Utc), shanghaiNext);

        // 非法时区标识必须被拦截
        Assert.False(CronScheduleParser.TryResolveTimeZone("Mars/Olympus_Mons", out _, out string? badTzError));
        Assert.False(string.IsNullOrWhiteSpace(badTzError));

        // 端到端通过 POST /api/jobs 使用 Asia/Shanghai 创建 Cron 作业
        using var factory = new IsolatedUpgradeWebApplicationFactory();
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory,
            IsolatedUpgradeWebApplicationFactory.AdminUsername,
            IsolatedUpgradeWebApplicationFactory.AdminPassword);

        DataSourceResponse ds = await CreateDataSourceAsync(adminClient, "TzTestPg", DbEngine.Postgres, 5432, DataSourceShareScope.Private);

        HttpResponseMessage createResp = await adminClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "ShanghaiCronJob",
            EnvironmentKey = "Dev",
            CronExpression = "0 9 * * *",
            TimeZoneId = "Asia/Shanghai",
            IsEnabled = true,
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = ds.Id,
                    SourceTable = "src_orders",
                    TargetDataSourceId = ds.Id,
                    TargetTable = "dst_orders",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        SyncJobDetailResponse created = (await createResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>(JsonOptions))!;
        Assert.Equal("Asia/Shanghai", created.TimeZoneId);
        Assert.NotNull(created.NextRunAtUtc);
        Assert.True(created.NextRunAtUtc!.Value > DateTime.UtcNow.AddMinutes(-1));

        // 验证 /openapi/v1.json 暴露了新的 POST 端点且全站维持 0 非 GET/POST
        string openApiJson = await factory.CreateClient().GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(openApiJson);
        JsonElement paths = doc.RootElement.GetProperty("paths");

        Assert.True(paths.GetProperty("/api/users/{id}/status").GetProperty("post").TryGetProperty("security", out _));
        Assert.True(paths.GetProperty("/api/users/{id}/unlock").GetProperty("post").TryGetProperty("security", out _));

        var forbiddenMethods = new List<string>();
        foreach (JsonProperty pathProp in paths.EnumerateObject())
        {
            foreach (JsonProperty opProp in pathProp.Value.EnumerateObject())
            {
                string method = opProp.Name.ToLowerInvariant();
                if (method is "parameters" or "servers" or "summary" or "description")
                {
                    continue;
                }

                if (method is not ("get" or "post"))
                {
                    forbiddenMethods.Add($"{method.ToUpperInvariant()} {pathProp.Name}");
                }
            }
        }

        Assert.Empty(forbiddenMethods);
    }

    private static void AssertExpectedRefs(
        SyncJobSummaryResponse summary,
        DataSourceResponse srcA,
        DataSourceResponse srcB,
        DataSourceResponse dstDoris)
    {
        Assert.Equal(2, summary.SourceDataSources.Count);
        Assert.Equal(srcA.Id, summary.SourceDataSources[0].Id);
        Assert.Equal("A_Source_SqlServer", summary.SourceDataSources[0].Name);
        Assert.Equal(DbEngine.SqlServer, summary.SourceDataSources[0].Engine);
        Assert.Equal(DataSourceShareScope.Private, summary.SourceDataSources[0].ShareScope);
        Assert.Equal(srcA.OwnerUserId, summary.SourceDataSources[0].OwnerUserId);

        Assert.Equal(srcB.Id, summary.SourceDataSources[1].Id);
        Assert.Equal("B_Source_MySql", summary.SourceDataSources[1].Name);
        Assert.Equal(DbEngine.MySql, summary.SourceDataSources[1].Engine);
        Assert.Equal(DataSourceShareScope.SharedReadOnly, summary.SourceDataSources[1].ShareScope);

        JobDataSourceRefResponse targetRef = Assert.Single(summary.TargetDataSources);
        Assert.Equal(dstDoris.Id, targetRef.Id);
        Assert.Equal("Z_Target_Doris", targetRef.Name);
        Assert.Equal(DbEngine.Doris, targetRef.Engine);
        Assert.Equal(DataSourceShareScope.SharedReadWrite, targetRef.ShareScope);
        Assert.Equal(dstDoris.OwnerUserId, targetRef.OwnerUserId);
    }

    private static void AssertNoSensitiveFields(JsonElement refsArray)
    {
        string[] forbiddenProps = ["host", "port", "username", "password", "encryptedPassword", "maskedPassword", "options"];
        foreach (JsonElement item in refsArray.EnumerateArray())
        {
            foreach (string forbidden in forbiddenProps)
            {
                Assert.False(item.TryGetProperty(forbidden, out _), $"JobDataSourceRefResponse must not expose '{forbidden}'.");
            }
        }
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string password)
    {
        HttpClient client = factory.CreateClient();
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = username,
            Password = password
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AuthLoginResponse login = (await resp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return client;
    }

    private static async Task<AuthUserResponse> CreateUserAsync(
        HttpClient adminClient,
        string username,
        string displayName,
        string password,
        UserRole role)
    {
        HttpResponseMessage resp = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = username,
            DisplayName = displayName,
            Password = password,
            Role = role
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions))!;
    }

    private static async Task<DataSourceResponse> CreateDataSourceAsync(
        HttpClient client,
        string name,
        DbEngine engine,
        int port,
        DataSourceShareScope shareScope)
    {
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = name,
            Engine = engine,
            Host = "10.0.0.10",
            Port = port,
            DatabaseName = "testdb",
            Username = "secret_user",
            Password = "SuperSecretDbPassword!",
            ShareScope = shareScope
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<DataSourceResponse>(JsonOptions))!;
    }

    private sealed class IsolatedUpgradeWebApplicationFactory : WebApplicationFactory<Program>
    {
        public const string AdminUsername = "upgrade_admin";
        public const string AdminPassword = "UpgradeAdminPass!2026";

        private readonly string _tempDir = Path.Combine(
            Path.GetTempPath(),
            "etlkit-sync-tests",
            $"ux-upgrade-{Guid.NewGuid():N}");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_tempDir);
            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={Path.Combine(_tempDir, "upgrade.db")}");
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", Path.Combine(_tempDir, "dp-keys"));
            builder.UseSetting("Auth:SeedAdminUsername", AdminUsername);
            builder.UseSetting("Auth:SeedAdminPassword", AdminPassword);
            builder.UseSetting("Auth:SeedAdminDisplayName", "升级测试管理员");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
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
                // 忽略临时目录清理时的短暂句柄占用
            }
        }
    }
}
