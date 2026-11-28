using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 身份认证、PBKDF2 密码哈希、会话吊销、防爆破锁定、三角色 RBAC 授权矩阵与旧版 SQLite 无缝升级全量测试套件。
/// </summary>
public sealed class AuthenticationAndAuthorizationTests
{
    /// <summary>
    /// 验证 PBKDF2-SHA256 哈希格式（<c>v1$100000$&lt;saltB64&gt;$&lt;hashB64&gt;</c>）、随机盐唯一性、恒定时间校验以及降级弱迭代拒绝。
    /// </summary>
    [Fact]
    public void Pbkdf2PasswordHasher_ShouldFormatVerifyAndRejectWeakOrTamperedHashes()
    {
        var hasher = new Pbkdf2PasswordHasher();

        string hash1 = hasher.HashPassword("StrongPass!123");
        string hash2 = hasher.HashPassword("StrongPass!123");

        Assert.NotEqual(hash1, hash2);
        string[] parts = hash1.Split('$');
        Assert.Equal(4, parts.Length);
        Assert.Equal("v1", parts[0]);
        Assert.Equal("100000", parts[1]);
        Assert.Equal(16, Convert.FromBase64String(parts[2]).Length);
        Assert.Equal(32, Convert.FromBase64String(parts[3]).Length);

        Assert.True(hasher.VerifyPassword("StrongPass!123", hash1));
        Assert.True(hasher.VerifyPassword("StrongPass!123", hash2));
        Assert.False(hasher.VerifyPassword("WrongPass!123", hash1));
        Assert.False(hasher.VerifyPassword("StrongPass!123", "v1$1000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="));
        Assert.False(hasher.VerifyPassword("StrongPass!123", "invalid-format"));
    }

