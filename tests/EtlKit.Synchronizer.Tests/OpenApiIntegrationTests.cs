using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 单元与端点契约测试套件：验证 OpenAPI 路由健康状态、规范 JSON 输出、环境与数据源 CRUD、密码掩码保护以及作业管理。
/// </summary>
public sealed class OpenApiIntegrationTests : IClassFixture<OpenApiIntegrationTests.CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    /// <summary>初始化集成测试客户端（通过真实登录接口获取管理员 Bearer 令牌）。</summary>
    public OpenApiIntegrationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthenticatedAdminClient();
    }

    /// <summary>
    /// 测试 /health 健康检查端点。
    /// </summary>
    [Fact]
    public async Task HealthEndpoint_ShouldReturnHealthy()
    {
        var response = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // 同时验证 SQLite 元数据库确实落盘在每轮独立的 .tmp\test-db-* 隔离目录中
        Assert.True(File.Exists(_factory.TempDatabasePath), $"Expected isolated SQLite DB at {_factory.TempDatabasePath}");

        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Healthy", body);
    }

    /// <summary>
    /// 测试 /openapi/v1.json 暴露合法的 OpenAPI 规范文档。
    /// </summary>
    [Fact]
    public async Task OpenApiEndpoint_ShouldReturnValidV1Document()
    {
        var response = await _client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("openapi", out var openapiProp));
        Assert.StartsWith("3.", openapiProp.GetString());

        // 验证端点标题优先展示接口路径，其次展示中文注释，并将完整中文说明写入 description
        var envGetOp = doc.RootElement
            .GetProperty("paths")
            .GetProperty("/api/environments")
            .GetProperty("get");
        string summary = envGetOp.GetProperty("summary").GetString() ?? string.Empty;
        string description = envGetOp.GetProperty("description").GetString() ?? string.Empty;
        Assert.StartsWith("/api/environments · ", summary);
        Assert.Contains("获取所有运行环境配置列表", summary);
        Assert.Contains("获取所有运行环境配置列表", description);

        // 防火墙合规硬性护栏：逐一扫描 OpenAPI 全部路径，强制确保仅允许 GET 与 POST，严禁出现 PUT/PATCH/DELETE 等方法。
        var forbiddenMethods = new List<string>();
        foreach (JsonProperty pathProp in doc.RootElement.GetProperty("paths").EnumerateObject())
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

    /// <summary>
    /// 测试默认根路径（/）、/swagger 与 /scalar/v1 均能直接打开 Scalar 交互式 API 预览前端。
    /// </summary>
    [Fact]
    public async Task ApiPreviewUi_RootAndSwaggerShouldRedirectToScalarV1()
    {
        using var noRedirectClient = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var rootResp = await noRedirectClient.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, rootResp.StatusCode);
        Assert.Equal("/scalar/v1", rootResp.Headers.Location?.OriginalString);

        var swaggerResp = await noRedirectClient.GetAsync("/swagger");
        Assert.Equal(HttpStatusCode.Redirect, swaggerResp.StatusCode);
        Assert.Equal("/scalar/v1", swaggerResp.Headers.Location?.OriginalString);

        // 跟随重定向访问 /scalar/v1，确认返回包含 Scalar 标题与 OpenAPI 路径的可视化 HTML 页面
        var scalarResp = await _client.GetAsync("/scalar/v1");
        Assert.Equal(HttpStatusCode.OK, scalarResp.StatusCode);
        Assert.Contains("text/html", scalarResp.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        string html = await scalarResp.Content.ReadAsStringAsync();
        Assert.Contains("EtlKit.Synchronizer OpenAPI v1", html);
        // Scalar.AspNetCore 2.x 在页面配置中会输出相对路径 "openapi/v1.json"（兼容反向代理前缀），并挂载本地内嵌脚本。
        Assert.Contains("openapi/v1.json", html);
        Assert.Contains("scalar", html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 测试 /api/environments 返回默认初始化的 Dev, Test, Prod 环境。
    /// </summary>
    [Fact]
    public async Task GetEnvironments_ShouldReturnDefaultSeedEnvironments()
    {
        var response = await _client.GetAsync("/api/environments");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var list = await response.Content.ReadFromJsonAsync<List<EnvironmentResponse>>();
        Assert.NotNull(list);
        Assert.Contains(list, e => e.Key == "Dev");
        Assert.Contains(list, e => e.Key == "Test");
        Assert.Contains(list, e => e.Key == "Prod");
    }

    /// <summary>
    /// 测试 /api/datasources CRUD：密码持久化加密、响应脱敏（hasPassword=true, maskedPassword="******"），明文绝不泄露。
    /// </summary>
    [Fact]
    public async Task DataSource_Crud_ShouldMaskPasswordAndPreserveOnNullUpdate()
    {
        // 1. 创建数据源
        var createReq = new UpsertDataSourceRequest
        {
            Name = "IntegrationTestPg",
            Engine = DbEngine.Postgres,
            Host = "localhost",
            Port = 5432,
            DatabaseName = "postgres",
            Username = "postgres",
            Password = "SuperSecretPassword123",
            Options = new DriverProfileOptionsDto()
        };

        var postResp = await _client.PostAsJsonAsync("/api/datasources", createReq);
        Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);

        var created = await postResp.Content.ReadFromJsonAsync<DataSourceResponse>();
        Assert.NotNull(created);
        Assert.Equal("IntegrationTestPg", created.Name);
        Assert.True(created.HasPassword);
        Assert.Equal("******", created.MaskedPassword);

        // 验证返回的原始 JSON 中不存在明文密码
        string rawCreateJson = await postResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SuperSecretPassword123", rawCreateJson);

        // 2. 查询数据源详情
        var getResp = await _client.GetAsync($"/api/datasources/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var fetched = await getResp.Content.ReadFromJsonAsync<DataSourceResponse>();
        Assert.NotNull(fetched);
        Assert.True(fetched.HasPassword);
        Assert.Equal("******", fetched.MaskedPassword);

        // 3. 更新数据源（POST /update 且 Password = null 保留原密码）
        var updateReq = new UpsertDataSourceRequest
        {
            Name = "IntegrationTestPgRenamed",
            Engine = DbEngine.Postgres,
            Host = "localhost",
            Port = 5432,
            DatabaseName = "postgres",
            Username = "postgres",
            Password = null, // 保留既有密码
            Options = new DriverProfileOptionsDto()
        };

        var updateResp = await _client.PostAsJsonAsync($"/api/datasources/{created.Id}/update", updateReq);
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        var updated = await updateResp.Content.ReadFromJsonAsync<DataSourceResponse>();
        Assert.NotNull(updated);
        Assert.Equal("IntegrationTestPgRenamed", updated.Name);
        Assert.True(updated.HasPassword); // 依然拥有加密凭据
        Assert.Equal("******", updated.MaskedPassword);

        // 深入验证 SQLite 中密文确实保留且可还原为原始密码，防止 PUT(Password=null) 误清空密文
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
        var protector = scope.ServiceProvider.GetRequiredService<ICredentialProtector>();
        var stored = await db.DataSourceProfiles.AsNoTracking().SingleAsync(d => d.Id == created.Id);
        Assert.NotNull(stored.EncryptedPassword);
        Assert.NotEqual("SuperSecretPassword123", stored.EncryptedPassword);
        Assert.Equal("SuperSecretPassword123", protector.Unprotect(stored.EncryptedPassword));
    }

    /// <summary>
    /// 测试 /api/jobs CRUD 与非法配置 ProblemDetails 快速失败。
    /// </summary>
    [Fact]
    public async Task SyncJob_CrudAndValidation_ShouldReturnProblemDetailsOnInvalidInput()
    {
        // 1. 发送空的 Job 配置 -> 期望返回 400 ProblemDetails
        var invalidReq = new UpsertSyncJobRequest
        {
            Name = "",
            EnvironmentKey = "Dev",
            Tasks = []
        };

        var badResp = await _client.PostAsJsonAsync("/api/jobs", invalidReq);
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        Assert.Contains("problem+json", badResp.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        using (var problemDoc = JsonDocument.Parse(await badResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(400, problemDoc.RootElement.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(problemDoc.RootElement.GetProperty("detail").GetString()));
        }

        // 2. 先创建两个真实数据源用于支撑 Job 关联
        var dsSrc = await CreateDataSourceHelperAsync("JobSourceDs", DbEngine.SqlServer, 1433);
        var dsDst = await CreateDataSourceHelperAsync("JobTargetDs", DbEngine.Postgres, 5432);

        // 3. 创建有效的同步作业
        var validJobReq = new UpsertSyncJobRequest
        {
            Name = "ValidIntegrationSyncJob",
            EnvironmentKey = "Dev",
            IsEnabled = true,
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = dsSrc.Id,
                    SourceTable = "source_items",
                    TargetDataSourceId = dsDst.Id,
                    TargetTable = "target_items",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        };

        var createJobResp = await _client.PostAsJsonAsync("/api/jobs", validJobReq);
        Assert.Equal(HttpStatusCode.Created, createJobResp.StatusCode);

        var jobDetail = await createJobResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>();
        Assert.NotNull(jobDetail);
        Assert.Equal("ValidIntegrationSyncJob", jobDetail.Name);
        Assert.Single(jobDetail.Tasks);

        // 4. 查询作业清单
        var listResp = await _client.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var jobs = await listResp.Content.ReadFromJsonAsync<List<SyncJobSummaryResponse>>();
        Assert.NotNull(jobs);
        Assert.Contains(jobs, j => j.Id == jobDetail.Id);

        // 5. 通过 POST 快捷切换启停与删除作业（验证无 PATCH / DELETE 依赖）
        var toggleResp = await _client.PostAsJsonAsync($"/api/jobs/{jobDetail.Id}/enabled", new SetJobEnabledRequest { IsEnabled = false });
        Assert.Equal(HttpStatusCode.OK, toggleResp.StatusCode);
        var toggled = await toggleResp.Content.ReadFromJsonAsync<SyncJobSummaryResponse>();
        Assert.NotNull(toggled);
        Assert.False(toggled.IsEnabled);

        var deleteResp = await _client.PostAsync($"/api/jobs/{jobDetail.Id}/delete", content: null);
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);
    }

    /// <summary>
    /// 测试 POST /api/datasources/databases 校验：Oracle 未填服务名返回 400；编辑态传入不存在的 ExistingDataSourceId 返回 404。
    /// </summary>
    [Fact]
    public async Task DiscoverDatabases_ShouldValidateOracleServiceNameAndExistingId()
    {
        var oracleReq = new DiscoverDatabasesRequest
        {
            Engine = DbEngine.Oracle,
            Host = "127.0.0.1",
            Port = 1521,
            DatabaseName = "",
            Username = "system"
        };
        var oracleResp = await _client.PostAsJsonAsync("/api/datasources/databases", oracleReq);
        Assert.Equal(HttpStatusCode.BadRequest, oracleResp.StatusCode);

        var missingIdReq = new DiscoverDatabasesRequest
        {
            ExistingDataSourceId = Guid.NewGuid(),
            Engine = DbEngine.SqlServer,
            Host = "127.0.0.1",
            Port = 1433,
            DatabaseName = "",
            Username = "sa",
            Password = null
        };
        var missingResp = await _client.PostAsJsonAsync("/api/datasources/databases", missingIdReq);
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
    }

    private async Task<DataSourceResponse> CreateDataSourceHelperAsync(string name, DbEngine engine, int port)
    {
        var req = new UpsertDataSourceRequest
        {
            Name = name,
            Engine = engine,
            Host = "127.0.0.1",
            Port = port,
            DatabaseName = "testdb",
            Username = "user1",
            Password = "pwd"
        };
        var resp = await _client.PostAsJsonAsync("/api/datasources", req);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<DataSourceResponse>())!;
    }

    /// <summary>
    /// 自定义 WebApplicationFactory，将 SQLite 数据库与数据保护路径隔离至独立的临时目录，
    /// 并通过真实配置种子管理员 + <c>POST /api/auth/login</c> 提供带 Bearer 令牌的认证客户端。
    /// </summary>
    public sealed class CustomWebApplicationFactory : WebApplicationFactory<Program>
    {
        /// <summary>集成测试默认种子管理员用户名。</summary>
        public const string SeedAdminUsername = "test_admin";

        /// <summary>集成测试默认种子管理员密码。</summary>
        public const string SeedAdminPassword = "TestAdminPass!2026";

        private readonly string _tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "etlkit-sync-tests",
            $"test-db-{Guid.NewGuid():N}");

        private readonly object _tokenLock = new();
        private string? _cachedAdminToken;

        /// <summary>临时隔离 SQLite 数据库文件绝对路径。</summary>
        public string TempDatabasePath => Path.Combine(_tempDirectory, "test_synchronizer.db");

        /// <summary>
        /// 创建一个携带真实管理员 Bearer 令牌的 <see cref="HttpClient"/>（严格走完整认证链路，不在测试中关闭鉴权）。
        /// </summary>
        public HttpClient CreateAuthenticatedAdminClient()
        {
            string token = GetOrCreateAdminToken();
            HttpClient client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        private static readonly JsonSerializerOptions AuthJsonOptions = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };

        private string GetOrCreateAdminToken()
        {
            lock (_tokenLock)
            {
                if (!string.IsNullOrEmpty(_cachedAdminToken))
                {
                    return _cachedAdminToken;
                }

                using HttpClient loginClient = CreateClient();
                HttpResponseMessage resp = loginClient
                    .PostAsJsonAsync("/api/auth/login", new LoginRequest
                    {
                        Username = SeedAdminUsername,
                        Password = SeedAdminPassword
                    })
                    .GetAwaiter()
                    .GetResult();
                resp.EnsureSuccessStatusCode();

                AuthLoginResponse? payload = resp.Content
                    .ReadFromJsonAsync<AuthLoginResponse>(AuthJsonOptions)
                    .GetAwaiter()
                    .GetResult();
                if (payload is null || string.IsNullOrWhiteSpace(payload.AccessToken))
                {
                    throw new InvalidOperationException("Failed to acquire Bearer access token for integration test admin.");
                }

                _cachedAdminToken = payload.AccessToken;
                return _cachedAdminToken;
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_tempDirectory);
            string dpKeysDir = Path.Combine(_tempDirectory, "dp-keys");

            // Minimal Hosting (WebApplication.CreateBuilder) 会在 ConfigureAppConfiguration 之前执行 Program.cs 中的 DI 注册，
            // 因此必须通过 UseSetting 提前注入配置键，确保 AddSynchronizerInfrastructure 真正读取独立临时 SQLite 与密钥路径。
            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={TempDatabasePath}");
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", dpKeysDir);
            builder.UseSetting("Auth:SeedAdminUsername", SeedAdminUsername);
            builder.UseSetting("Auth:SeedAdminPassword", SeedAdminPassword);
            builder.UseSetting("Auth:SeedAdminDisplayName", "集成测试管理员");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            // 释放 SQLite 连接池句柄，避免 Windows 上临时目录删除时报文件占用
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_tempDirectory))
                {
                    Directory.Delete(_tempDirectory, recursive: true);
                }
            }
            catch
            {
                // 忽略测试清理时的短暂文件占用
            }
        }
    }
}
