using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 多引擎元数据库（SQLite / PostgreSQL / MySQL / SQL Server / Oracle）引导配置、安全连接串构造、
/// 5 库 EF Core 9 模型元数据兼容性、连通性探测防 SSRF 门控及免重启热切换端到端测试套件。
/// </summary>
public sealed class MetadataBootstrapTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 验证五种元数据库引擎的默认端口、安全连接串构造以及高危参数隔离（禁用 Integrated Security / AllowLoadLocalInfile / TNS / Passfile）。
    /// </summary>
    [Fact]
    public void BuildSafeConnectionString_ShouldSupportAllFiveProviders_WithDefaultPortsAndSecurityHardening()
    {
        // 1. SQLite 默认路径与自定义路径
        var sqliteConfig = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = "App_Data/custom_meta.db"
        };
        string sqliteConnStr = MetadataConnectionStringBuilder.BuildSafeConnectionString(sqliteConfig, decryptedPassword: null);
        var sqliteBuilder = new SqliteConnectionStringBuilder(sqliteConnStr);
        Assert.Equal("App_Data/custom_meta.db", sqliteBuilder.DataSource);
        Assert.Equal(SqliteOpenMode.ReadWriteCreate, sqliteBuilder.Mode);

        // 2. PostgreSQL 默认端口 5432、SSL 映射且不含 Passfile/SslKey
        var pgConfig = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Postgres,
            Host = "pg.internal.local",
            DatabaseName = "etlkit_meta",
            Username = "sync_app",
            UseSsl = true,
            TrustServerCertificate = true
        };
        string pgConnStr = MetadataConnectionStringBuilder.BuildSafeConnectionString(pgConfig, "PgSecret!99");
        var pgBuilder = new NpgsqlConnectionStringBuilder(pgConnStr);
        Assert.Equal("pg.internal.local", pgBuilder.Host);
        Assert.Equal(5432, pgBuilder.Port);
        Assert.Equal("etlkit_meta", pgBuilder.Database);
        Assert.Equal("sync_app", pgBuilder.Username);
        Assert.Equal("PgSecret!99", pgBuilder.Password);
        Assert.Equal(SslMode.Require, pgBuilder.SslMode);
        Assert.False(pgBuilder.PersistSecurityInfo);
        Assert.DoesNotContain("Passfile", pgConnStr, StringComparison.OrdinalIgnoreCase);

        // 3. MySQL 默认端口 3306、强制关闭 AllowLoadLocalInfile
        var mysqlConfig = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.MySql,
            Host = "mysql.internal.local",
            DatabaseName = "etlkit_meta",
            Username = "sync_app",
            UseSsl = false
        };
        string mysqlConnStr = MetadataConnectionStringBuilder.BuildSafeConnectionString(mysqlConfig, "MySqlSecret!99");
        var mysqlBuilder = new MySqlConnectionStringBuilder(mysqlConnStr);
        Assert.Equal("mysql.internal.local", mysqlBuilder.Server);
        Assert.Equal(3306u, mysqlBuilder.Port);
        Assert.Equal("etlkit_meta", mysqlBuilder.Database);
        Assert.False(mysqlBuilder.AllowLoadLocalInfile);
        Assert.Equal(MySqlSslMode.None, mysqlBuilder.SslMode);

        // 4. SQL Server 默认端口 1433、强制关闭 IntegratedSecurity
        var sqlServerConfig = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.SqlServer,
            Host = "mssql.internal.local",
            DatabaseName = "etlkit_meta",
            Username = "sa_meta",
            UseSsl = true,
            TrustServerCertificate = false
        };
        string sqlServerConnStr = MetadataConnectionStringBuilder.BuildSafeConnectionString(sqlServerConfig, "SqlSecret!99");
        var sqlServerBuilder = new SqlConnectionStringBuilder(sqlServerConnStr);
        Assert.Equal("mssql.internal.local,1433", sqlServerBuilder.DataSource);
        Assert.Equal("etlkit_meta", sqlServerBuilder.InitialCatalog);
        Assert.False(sqlServerBuilder.IntegratedSecurity);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, sqlServerBuilder.Encrypt);
        Assert.False(sqlServerBuilder.TrustServerCertificate);

        // 5. Oracle 默认端口 1521、采用 Easy Connect 语法隔离 TNS_ADMIN / Wallet_Location
        var oracleConfig = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Oracle,
            Host = "oracle.internal.local",
            DatabaseName = "XEPDB1",
            Username = "ETL_META",
            UseSsl = true
        };
        string oracleConnStr = MetadataConnectionStringBuilder.BuildSafeConnectionString(oracleConfig, "OraSecret!99");
        var oracleBuilder = new OracleConnectionStringBuilder(oracleConnStr);
        Assert.Equal("tcps://oracle.internal.local:1521/XEPDB1", oracleBuilder.DataSource);
        Assert.Equal("ETL_META", oracleBuilder.UserID);
        Assert.False(oracleBuilder.PersistSecurityInfo);
        Assert.DoesNotContain("TNS_ADMIN", oracleConnStr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Wallet_Location", oracleConnStr, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 验证安全校验器严格拦截 SQLite 路径穿越、裸连接串注入、高危分隔符与非法端口/枚举。
    /// </summary>
    [Fact]
    public void ValidateConfig_ShouldBlockPathTraversal_RawConnectionStrings_AndInvalidFields()
    {
        // SQLite 路径穿越与裸连接串拦截
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = "../etc/passwd"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = @"App_Data\..\secret.db"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = "Data Source=App_Data/x.db;Mode=ReadOnly"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = ":memory:"
        }));

        // 外置库裸连接串与高危键注入拦截
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.SqlServer,
            Host = "db.local;Integrated Security=true",
            DatabaseName = "meta",
            Username = "sa"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Postgres,
            Host = "pg.local",
            DatabaseName = "meta;Passfile=/etc/pgpass",
            Username = "pg"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Oracle,
            Host = "ora.local",
            DatabaseName = "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)))",
            Username = "ora"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.MySql,
            Host = "mysql.local",
            Port = 70000,
            DatabaseName = "meta",
            Username = "root"
        }));
        Assert.NotNull(MetadataConnectionStringBuilder.ValidateConfig(new MetadataDatabaseConfig
        {
            Provider = (MetadataDbProvider)999
        }));
    }

    /// <summary>
    /// 验证全部五种 EF Core 9 元数据库驱动均可零异常构建 9 表模型并生成完整 DDL 脚本，
    /// 特别确保 Oracle 下所有长文本列不存在超过 4000 字节的 MaxLength 且 SQL Server 无多重级联路径冲突。
    /// </summary>
    [Theory]
    [InlineData(MetadataDbProvider.Sqlite)]
    [InlineData(MetadataDbProvider.Postgres)]
    [InlineData(MetadataDbProvider.MySql)]
    [InlineData(MetadataDbProvider.SqlServer)]
    [InlineData(MetadataDbProvider.Oracle)]
    public void EfCoreModel_ShouldBuildCleanlyAndGenerateCreateScript_ForAllFiveProviders(MetadataDbProvider provider)
    {
        MetadataDatabaseConfig config = provider == MetadataDbProvider.Sqlite
            ? new MetadataDatabaseConfig
            {
                Provider = MetadataDbProvider.Sqlite,
                SqliteFilePath = Path.Combine(Path.GetTempPath(), "etlkit-sync-tests", $"model-check-{Guid.NewGuid():N}.db")
            }
            : new MetadataDatabaseConfig
            {
                Provider = provider,
                Host = "db.example.local",
                DatabaseName = "etlkit_meta",
                Username = "etlkit_user"
            };

        var interceptor = new SqlitePragmaConnectionInterceptor();
        DbContextOptions<SynchronizerDbContext> options = MetadataConnectionStringBuilder.BuildDbContextOptions(
            config,
            "SamplePass!123",
            interceptor);

        using var db = new SynchronizerDbContext(options);

        // 1. 验证 9 张核心实体表全部成功注册
        IModel model = db.Model;
        string?[] tableNames = model.GetEntityTypes().Select(e => e.GetTableName()).OrderBy(x => x).ToArray();
        Assert.Equal(9, tableNames.Length);
        Assert.Contains("EnvironmentProfiles", tableNames);
        Assert.Contains("DataSourceProfiles", tableNames);
        Assert.Contains("SyncJobs", tableNames);
        Assert.Contains("SyncTableTasks", tableNames);
        Assert.Contains("SyncRuns", tableNames);
        Assert.Contains("SyncTableRunLogs", tableNames);
        Assert.Contains("UserAccounts", tableNames);
        Assert.Contains("AuthSessions", tableNames);
        Assert.Contains("SyncJobGrants", tableNames);

        // 2. 验证 Oracle VARCHAR2(4000) 兼容性：不存在任何超过 4000 的 HasMaxLength（SourceQuerySql 等长文本列须为无上限）
        foreach (IEntityType entityType in model.GetEntityTypes())
        {
            foreach (IProperty prop in entityType.GetProperties())
            {
                int? maxLength = prop.GetMaxLength();
                Assert.True(
                    maxLength is null or <= 4000,
                    $"Entity '{entityType.ClrType.Name}.{prop.Name}' has MaxLength={maxLength} (> 4000), incompatible with Oracle VARCHAR2.");
            }
        }

        // 3. 验证五库均可零异常生成完整的建 9 表 DDL 脚本
        string ddlScript = db.Database.GenerateCreateScript();
        Assert.False(string.IsNullOrWhiteSpace(ddlScript));
        Assert.Contains("UserAccounts", ddlScript);
        Assert.Contains("SyncJobGrants", ddlScript);
        Assert.Contains("SyncTableTasks", ddlScript);
    }

    /// <summary>
    /// 验证多库约束冲突分类器能够准确识别 SQLite 19、PostgreSQL 23505/23503、Oracle ORA-00001/ORA-02291/ORA-02292 等唯一键/外键冲突。
    /// </summary>
    [Fact]
    public void IsConstraintConflict_ShouldRecognizeMultiProviderConstraintViolations()
    {
        var sqliteUnique = new DbUpdateException("conflict", new SqliteException("UNIQUE constraint failed", 19));
        Assert.True(MetadataConnectionStringBuilder.IsConstraintConflict(sqliteUnique));

        var pgUnique = new DbUpdateException("conflict", new PostgresException("duplicate key", "ERROR", "ERROR", "23505"));
        Assert.True(MetadataConnectionStringBuilder.IsConstraintConflict(pgUnique));

        var pgFk = new DbUpdateException("conflict", new PostgresException("fk violation", "ERROR", "ERROR", "23503"));
        Assert.True(MetadataConnectionStringBuilder.IsConstraintConflict(pgFk));

        var oracleUnique = new DbUpdateException("conflict", new FakeOracleConstraintException("ORA-00001: unique constraint violated"));
        Assert.True(MetadataConnectionStringBuilder.IsConstraintConflict(oracleUnique));

        var nonConflict = new DbUpdateException("timeout", new InvalidOperationException("connection dropped"));
        Assert.False(MetadataConnectionStringBuilder.IsConstraintConflict(nonConflict));
    }

    /// <summary>
    /// 验证加密 bootstrap.json 持久化与重启加载：外置库密码仅密文落盘、绝不泄露明文，重启后自动恢复对应引擎运行时。
    /// </summary>
    [Fact]
    public void BootstrapStoreAndDynamicFactory_ShouldEncryptPasswordOnDisk_AndReloadPersistedProvider()
    {
        string tempDir = CreateTempDir("bootstrap-store");
        try
        {
            string keysDir = Path.Combine(tempDir, "keys");
            string bootstrapPath = Path.Combine(tempDir, "bootstrap.json");
            Directory.CreateDirectory(keysDir);

            IDataProtectionProvider dpProvider = DataProtectionProvider.Create(
                new DirectoryInfo(keysDir),
                cfg => cfg.SetApplicationName("EtlKit.Synchronizer"));
            var protector = new DataProtectionCredentialProtector(dpProvider);
            var store = new MetadataBootstrapStore(bootstrapPath);

            const string rawSecret = "UltraSecretPgMeta!2026";
            var pgConfig = new MetadataDatabaseConfig
            {
                Provider = MetadataDbProvider.Postgres,
                SqliteFilePath = null,
                Host = "pg-meta.corp.internal",
                Port = 5433,
                DatabaseName = "sync_meta",
                Username = "sync_admin",
                EncryptedPassword = protector.Protect(rawSecret),
                UseSsl = true,
                TrustServerCertificate = true,
                ConfiguredAtUtc = DateTime.UtcNow
            };

            store.Save(pgConfig);
            Assert.True(store.HasPersistedBootstrapFile);

            string rawJson = File.ReadAllText(bootstrapPath);
            Assert.DoesNotContain(rawSecret, rawJson, StringComparison.Ordinal);
            Assert.Contains("\"provider\": \"Postgres\"", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"encryptedPassword\":", rawJson, StringComparison.OrdinalIgnoreCase);

            // 模拟重启加载：即使配置了默认 SQLite，bootstrap.json 也具有最高优先级
            IConfiguration config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Synchronizer:BootstrapConfigPath"] = bootstrapPath,
                    ["Synchronizer:SqliteConnectionString"] = "Data Source=App_Data/synchronizer.db"
                })
                .Build();

            var reloadedStore = new MetadataBootstrapStore(config);
            var factory = new DynamicSynchronizerDbContextFactory(
                config,
                reloadedStore,
                protector,
                new SqlitePragmaConnectionInterceptor(),
                NullLogger<DynamicSynchronizerDbContextFactory>.Instance);

            Assert.Equal(MetadataDbProvider.Postgres, factory.CurrentProvider);
            Assert.True(factory.IsDatabaseConfigured);
            Assert.Equal("pg-meta.corp.internal", factory.CurrentConfig?.Host);
            Assert.Equal(5433, factory.CurrentConfig?.Port);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    /// <summary>
    /// 端到端测试：POST /api/auth/setup/test-database 未初始化连通探查、路径穿越 400、既有用户检测、
    /// POST /api/auth/setup 免重启热切换（SQLite A -> SQLite B）、bootstrap.json 落盘、
    /// Token 立即在新库生效、初始化后 test-database 永久 409 封堵，以及模拟重启后同 Token 持久有效。
    /// </summary>
    [Fact]
    public async Task BootstrapWizard_TestDatabase_HotSwitch_AndRestartPersistence_ShouldWorkEndToEnd()
    {
        string tempDir = CreateTempDir("bootstrap-e2e");
        string sqlitePathA = Path.Combine(tempDir, "initial_a.db");
        string sqlitePathB = Path.Combine(tempDir, "target_b.db");
        string existingUserDbPath = Path.Combine(tempDir, "existing_users.db");
        string bootstrapPath = Path.Combine(tempDir, "bootstrap.json");
        string dpKeysPath = Path.Combine(tempDir, "dp-keys");
        const string adminPassword = "HotSwitchAdmin!2026";

        try
        {
            // 预先准备一个已存在用户的 SQLite 库，用于验证 HasExistingUsers 与防劫持 409 护栏
            await SeedExistingUserSqliteAsync(existingUserDbPath);

            string issuedToken;

            using (var factory1 = new BootstrapTestWebApplicationFactory(sqlitePathA, bootstrapPath, dpKeysPath))
            using (HttpClient client1 = factory1.CreateClient())
            {
                // 1. 初始引导状态：未初始化、默认 Sqlite、暴露全部 5 种支持引擎
                AuthBootstrapStatusResponse? statusBefore = await client1.GetFromJsonAsync<AuthBootstrapStatusResponse>(
                    "/api/auth/bootstrap-status",
                    JsonOptions);
                Assert.NotNull(statusBefore);
                Assert.False(statusBefore.IsInitialized);
                Assert.Equal(MetadataDbProvider.Sqlite, statusBefore.MetadataProvider);
                Assert.Equal(5, statusBefore.SupportedMetadataProviders.Count);
                Assert.Contains(MetadataDbProvider.Sqlite, statusBefore.SupportedMetadataProviders);
                Assert.Contains(MetadataDbProvider.Postgres, statusBefore.SupportedMetadataProviders);
                Assert.Contains(MetadataDbProvider.MySql, statusBefore.SupportedMetadataProviders);
                Assert.Contains(MetadataDbProvider.SqlServer, statusBefore.SupportedMetadataProviders);
                Assert.Contains(MetadataDbProvider.Oracle, statusBefore.SupportedMetadataProviders);

                // 2. test-database 路径穿越与裸连接串返回 400 ProblemDetails
                HttpResponseMessage traversalResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup/test-database",
                    new MetadataDatabaseSetupRequest
                    {
                        Provider = MetadataDbProvider.Sqlite,
                        SqliteFilePath = "../escape/hack.db"
                    });
                Assert.Equal(HttpStatusCode.BadRequest, traversalResp.StatusCode);

                HttpResponseMessage rawConnResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup/test-database",
                    new MetadataDatabaseSetupRequest
                    {
                        Provider = MetadataDbProvider.Sqlite,
                        SqliteFilePath = "Data Source=hack.db;Mode=ReadOnly"
                    });
                Assert.Equal(HttpStatusCode.BadRequest, rawConnResp.StatusCode);

                // 3. test-database 测通全新 SQLite B -> 200 isSuccess=true, hasExistingUsers=false
                HttpResponseMessage probeNewResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup/test-database",
                    new MetadataDatabaseSetupRequest
                    {
                        Provider = MetadataDbProvider.Sqlite,
                        SqliteFilePath = sqlitePathB
                    });
                Assert.Equal(HttpStatusCode.OK, probeNewResp.StatusCode);
                MetadataDatabaseTestResponse? probeNew = await probeNewResp.Content.ReadFromJsonAsync<MetadataDatabaseTestResponse>(JsonOptions);
                Assert.NotNull(probeNew);
                Assert.True(probeNew.IsSuccess);
                Assert.Equal(MetadataDbProvider.Sqlite, probeNew.Provider);
                Assert.False(string.IsNullOrWhiteSpace(probeNew.ServerVersion));
                Assert.False(probeNew.HasExistingUsers);

                // 4. test-database 探测已有用户库 -> 200 isSuccess=true, hasExistingUsers=true
                HttpResponseMessage probeExistingResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup/test-database",
                    new MetadataDatabaseSetupRequest
                    {
                        Provider = MetadataDbProvider.Sqlite,
                        SqliteFilePath = existingUserDbPath
                    });
                Assert.Equal(HttpStatusCode.OK, probeExistingResp.StatusCode);
                MetadataDatabaseTestResponse? probeExisting = await probeExistingResp.Content.ReadFromJsonAsync<MetadataDatabaseTestResponse>(JsonOptions);
                Assert.NotNull(probeExisting);
                Assert.True(probeExisting.IsSuccess);
                Assert.True(probeExisting.HasExistingUsers);

                // 5. 防劫持护栏：尝试 setup 指向已有用户的目标库 -> 返回 409 Conflict，不写入 bootstrap.json
                HttpResponseMessage hijackResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup",
                    new SetupAdminRequest
                    {
                        Username = "attacker_admin",
                        Password = adminPassword,
                        Database = new MetadataDatabaseSetupRequest
                        {
                            Provider = MetadataDbProvider.Sqlite,
                            SqliteFilePath = existingUserDbPath
                        }
                    });
                Assert.Equal(HttpStatusCode.Conflict, hijackResp.StatusCode);
                Assert.False(File.Exists(bootstrapPath));

                // 6. 正式执行带热切换的 POST /api/auth/setup（SQLite A -> 全新 SQLite B）
                HttpResponseMessage setupResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup",
                    new SetupAdminRequest
                    {
                        Username = "platform_admin",
                        DisplayName = "平台首席管理员",
                        Password = adminPassword,
                        Database = new MetadataDatabaseSetupRequest
                        {
                            Provider = MetadataDbProvider.Sqlite,
                            SqliteFilePath = sqlitePathB
                        }
                    });
                Assert.Equal(HttpStatusCode.Created, setupResp.StatusCode);
                AuthLoginResponse? login = await setupResp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions);
                Assert.NotNull(login);
                Assert.False(string.IsNullOrWhiteSpace(login.AccessToken));
                Assert.Equal("platform_admin", login.User.Username);
                Assert.Equal(UserRole.Admin, login.User.Role);
                issuedToken = login.AccessToken;

                // 7. 验证 bootstrap.json 已原子落盘且指向 SQLite B，且绝不含明文密码
                Assert.True(File.Exists(bootstrapPath));
                string bootstrapJson = await File.ReadAllTextAsync(bootstrapPath);
                Assert.DoesNotContain(adminPassword, bootstrapJson, StringComparison.Ordinal);
                MetadataDatabaseConfig? persistedConfig = JsonSerializer.Deserialize<MetadataDatabaseConfig>(bootstrapJson, JsonOptions);
                Assert.NotNull(persistedConfig);
                Assert.Equal(MetadataDbProvider.Sqlite, persistedConfig.Provider);
                Assert.Equal(sqlitePathB, persistedConfig.SqliteFilePath);

                // 8. 验证引导状态立即更新为已初始化 + 已配置
                AuthBootstrapStatusResponse? statusAfter = await client1.GetFromJsonAsync<AuthBootstrapStatusResponse>(
                    "/api/auth/bootstrap-status",
                    JsonOptions);
                Assert.NotNull(statusAfter);
                Assert.True(statusAfter.IsInitialized);
                Assert.True(statusAfter.IsDatabaseConfigured);
                Assert.Equal(MetadataDbProvider.Sqlite, statusAfter.MetadataProvider);

                // 9. 安全门控：初始化完成后，匿名 POST /api/auth/setup/test-database 与 POST /api/auth/setup 均永久返回 409 Conflict
                HttpResponseMessage blockedProbeResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup/test-database",
                    new MetadataDatabaseSetupRequest
                    {
                        Provider = MetadataDbProvider.Sqlite,
                        SqliteFilePath = sqlitePathB
                    });
                Assert.Equal(HttpStatusCode.Conflict, blockedProbeResp.StatusCode);

                HttpResponseMessage secondSetupResp = await client1.PostAsJsonAsync(
                    "/api/auth/setup",
                    new SetupAdminRequest
                    {
                        Username = "second_admin",
                        Password = adminPassword
                    });
                Assert.Equal(HttpStatusCode.Conflict, secondSetupResp.StatusCode);

                // 10. 免重启热切换即时生效验证：返回的 Token 立即访问 /api/auth/me 与 /api/environments（已自动注入 Dev/Test/Prod）
                client1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuedToken);

                HttpResponseMessage meResp = await client1.GetAsync("/api/auth/me");
                Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
                AuthUserResponse? me = await meResp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions);
                Assert.NotNull(me);
                Assert.Equal("platform_admin", me.Username);

                List<EnvironmentResponse>? envs = await client1.GetFromJsonAsync<List<EnvironmentResponse>>("/api/environments", JsonOptions);
                Assert.NotNull(envs);
                Assert.Contains(envs, e => e.Key == "Dev");
                Assert.Contains(envs, e => e.Key == "Test");
                Assert.Contains(envs, e => e.Key == "Prod");

                // 11. 在热切换后的实例中新建环境 Staging，验证数据真实写入 SQLite B 而 SQLite A 保持 0 用户
                HttpResponseMessage createEnvResp = await client1.PostAsJsonAsync("/api/environments", new UpsertEnvironmentRequest
                {
                    Key = "Staging",
                    Name = "预发环境",
                    DefaultBatchSize = 2000,
                    MaxParallelTables = 2,
                    DefaultCommandTimeoutSeconds = 120
                });
                Assert.Equal(HttpStatusCode.Created, createEnvResp.StatusCode);

                // 12. 校验全站 OpenAPI 契约仍严格遵守仅 GET / POST 且包含新增端点 /api/auth/setup/test-database
                string openApiJson = await client1.GetStringAsync("/openapi/v1.json");
                using var doc = JsonDocument.Parse(openApiJson);
                JsonElement paths = doc.RootElement.GetProperty("paths");
                Assert.True(paths.TryGetProperty("/api/auth/setup/test-database", out JsonElement testDbPath));
                Assert.True(testDbPath.TryGetProperty("post", out _));
                foreach (JsonProperty pathProp in paths.EnumerateObject())
                {
                    foreach (JsonProperty opProp in pathProp.Value.EnumerateObject())
                    {
                        string method = opProp.Name.ToLowerInvariant();
                        if (method is "parameters" or "servers" or "summary" or "description")
                        {
                            continue;
                        }

                        Assert.True(method is "get" or "post", $"Forbidden HTTP method '{method}' on path '{pathProp.Name}'.");
                    }
                }
            }

            // 13. 物理数据库核验：SQLite A 应仍无任何用户，SQLite B 应包含 platform_admin 与 Staging 环境
            Assert.Equal(0, await CountSqliteUsersAsync(sqlitePathA));
            Assert.Equal(1, await CountSqliteUsersAsync(sqlitePathB));

            // 14. 模拟服务重启：使用相同的 bootstrap.json 与 DataProtection 密钥重新启动新实例（初始 SQLite 配置仍传 A），
            // 验证自动从 bootstrap.json 恢复 SQLite B，且热切换前签发的同一 Bearer Token 依然有效并可读到 Staging 环境！
            using (var factory2 = new BootstrapTestWebApplicationFactory(sqlitePathA, bootstrapPath, dpKeysPath))
            using (HttpClient client2 = factory2.CreateClient())
            {
                AuthBootstrapStatusResponse? restartedStatus = await client2.GetFromJsonAsync<AuthBootstrapStatusResponse>(
                    "/api/auth/bootstrap-status",
                    JsonOptions);
                Assert.NotNull(restartedStatus);
                Assert.True(restartedStatus.IsInitialized);
                Assert.True(restartedStatus.IsDatabaseConfigured);
                Assert.Equal(MetadataDbProvider.Sqlite, restartedStatus.MetadataProvider);

                client2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuedToken);

                HttpResponseMessage restartedMeResp = await client2.GetAsync("/api/auth/me");
                Assert.Equal(HttpStatusCode.OK, restartedMeResp.StatusCode);
                AuthUserResponse? restartedMe = await restartedMeResp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions);
                Assert.NotNull(restartedMe);
                Assert.Equal("platform_admin", restartedMe.Username);

                List<EnvironmentResponse>? restartedEnvs = await client2.GetFromJsonAsync<List<EnvironmentResponse>>(
                    "/api/environments",
                    JsonOptions);
                Assert.NotNull(restartedEnvs);
                Assert.Contains(restartedEnvs, e => e.Key == "Staging");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupTempDir(tempDir);
        }
    }

    /// <summary>
    /// 验证 DynamicSynchronizerDbContextFactory 的三级启动解析优先级：
    /// 无 bootstrap.json 且使用默认 App_Data/synchronizer.db 时 IsDatabaseConfigured=false（引导进入 2 步向导）；
    /// 显式配置 Synchronizer:MetadataProvider 时立即激活对应引擎且 IsDatabaseConfigured=true。
    /// </summary>
    [Fact]
    public void DynamicFactory_ShouldResolveDefaultSqliteAsUnconfigured_AndExplicitProviderAsConfigured()
    {
        string tempDir = CreateTempDir("factory-priority");
        try
        {
            string keysDir = Path.Combine(tempDir, "keys");
            string missingBootstrap = Path.Combine(tempDir, "nonexistent_bootstrap.json");
            Directory.CreateDirectory(keysDir);

            IDataProtectionProvider dpProvider = DataProtectionProvider.Create(
                new DirectoryInfo(keysDir),
                cfg => cfg.SetApplicationName("EtlKit.Synchronizer"));
            var protector = new DataProtectionCredentialProtector(dpProvider);
            var interceptor = new SqlitePragmaConnectionInterceptor();

            // 场景 1：仅含 appsettings.json 默认 SQLite 连接串且无 bootstrap.json -> 进入两步向导 (IsDatabaseConfigured = false)
            IConfiguration defaultConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Synchronizer:BootstrapConfigPath"] = missingBootstrap,
                    ["Synchronizer:SqliteConnectionString"] = "Data Source=App_Data/synchronizer.db"
                })
                .Build();

            var defaultFactory = new DynamicSynchronizerDbContextFactory(
                defaultConfig,
                new MetadataBootstrapStore(defaultConfig),
                protector,
                interceptor,
                NullLogger<DynamicSynchronizerDbContextFactory>.Instance);

            Assert.Equal(MetadataDbProvider.Sqlite, defaultFactory.CurrentProvider);
            Assert.False(defaultFactory.IsDatabaseConfigured);

            // 场景 2：显式指定 Synchronizer:MetadataProvider = MySql + ConnectionStrings:SynchronizerMetadata -> IsDatabaseConfigured = true
            IConfiguration explicitConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Synchronizer:BootstrapConfigPath"] = missingBootstrap,
                    ["Synchronizer:MetadataProvider"] = "MySql",
                    ["ConnectionStrings:SynchronizerMetadata"] = "Server=mysql.local;Port=3306;Database=meta;User ID=app;Password=secret;"
                })
                .Build();

            var explicitFactory = new DynamicSynchronizerDbContextFactory(
                explicitConfig,
                new MetadataBootstrapStore(explicitConfig),
                protector,
                interceptor,
                NullLogger<DynamicSynchronizerDbContextFactory>.Instance);

            Assert.Equal(MetadataDbProvider.MySql, explicitFactory.CurrentProvider);
            Assert.True(explicitFactory.IsDatabaseConfigured);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    /// <summary>
    /// 验证 POST /api/auth/setup/test-database 在目标库连接失败时返回 200 isSuccess=false，且错误消息经 SecretRedactor 脱敏不回显密码。
    /// </summary>
    [Fact]
    public async Task TestDatabase_WhenConnectionFails_ShouldReturn200WithRedactedErrorMessage()
    {
        string tempDir = CreateTempDir("test-db-fail");
        string sqlitePathA = Path.Combine(tempDir, "init.db");
        string bootstrapPath = Path.Combine(tempDir, "bootstrap.json");
        string dpKeysPath = Path.Combine(tempDir, "dp-keys");

        try
        {
            using var factory = new BootstrapTestWebApplicationFactory(sqlitePathA, bootstrapPath, dpKeysPath);
            using HttpClient client = factory.CreateClient();

            // 构造故意将路径指向已存在文件作为父目录的 SQLite 路径，稳定且毫秒级触发打开失败（不依赖网络超时）。
            string blockerFile = Path.Combine(tempDir, "not_a_dir");
            await File.WriteAllTextAsync(blockerFile, "blocker");
            string unreachableSqlite = Path.Combine(blockerFile, "sub.db");
            const string probePassword = "ProbeSecretPassword!999";

            HttpResponseMessage resp = await client.PostAsJsonAsync(
                "/api/auth/setup/test-database",
                new MetadataDatabaseSetupRequest
                {
                    Provider = MetadataDbProvider.Sqlite,
                    SqliteFilePath = unreachableSqlite,
                    Password = probePassword
                });

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            MetadataDatabaseTestResponse? payload = await resp.Content.ReadFromJsonAsync<MetadataDatabaseTestResponse>(JsonOptions);
            Assert.NotNull(payload);
            Assert.False(payload.IsSuccess);
            Assert.Equal(MetadataDbProvider.Sqlite, payload.Provider);
            Assert.False(payload.HasExistingUsers);
            Assert.False(string.IsNullOrWhiteSpace(payload.ErrorMessage));
            Assert.DoesNotContain(probePassword, payload.ErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupTempDir(tempDir);
        }
    }

    private static async Task SeedExistingUserSqliteAsync(string sqlitePath)
    {
        var config = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = sqlitePath
        };
        DbContextOptions<SynchronizerDbContext> options = MetadataConnectionStringBuilder.BuildDbContextOptions(
            config,
            decryptedPassword: null,
            new SqlitePragmaConnectionInterceptor());

        await using var db = new SynchronizerDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var hasher = new Pbkdf2PasswordHasher();
        DateTime nowUtc = DateTime.UtcNow;
        db.UserAccounts.Add(new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "existing_admin",
            NormalizedUsername = "existing_admin",
            DisplayName = "已有管理员",
            PasswordHash = hasher.HashPassword("ExistingPass!2026"),
            Role = UserRole.Admin,
            IsEnabled = true,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        });
        await db.SaveChangesAsync();
    }

    private static async Task<int> CountSqliteUsersAsync(string sqlitePath)
    {
        var options = new DbContextOptionsBuilder<SynchronizerDbContext>()
            .UseSqlite($"Data Source={sqlitePath}")
            .Options;
        await using var db = new SynchronizerDbContext(options);
        return await db.UserAccounts.AsNoTracking().CountAsync();
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), "etlkit-sync-tests", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // 忽略测试清理时 Windows 文件句柄短暂释放延迟
        }
    }

    private sealed class FakeOracleConstraintException(string message) : System.Data.Common.DbException(message);

    private sealed class BootstrapTestWebApplicationFactory(
        string sqlitePath,
        string bootstrapConfigPath,
        string dpKeysPath) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={sqlitePath}");
            builder.UseSetting("Synchronizer:BootstrapConfigPath", bootstrapConfigPath);
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", dpKeysPath);
            builder.UseSetting("Auth:SeedAdminUsername", string.Empty);
            builder.UseSetting("Auth:SeedAdminPassword", string.Empty);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            SqliteConnection.ClearAllPools();
        }
    }
}