    /// <summary>
    /// 验证默认拒绝（Default-Deny）策略：未登录访问全部核心业务与认证保护接口均返回 401 RFC 9457 ProblemDetails，
    /// 同时仅允许公开端点（/health、/api/auth/bootstrap-status、/openapi/v1.json、/scalar/v1、/、/swagger）匿名访问。
    /// </summary>
    [Fact]
    public async Task UnauthenticatedAccess_ShouldReturn401ProblemDetailsForAllProtectedEndpoints_AndAllowPublicEndpoints()
    {
        using var factory = new IsolatedAuthWebApplicationFactory(seedAdmin: true);
        using HttpClient anon = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // 1. 公开白名单端点允许匿名访问
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/api/auth/bootstrap-status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/openapi/v1.json")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/scalar/v1")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync("/swagger")).StatusCode);

        // 2. 受保护端点未带令牌必须统一返回 401 application/problem+json（绝不 302、绝不空体）
        Guid dummyId = Guid.NewGuid();
        (HttpMethod Method, string Url, object? Body)[] protectedEndpoints =
        [
            (HttpMethod.Get, "/api/auth/me", null),
            (HttpMethod.Post, "/api/auth/logout", null),
            (HttpMethod.Post, "/api/auth/change-password", new ChangePasswordRequest { CurrentPassword = "a", NewPassword = "b" }),
            (HttpMethod.Get, "/api/environments", null),
            (HttpMethod.Get, "/api/environments/Dev", null),
            (HttpMethod.Post, "/api/environments", new UpsertEnvironmentRequest { Key = "X", Name = "X" }),
            (HttpMethod.Get, "/api/datasources", null),
            (HttpMethod.Get, $"/api/datasources/{dummyId}", null),
            (HttpMethod.Post, "/api/datasources", new UpsertDataSourceRequest { Name = "X", Engine = DbEngine.Postgres, Host = "localhost", DatabaseName = "db", Username = "u" }),
            (HttpMethod.Post, "/api/datasources/test", new TestAdHocDataSourceRequest { Engine = DbEngine.Postgres, Host = "localhost", DatabaseName = "db", Username = "u" }),
            (HttpMethod.Post, "/api/datasources/databases", new DiscoverDatabasesRequest { Engine = DbEngine.Postgres, Host = "localhost", Username = "u" }),
            (HttpMethod.Post, "/api/schema/plan", new SchemaPlanRequest { SourceDataSourceId = dummyId, SourceTable = "t", TargetDataSourceId = dummyId, TargetTable = "t" }),
            (HttpMethod.Post, "/api/schema/apply", new SchemaApplyRequest { SourceDataSourceId = dummyId, SourceTable = "t", TargetDataSourceId = dummyId, TargetTable = "t" }),
            (HttpMethod.Get, "/api/jobs", null),
            (HttpMethod.Post, "/api/jobs", new UpsertSyncJobRequest { Name = "J", EnvironmentKey = "Dev" }),
            (HttpMethod.Get, "/api/runs", null),
            (HttpMethod.Post, $"/api/runs/{dummyId}/cancel", null),
            (HttpMethod.Get, "/api/users", null),
            (HttpMethod.Post, "/api/users", new CreateUserRequest { Username = "u01", Password = "Password123!", Role = UserRole.Viewer })
        ];

        foreach (var (method, url, body) in protectedEndpoints)
        {
            using var req = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                req.Content = JsonContent.Create(body);
            }

            HttpResponseMessage resp = await anon.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            await AssertProblemDetailsAsync(resp, 401);
        }

        // 3. 畸形或伪造的 Authorization 请求头同样返回 401 ProblemDetails
        using var badSchemeReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        badSchemeReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", "dXNlcjpwYXNz");
        HttpResponseMessage badSchemeResp = await anon.SendAsync(badSchemeReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badSchemeResp.StatusCode);
        await AssertProblemDetailsAsync(badSchemeResp, 401);

        using var fakeBearerReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        fakeBearerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not_a_valid_token_value");
        HttpResponseMessage fakeBearerResp = await anon.SendAsync(fakeBearerReq);
        Assert.Equal(HttpStatusCode.Unauthorized, fakeBearerResp.StatusCode);
        await AssertProblemDetailsAsync(fakeBearerResp, 401);
    }

    /// <summary>
    /// 验证首次引导初始化（POST /api/auth/setup）、二次初始化返回 409、数据库中无明文密码与无明文 Token 落盘。
    /// </summary>
    [Fact]
    public async Task BootstrapSetup_ShouldInitializeFirstAdmin_BlockSecondSetupWith409_AndNeverStorePlaintextSecrets()
    {
        using var factory = new IsolatedAuthWebApplicationFactory(seedAdmin: false, sessionHours: 24);
        using HttpClient client = factory.CreateClient();

        // 1. 未配置种子管理员时系统处于未初始化状态，严禁存在默认弱密码账号
        AuthBootstrapStatusResponse? beforeStatus = await client.GetFromJsonAsync<AuthBootstrapStatusResponse>("/api/auth/bootstrap-status");
        Assert.NotNull(beforeStatus);
        Assert.False(beforeStatus.IsInitialized);
        Assert.Equal(24, beforeStatus.SessionTimeoutHours);

        // 2. 非法用户名与过短密码返回 400 ProblemDetails
        HttpResponseMessage badUserResp = await client.PostAsJsonAsync("/api/auth/setup", new SetupAdminRequest
        {
            Username = "a!",
            Password = "ValidPassword!123"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badUserResp.StatusCode);
        await AssertProblemDetailsAsync(badUserResp, 400);

        HttpResponseMessage shortPwdResp = await client.PostAsJsonAsync("/api/auth/setup", new SetupAdminRequest
        {
            Username = "admin",
            Password = "short"
        });
        Assert.Equal(HttpStatusCode.BadRequest, shortPwdResp.StatusCode);
        await AssertProblemDetailsAsync(shortPwdResp, 400);

        // 3. 合法首次初始化返回 201 Created + AuthLoginResponse
        const string adminPassword = "InitialAdmin!2026";
        HttpResponseMessage setupResp = await client.PostAsJsonAsync("/api/auth/setup", new SetupAdminRequest
        {
            Username = "AdminRoot",
            DisplayName = "首席管理员",
            Password = adminPassword
        });
        Assert.Equal(HttpStatusCode.Created, setupResp.StatusCode);

        string rawSetupJson = await setupResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(adminPassword, rawSetupJson);
        Assert.DoesNotContain("passwordHash", rawSetupJson, StringComparison.OrdinalIgnoreCase);

        AuthLoginResponse? login = JsonSerializer.Deserialize<AuthLoginResponse>(rawSetupJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
        Assert.NotNull(login);
        Assert.Equal("Bearer", login.TokenType);
        Assert.False(string.IsNullOrWhiteSpace(login.AccessToken));
        Assert.Equal("AdminRoot", login.User.Username);
        Assert.Equal("首席管理员", login.User.DisplayName);
        Assert.Equal(UserRole.Admin, login.User.Role);
        Assert.True(login.User.IsEnabled);
        Assert.False(login.User.MustChangePassword);

        // 4. 引导状态变为 true，且二次 setup 必须返回 409 Conflict
        AuthBootstrapStatusResponse? afterStatus = await client.GetFromJsonAsync<AuthBootstrapStatusResponse>("/api/auth/bootstrap-status");
        Assert.NotNull(afterStatus);
        Assert.True(afterStatus.IsInitialized);

        HttpResponseMessage secondSetupResp = await client.PostAsJsonAsync("/api/auth/setup", new SetupAdminRequest
        {
            Username = "attacker",
            Password = "AttackerPass!2026"
        });
        Assert.Equal(HttpStatusCode.Conflict, secondSetupResp.StatusCode);
        await AssertProblemDetailsAsync(secondSetupResp, 409);

        // 5. 核查 SQLite 落盘数据：绝不存明文密码、绝不存明文 Token，仅存 PBKDF2 哈希与 SHA-256 TokenHash
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            UserAccount storedUser = await db.UserAccounts.AsNoTracking().SingleAsync();
            Assert.Equal("adminroot", storedUser.NormalizedUsername);
            Assert.StartsWith("v1$100000$", storedUser.PasswordHash);
            Assert.DoesNotContain(adminPassword, storedUser.PasswordHash);

            AuthSession storedSession = await db.AuthSessions.AsNoTracking().SingleAsync();
            Assert.NotEqual(login.AccessToken, storedSession.TokenHash);
            Assert.Equal(OpaqueBearerTokenHelper.ComputeTokenHash(login.AccessToken), storedSession.TokenHash);
        }

        // 6. 签发令牌可直接调用 /api/auth/me
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        HttpResponseMessage meResp = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        string meRaw = await meResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", meRaw, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 验证连续 5 次密码错误触发 15 分钟锁定（429 Too Many Requests）、锁定期即便输入正确密码仍拒绝、
    /// 解锁后登录清零失败计数并自动清理过期会话、登出即时吊销令牌。
    /// </summary>
    [Fact]
    public async Task LoginLockout_LogoutRevocation_AndExpiredSessionCleanup_ShouldWorkEndToEnd()
    {
        using var factory = new IsolatedAuthWebApplicationFactory(seedAdmin: true);
        using HttpClient client = factory.CreateClient();

        // 1. 前 4 次错误密码返回 401
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            HttpResponseMessage failResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
            {
                Username = IsolatedAuthWebApplicationFactory.DefaultAdminUsername,
                Password = "WrongPassword!999"
            });
            Assert.Equal(HttpStatusCode.Unauthorized, failResp.StatusCode);
            await AssertProblemDetailsAsync(failResp, 401);
        }

        // 2. 第 5 次错误密码触发账号锁定返回 429 Too Many Requests
        HttpResponseMessage fifthFailResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = IsolatedAuthWebApplicationFactory.DefaultAdminUsername,
            Password = "WrongPassword!999"
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, fifthFailResp.StatusCode);
        await AssertProblemDetailsAsync(fifthFailResp, 429);

        // 3. 锁定期内即使输入正确密码仍必须返回 429
        HttpResponseMessage lockedCorrectResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = IsolatedAuthWebApplicationFactory.DefaultAdminUsername,
            Password = IsolatedAuthWebApplicationFactory.DefaultAdminPassword
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, lockedCorrectResp.StatusCode);
        await AssertProblemDetailsAsync(lockedCorrectResp, 429);

        // 4. 模拟锁定到期并注入一条过期历史会话，验证登录成功后清零计数且自动清理过期会话
        string expiredRawToken = OpaqueBearerTokenHelper.GenerateRawToken();
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            UserAccount admin = await db.UserAccounts.SingleAsync();
            Assert.Equal(5, admin.FailedLoginAttempts);
            Assert.NotNull(admin.LockoutEndUtc);
            admin.LockoutEndUtc = DateTime.UtcNow.AddMinutes(-1);

            db.AuthSessions.Add(new AuthSession
            {
                Id = Guid.NewGuid(),
                UserId = admin.Id,
                TokenHash = OpaqueBearerTokenHelper.ComputeTokenHash(expiredRawToken),
                CreatedAtUtc = DateTime.UtcNow.AddHours(-20),
                ExpiresAtUtc = DateTime.UtcNow.AddHours(-1)
            });
            await db.SaveChangesAsync();
        }

        // 过期令牌直接访问必须返回 401
        using (var expiredReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            expiredReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", expiredRawToken);
            HttpResponseMessage expiredResp = await client.SendAsync(expiredReq);
            Assert.Equal(HttpStatusCode.Unauthorized, expiredResp.StatusCode);
            await AssertProblemDetailsAsync(expiredResp, 401);
        }

        // 大小写不敏感用户名正常登录
        AuthLoginResponse login = await LoginAsync(
            client,
            IsolatedAuthWebApplicationFactory.DefaultAdminUsername.ToUpperInvariant(),
            IsolatedAuthWebApplicationFactory.DefaultAdminPassword);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            UserAccount admin = await db.UserAccounts.AsNoTracking().SingleAsync();
            Assert.Equal(0, admin.FailedLoginAttempts);
            Assert.Null(admin.LockoutEndUtc);
            Assert.NotNull(admin.LastLoginAtUtc);

            // 过期会话已被清理，仅剩当前活跃会话
            List<AuthSession> sessions = await db.AuthSessions.AsNoTracking().ToListAsync();
            Assert.Single(sessions);
            Assert.Equal(OpaqueBearerTokenHelper.ComputeTokenHash(login.AccessToken), sessions[0].TokenHash);
        }

        // 5. 登出后当前 Token 立即失效
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);

        HttpResponseMessage logoutResp = await client.PostAsync("/api/auth/logout", content: null);
        Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);

        HttpResponseMessage afterLogoutResp = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogoutResp.StatusCode);
        await AssertProblemDetailsAsync(afterLogoutResp, 401);
    }

    /// <summary>
    /// 验证自助改密（POST /api/auth/change-password）校验旧密码、吊销该用户全部旧会话、签发新令牌并清除 mustChangePassword 标记。
    /// </summary>
    [Fact]
    public async Task ChangePassword_ShouldRevokeAllPreviousSessions_IssueNewToken_AndClearMustChangePassword()
    {
        using var factory = new IsolatedAuthWebApplicationFactory(seedAdmin: true);
        using HttpClient clientA = factory.CreateClient();
        using HttpClient clientB = factory.CreateClient();

        // 登录两个并发会话
        AuthLoginResponse sessionA = await LoginAsync(clientA, IsolatedAuthWebApplicationFactory.DefaultAdminUsername, IsolatedAuthWebApplicationFactory.DefaultAdminPassword);
        AuthLoginResponse sessionB = await LoginAsync(clientB, IsolatedAuthWebApplicationFactory.DefaultAdminUsername, IsolatedAuthWebApplicationFactory.DefaultAdminPassword);

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionA.AccessToken);
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionB.AccessToken);

        // 将管理员标记为 mustChangePassword = true 以验证改密清零
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
            UserAccount admin = await db.UserAccounts.SingleAsync();
            admin.MustChangePassword = true;
            await db.SaveChangesAsync();
        }

        // 旧密码错误返回 400
        HttpResponseMessage badOldResp = await clientA.PostAsJsonAsync("/api/auth/change-password", new ChangePasswordRequest
        {
            CurrentPassword = "NotTheCurrentPassword!",
            NewPassword = "BrandNewPass!2026"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badOldResp.StatusCode);

        // 正确修改密码
        const string newPassword = "BrandNewPass!2026";
        HttpResponseMessage changeResp = await clientA.PostAsJsonAsync("/api/auth/change-password", new ChangePasswordRequest
        {
            CurrentPassword = IsolatedAuthWebApplicationFactory.DefaultAdminPassword,
            NewPassword = newPassword
        });
        Assert.Equal(HttpStatusCode.OK, changeResp.StatusCode);

        AuthLoginResponse? rotated = await changeResp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions);
        Assert.NotNull(rotated);
        Assert.NotEqual(sessionA.AccessToken, rotated.AccessToken);
        Assert.False(rotated.User.MustChangePassword);

        // 旧会话 A 与旧会话 B 均已立即失效
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientA.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientB.GetAsync("/api/auth/me")).StatusCode);

        // 新令牌立即可用
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rotated.AccessToken);
        HttpResponseMessage meResp = await clientA.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        AuthUserResponse? me = await meResp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions);
        Assert.NotNull(me);
        Assert.False(me.MustChangePassword);

        // 旧密码无法登录，新密码可正常登录
        HttpResponseMessage oldLoginResp = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = IsolatedAuthWebApplicationFactory.DefaultAdminUsername,
            Password = IsolatedAuthWebApplicationFactory.DefaultAdminPassword
        });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLoginResp.StatusCode);

        AuthLoginResponse newLogin = await LoginAsync(factory.CreateClient(), IsolatedAuthWebApplicationFactory.DefaultAdminUsername, newPassword);
        Assert.False(string.IsNullOrWhiteSpace(newLogin.AccessToken));
    }

    /// <summary>
    /// 验证 Viewer / Operator / Admin 三角色 RBAC 完整放行与 403 ProblemDetails 越权拦截矩阵，
    /// 以及用户生命周期管理（禁用/重置密码即时吊销会话、禁止自删与末管理员保护 409）。
    /// </summary>
    [Fact]
    public async Task RbacMatrix_AndUserManagementLifecycle_ShouldEnforceAllRoleBoundariesAndLastAdminGuards()
    {
        using var factory = new IsolatedAuthWebApplicationFactory(seedAdmin: true);
        using HttpClient adminClient = factory.CreateClient();
        AuthLoginResponse adminLogin = await LoginAsync(
            adminClient,
            IsolatedAuthWebApplicationFactory.DefaultAdminUsername,
            IsolatedAuthWebApplicationFactory.DefaultAdminPassword);
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminLogin.AccessToken);

        // 1. Admin 创建 Operator 与 Viewer（并验证大小写重复用户名返回 409）
        AuthUserResponse operatorUser = await CreateUserAsync(adminClient, "ops_user", "运维操作员", "OperatorPass!1", UserRole.Operator);
        AuthUserResponse viewerUser = await CreateUserAsync(adminClient, "audit_viewer", "只读审计员", "ViewerPass!1", UserRole.Viewer);

        HttpResponseMessage dupUserResp = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = "OPS_USER",
            Password = "AnotherPass!1",
            Role = UserRole.Viewer
        });
        Assert.Equal(HttpStatusCode.Conflict, dupUserResp.StatusCode);
        await AssertProblemDetailsAsync(dupUserResp, 409);

        // 列表接口绝不泄露 passwordHash
        HttpResponseMessage listUsersResp = await adminClient.GetAsync("/api/users");
        Assert.Equal(HttpStatusCode.OK, listUsersResp.StatusCode);
        string usersRaw = await listUsersResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", usersRaw, StringComparison.OrdinalIgnoreCase);

        // 2. 登录 Operator 与 Viewer
        using HttpClient operatorClient = factory.CreateClient();
        AuthLoginResponse operatorLogin = await LoginAsync(operatorClient, "ops_user", "OperatorPass!1");
        operatorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", operatorLogin.AccessToken);

        using HttpClient viewerClient = factory.CreateClient();
        AuthLoginResponse viewerLogin = await LoginAsync(viewerClient, "audit_viewer", "ViewerPass!1");
        viewerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerLogin.AccessToken);

        // 3. Operator 具备环境只读与自有数据源/作业读写权限，但禁止写环境与访问 /api/users*（返回 403 ProblemDetails）
        HttpResponseMessage opCreateEnvResp = await operatorClient.PostAsJsonAsync("/api/environments", new UpsertEnvironmentRequest
        {
            Key = "Stage",
            Name = "预发布环境"
        });
        Assert.Equal(HttpStatusCode.Forbidden, opCreateEnvResp.StatusCode);
        await AssertProblemDetailsAsync(opCreateEnvResp, 403);

        // 由 Admin 创建测试环境，验证 Operator 可读但不可改/删
        HttpResponseMessage adminCreateEnvResp = await adminClient.PostAsJsonAsync("/api/environments", new UpsertEnvironmentRequest
        {
            Key = "Stage",
            Name = "预发布环境"
        });
        Assert.Equal(HttpStatusCode.Created, adminCreateEnvResp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/environments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/environments/Stage")).StatusCode);

        HttpResponseMessage opCreateDsResp = await operatorClient.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = "OpManagedPg",
            Engine = DbEngine.Postgres,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "pg",
            Password = "pg_password"
        });
        Assert.Equal(HttpStatusCode.Created, opCreateDsResp.StatusCode);
        DataSourceResponse? createdDs = await opCreateDsResp.Content.ReadFromJsonAsync<DataSourceResponse>(JsonOptions);
        Assert.NotNull(createdDs);

        HttpResponseMessage opCreateJobResp = await operatorClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "OpManagedJob",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = createdDs.Id,
                    SourceTable = "src_tbl",
                    TargetDataSourceId = createdDs.Id,
                    TargetTable = "dst_tbl",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        });
        Assert.Equal(HttpStatusCode.Created, opCreateJobResp.StatusCode);
        SyncJobDetailResponse? createdJob = await opCreateJobResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>(JsonOptions);
        Assert.NotNull(createdJob);

        // Operator 访问用户管理端点一律 403
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.GetAsync("/api/users")).StatusCode);
        HttpResponseMessage opCreateUserResp = await operatorClient.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = "illegal_new",
            Password = "Password!123",
            Role = UserRole.Viewer
        });
        Assert.Equal(HttpStatusCode.Forbidden, opCreateUserResp.StatusCode);
        await AssertProblemDetailsAsync(opCreateUserResp, 403);

        // 4. Viewer 纯净定向授权：完全不可见环境、数据源、表结构接口（一律 403）；未获授权前作业与运行列表默认为空且按 ID 返 404
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/environments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/environments/Stage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/datasources")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync($"/api/datasources/{createdDs.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync($"/api/datasources/{createdDs.Id}/tables")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/auth/shareable-users")).StatusCode);

        HttpResponseMessage viewerJobsResp = await viewerClient.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.OK, viewerJobsResp.StatusCode);
        List<SyncJobSummaryResponse>? viewerJobs = await viewerJobsResp.Content.ReadFromJsonAsync<List<SyncJobSummaryResponse>>(JsonOptions);
        Assert.NotNull(viewerJobs);
        Assert.Empty(viewerJobs);

        Assert.Equal(HttpStatusCode.NotFound, (await viewerClient.GetAsync($"/api/jobs/{createdJob.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync("/api/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync("/api/runs/active-count")).StatusCode);

        // Viewer 调用 POST /api/schema/plan 与 /apply 均被 403 拒绝
        HttpResponseMessage viewerPlanResp = await viewerClient.PostAsJsonAsync("/api/schema/plan", new SchemaPlanRequest
        {
            SourceDataSourceId = Guid.NewGuid(),
            SourceTable = "src",
            TargetDataSourceId = Guid.NewGuid(),
            TargetTable = "dst"
        });
        Assert.Equal(HttpStatusCode.Forbidden, viewerPlanResp.StatusCode);
        await AssertProblemDetailsAsync(viewerPlanResp, 403);

        (string Url, object? Body)[] viewerForbiddenPosts =
        [
            ("/api/environments", new UpsertEnvironmentRequest { Key = "ViewerBlocked", Name = "X" }),
            ("/api/environments/Stage/update", new UpsertEnvironmentRequest { Key = "Stage", Name = "X" }),
            ("/api/environments/Stage/delete", null),
            ("/api/datasources", new UpsertDataSourceRequest { Name = "VDs", Engine = DbEngine.Postgres, Host = "127.0.0.1", DatabaseName = "db", Username = "u" }),
            ($"/api/datasources/{createdDs.Id}/update", new UpsertDataSourceRequest { Name = "VDs", Engine = DbEngine.Postgres, Host = "127.0.0.1", DatabaseName = "db", Username = "u" }),
            ($"/api/datasources/{createdDs.Id}/delete", null),
            ("/api/datasources/test", new TestAdHocDataSourceRequest { Engine = DbEngine.Postgres, Host = "127.0.0.1", DatabaseName = "db", Username = "u" }),
            ("/api/datasources/databases", new DiscoverDatabasesRequest { Engine = DbEngine.Postgres, Host = "127.0.0.1", Username = "u" }),
            ($"/api/datasources/{createdDs.Id}/test", null),
            ("/api/schema/apply", new SchemaApplyRequest { SourceDataSourceId = createdDs.Id, SourceTable = "a", TargetDataSourceId = createdDs.Id, TargetTable = "b" }),
            ("/api/jobs", new UpsertSyncJobRequest { Name = "VJob", EnvironmentKey = "Dev" }),
            ($"/api/jobs/{createdJob.Id}/update", new UpsertSyncJobRequest { Name = "VJob", EnvironmentKey = "Dev" }),
            ($"/api/jobs/{createdJob.Id}/enabled", new SetJobEnabledRequest { IsEnabled = false }),
            ($"/api/jobs/{createdJob.Id}/delete", null),
            ($"/api/jobs/{createdJob.Id}/trigger", null),
            ($"/api/runs/{Guid.NewGuid()}/cancel", null),
            ("/api/users", new CreateUserRequest { Username = "vnew", Password = "Password!123", Role = UserRole.Viewer }),
            ($"/api/users/{viewerUser.Id}/update", new UpdateUserRequest { DisplayName = "X", Role = UserRole.Admin, IsEnabled = true }),
            ($"/api/users/{viewerUser.Id}/reset-password", new ResetUserPasswordRequest { NewPassword = "Password!456" }),
            ($"/api/users/{viewerUser.Id}/delete", null)
        ];

        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/users")).StatusCode);
        foreach (var (url, body) in viewerForbiddenPosts)
        {
            HttpResponseMessage resp = body is null
                ? await viewerClient.PostAsync(url, content: null)
                : await viewerClient.PostAsJsonAsync(url, body);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            await AssertProblemDetailsAsync(resp, 403);
        }

        // 5. 保护自删与最后一个启用管理员（均返回 409 Conflict）
        HttpResponseMessage selfDeleteResp = await adminClient.PostAsync($"/api/users/{adminLogin.User.Id}/delete", content: null);
        Assert.Equal(HttpStatusCode.Conflict, selfDeleteResp.StatusCode);
        await AssertProblemDetailsAsync(selfDeleteResp, 409);

        HttpResponseMessage disableLastAdminResp = await adminClient.PostAsJsonAsync($"/api/users/{adminLogin.User.Id}/update", new UpdateUserRequest
        {
            DisplayName = adminLogin.User.DisplayName,
            Role = UserRole.Admin,
            IsEnabled = false
        });
        Assert.Equal(HttpStatusCode.Conflict, disableLastAdminResp.StatusCode);
        await AssertProblemDetailsAsync(disableLastAdminResp, 409);

        HttpResponseMessage demoteLastAdminResp = await adminClient.PostAsJsonAsync($"/api/users/{adminLogin.User.Id}/update", new UpdateUserRequest
        {
            DisplayName = adminLogin.User.DisplayName,
            Role = UserRole.Operator,
            IsEnabled = true
        });
        Assert.Equal(HttpStatusCode.Conflict, demoteLastAdminResp.StatusCode);
        await AssertProblemDetailsAsync(demoteLastAdminResp, 409);

        // 6. 禁用 Operator 立即吊销其现有会话且拒绝重新登录
        HttpResponseMessage disableOpResp = await adminClient.PostAsJsonAsync($"/api/users/{operatorUser.Id}/update", new UpdateUserRequest
        {
            DisplayName = "运维操作员（已禁用）",
            Role = UserRole.Operator,
            IsEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, disableOpResp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await operatorClient.GetAsync("/api/auth/me")).StatusCode);

        HttpResponseMessage disabledLoginResp = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "ops_user",
            Password = "OperatorPass!1"
        });
        Assert.Equal(HttpStatusCode.Forbidden, disabledLoginResp.StatusCode);
        await AssertProblemDetailsAsync(disabledLoginResp, 403);

        // 7. 重置 Viewer 密码默认置 mustChangePassword = true 并立即吊销其旧令牌
        HttpResponseMessage resetResp = await adminClient.PostAsJsonAsync($"/api/users/{viewerUser.Id}/reset-password", new ResetUserPasswordRequest
        {
            NewPassword = "ResetViewer!2026"
        });
        Assert.Equal(HttpStatusCode.NoContent, resetResp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewerClient.GetAsync("/api/auth/me")).StatusCode);

        AuthLoginResponse viewerRelogin = await LoginAsync(factory.CreateClient(), "audit_viewer", "ResetViewer!2026");
        Assert.True(viewerRelogin.User.MustChangePassword);

        // 8. 创建第二管理员后允许删除该第二管理员，而删除最后一名管理员仍被阻断
        AuthUserResponse secondAdmin = await CreateUserAsync(adminClient, "admin_backup", "备用管理员", "BackupAdmin!2026", UserRole.Admin);
        HttpResponseMessage deleteSecondAdminResp = await adminClient.PostAsync($"/api/users/{secondAdmin.Id}/delete", content: null);
        Assert.Equal(HttpStatusCode.NoContent, deleteSecondAdminResp.StatusCode);

        // 9. 删除普通用户成功
        HttpResponseMessage deleteViewerResp = await adminClient.PostAsync($"/api/users/{viewerUser.Id}/delete", content: null);
        Assert.Equal(HttpStatusCode.NoContent, deleteViewerResp.StatusCode);
    }

    /// <summary>
    /// 验证既有 6 表 SQLite 数据库在无需删库的前提下，经 <see cref="SynchronizerDatabaseInitializer"/> 启动升级后
    /// 自动幂等补齐 <c>UserAccounts</c> 与 <c>AuthSessions</c> 表及唯一索引，同时完整保留原有业务数据。
    /// </summary>
    [Fact]
    public async Task LegacySixTableSqliteDatabase_ShouldUpgradeSeamlesslyWithoutDataLoss()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "etlkit-sync-tests", $"legacy-upgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "legacy_synchronizer.db");
        string connStr = $"Data Source={dbPath}";

        try
        {
            // 1. 构造模拟的旧版 6 表 SQLite 库（不含 UserAccounts 与 AuthSessions），并写入历史环境记录
            await using (var conn = new SqliteConnection(connStr))
            {
                await conn.OpenAsync();
                await using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "EnvironmentProfiles" (
                        "Id" TEXT NOT NULL PRIMARY KEY,
                        "Key" TEXT NOT NULL,
                        "Name" TEXT NOT NULL,
                        "Description" TEXT NULL,
                        "VariablesJson" TEXT NOT NULL,
                        "DefaultBatchSize" INTEGER NOT NULL,
                        "MaxParallelTables" INTEGER NOT NULL,
                        "DefaultCommandTimeoutSeconds" INTEGER NOT NULL,
                        "CreatedAtUtc" TEXT NOT NULL,
                        "UpdatedAtUtc" TEXT NOT NULL
                    );
                    CREATE TABLE "DataSourceProfiles" ("Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT NOT NULL, "Engine" TEXT NOT NULL, "Host" TEXT NOT NULL, "Port" INTEGER NOT NULL, "DatabaseName" TEXT NOT NULL, "DefaultSchema" TEXT NULL, "Username" TEXT NOT NULL, "EncryptedPassword" TEXT NOT NULL, "EnvironmentKey" TEXT NULL, "OptionsJson" TEXT NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "UpdatedAtUtc" TEXT NOT NULL);
                    CREATE TABLE "SyncJobs" ("Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT NOT NULL, "Description" TEXT NULL, "EnvironmentKey" TEXT NOT NULL, "CronExpression" TEXT NULL, "TimeZoneId" TEXT NOT NULL, "IsEnabled" INTEGER NOT NULL, "MaxParallelTables" INTEGER NOT NULL, "MaxRetryAttempts" INTEGER NOT NULL, "ContinueOnStageFailure" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "UpdatedAtUtc" TEXT NOT NULL);
                    CREATE TABLE "SyncTableTasks" ("Id" TEXT NOT NULL PRIMARY KEY, "SyncJobId" TEXT NOT NULL, "ExecutionStage" INTEGER NOT NULL, "IsEnabled" INTEGER NOT NULL, "SourceDataSourceId" TEXT NOT NULL, "SourceSchema" TEXT NULL, "SourceTable" TEXT NOT NULL, "ParameterizedFilterSql" TEXT NULL, "TargetDataSourceId" TEXT NOT NULL, "TargetSchema" TEXT NULL, "TargetTable" TEXT NOT NULL, "SyncMode" TEXT NOT NULL, "SchemaSyncPolicy" TEXT NOT NULL, "BatchSize" INTEGER NOT NULL, "MaxBatchBytes" INTEGER NOT NULL, "WatermarkColumn" TEXT NULL, "LastWatermarkValue" TEXT NULL, "LogicalKeyColumnsJson" TEXT NOT NULL, "ColumnMappingsJson" TEXT NOT NULL, "OracleEmptyStringPolicy" TEXT NOT NULL, "HighPrecisionNumericPolicy" TEXT NOT NULL);
                    CREATE TABLE "SyncRuns" ("Id" TEXT NOT NULL PRIMARY KEY, "SyncJobId" TEXT NOT NULL, "JobNameSnapshot" TEXT NOT NULL, "EnvironmentKey" TEXT NOT NULL, "TriggerSource" TEXT NOT NULL, "Status" TEXT NOT NULL, "TotalTables" INTEGER NOT NULL, "SucceededTables" INTEGER NOT NULL, "FailedTables" INTEGER NOT NULL, "RowsRead" INTEGER NOT NULL, "RowsWritten" INTEGER NOT NULL, "BatchesProcessed" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "StartedAtUtc" TEXT NULL, "FinishedAtUtc" TEXT NULL, "LastHeartbeatUtc" TEXT NULL, "ErrorSummary" TEXT NULL, "DiagnosticExcerpt" TEXT NULL);
                    CREATE TABLE "SyncTableRunLogs" ("Id" TEXT NOT NULL PRIMARY KEY, "SyncRunId" TEXT NOT NULL, "SyncJobId" TEXT NOT NULL, "SyncTableTaskId" TEXT NOT NULL, "EnvironmentKey" TEXT NOT NULL, "TriggerSource" TEXT NOT NULL, "ExecutionStage" INTEGER NOT NULL, "SourceTable" TEXT NOT NULL, "TargetTable" TEXT NOT NULL, "SyncMode" TEXT NOT NULL, "Status" TEXT NOT NULL, "AttemptCount" INTEGER NOT NULL, "RowsRead" INTEGER NOT NULL, "RowsWritten" INTEGER NOT NULL, "BatchesProcessed" INTEGER NOT NULL, "NewWatermarkValue" TEXT NULL, "AutoIncrementReseededTo" INTEGER NULL, "StartedAtUtc" TEXT NULL, "FinishedAtUtc" TEXT NULL, "LastHeartbeatUtc" TEXT NULL, "ErrorSummary" TEXT NULL, "DiagnosticExcerpt" TEXT NULL);
                    INSERT INTO "EnvironmentProfiles" ("Id","Key","Name","Description","VariablesJson","DefaultBatchSize","MaxParallelTables","DefaultCommandTimeoutSeconds","CreatedAtUtc","UpdatedAtUtc")
                    VALUES ('11111111-1111-1111-1111-111111111111','LegacyProd','既有生产环境','保留数据','{}',5000,4,180,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. 运行启动初始化器执行平滑升级（验证可重复幂等执行）
            var services = new ServiceCollection();
            services.AddDbContextFactory<SynchronizerDbContext>(opt => opt.UseSqlite(connStr));
            await using ServiceProvider sp = services.BuildServiceProvider();
            var dbFactory = sp.GetRequiredService<IDbContextFactory<SynchronizerDbContext>>();
            var initializer = new SynchronizerDatabaseInitializer(
                dbFactory,
                NullLogger<SynchronizerDatabaseInitializer>.Instance,
                new AuthOptions
                {
                    SeedAdminUsername = "migrated_admin",
                    SeedAdminPassword = "MigratedAdmin!2026"
                },
                new Pbkdf2PasswordHasher());

            await initializer.InitializeAsync();
            await initializer.InitializeAsync();

            // 3. 验证老数据完整保留且认证表、会话表与种子管理员均可正常读写
            await using SynchronizerDbContext db = await dbFactory.CreateDbContextAsync();
            EnvironmentProfile legacyEnv = await db.EnvironmentProfiles.AsNoTracking().SingleAsync();
            Assert.Equal("LegacyProd", legacyEnv.Key);

            UserAccount seededAdmin = await db.UserAccounts.AsNoTracking().SingleAsync();
            Assert.Equal("migrated_admin", seededAdmin.Username);
            Assert.Equal(UserRole.Admin, seededAdmin.Role);

            string rawToken = OpaqueBearerTokenHelper.GenerateRawToken();
            db.AuthSessions.Add(new AuthSession
            {
                Id = Guid.NewGuid(),
                UserId = seededAdmin.Id,
                TokenHash = OpaqueBearerTokenHelper.ComputeTokenHash(rawToken),
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(12)
            });
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.AuthSessions.CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // 忽略临时文件短暂占用
            }
        }
    }

    /// <summary>
    /// 验证 OpenAPI v1 文档正确声明 Bearer HTTP SecurityScheme、区分公开与受保护操作的安全需求，
    /// 并强制断言全站（含所有新增 /api/auth 与 /api/users 端点）仅包含 GET 与 POST 方法。
    /// </summary>
    [Fact]
    public async Task OpenApiDocument_ShouldDeclareBearerSecurityScheme_AndRestrictAllRoutesToGetOrPost()
    {
        using var factory = new IsolatedAuthWebApplicationFactory(seedAdmin: true);
        using HttpClient client = factory.CreateClient();

        string json = await client.GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);

        JsonElement bearerScheme = doc.RootElement
            .GetProperty("components")
            .GetProperty("securitySchemes")
            .GetProperty("Bearer");
        Assert.Equal("http", bearerScheme.GetProperty("type").GetString());
        Assert.Equal("bearer", bearerScheme.GetProperty("scheme").GetString());

        JsonElement paths = doc.RootElement.GetProperty("paths");

        // 匿名端点不附带 Bearer security 要求
        Assert.False(paths.GetProperty("/health").GetProperty("get").TryGetProperty("security", out _));
        Assert.False(paths.GetProperty("/api/auth/bootstrap-status").GetProperty("get").TryGetProperty("security", out _));
        Assert.False(paths.GetProperty("/api/auth/setup").GetProperty("post").TryGetProperty("security", out _));
        Assert.False(paths.GetProperty("/api/auth/login").GetProperty("post").TryGetProperty("security", out _));

        // 受保护端点必须声明 Bearer security 要求
        Assert.True(paths.GetProperty("/api/auth/me").GetProperty("get").TryGetProperty("security", out _));
        Assert.True(paths.GetProperty("/api/users").GetProperty("get").TryGetProperty("security", out _));
        Assert.True(paths.GetProperty("/api/environments").GetProperty("get").TryGetProperty("security", out _));
        Assert.True(paths.GetProperty("/api/jobs").GetProperty("post").TryGetProperty("security", out _));

        // 防火墙合规硬性护栏：全站所有路径严格仅允许 GET 与 POST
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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static async Task<AuthLoginResponse> LoginAsync(HttpClient client, string username, string password)
    {
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = username,
            Password = password
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AuthLoginResponse? payload = await resp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions);
        Assert.NotNull(payload);
        Assert.Equal("Bearer", payload.TokenType);
        Assert.False(string.IsNullOrWhiteSpace(payload.AccessToken));
        return payload;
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
        AuthUserResponse? user = await resp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions);
        Assert.NotNull(user);
        return user;
    }

    private static async Task AssertProblemDetailsAsync(HttpResponseMessage response, int expectedStatus)
    {
        Assert.Contains(
            "problem+json",
            response.Content.Headers.ContentType?.MediaType ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

        string body = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(body));
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(expectedStatus, doc.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("detail").GetString()));
    }

    private sealed class IsolatedAuthWebApplicationFactory(bool seedAdmin, int sessionHours = 12) : WebApplicationFactory<Program>
    {
        public const string DefaultAdminUsername = "root_admin";
        public const string DefaultAdminPassword = "RootAdminPass!2026";

        private readonly string _tempDir = Path.Combine(
            Path.GetTempPath(),
            "etlkit-sync-tests",
            $"auth-test-{Guid.NewGuid():N}");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_tempDir);
            string dbPath = Path.Combine(_tempDir, "auth_synchronizer.db");
            string dpKeys = Path.Combine(_tempDir, "dp-keys");

            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={dbPath}");
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", dpKeys);
            builder.UseSetting("Auth:SessionHours", sessionHours.ToString());

            if (seedAdmin)
            {
                builder.UseSetting("Auth:SeedAdminUsername", DefaultAdminUsername);
                builder.UseSetting("Auth:SeedAdminPassword", DefaultAdminPassword);
                builder.UseSetting("Auth:SeedAdminDisplayName", "系统管理员");
            }
            else
            {
                builder.UseSetting("Auth:SeedAdminUsername", string.Empty);
                builder.UseSetting("Auth:SeedAdminPassword", string.Empty);
            }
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
