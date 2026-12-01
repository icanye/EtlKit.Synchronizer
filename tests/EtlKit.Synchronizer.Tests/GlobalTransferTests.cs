using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Transfer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 全局导入导出核心单元与端到端集成测试：
/// 覆盖 PBKDF2-SHA256 + AES-256-GCM 口令信封加解密、v2 整包二次加密导出/解密导入、
/// 无密码（Omit）导出兼容以及 v1 旧版逐数据源加密包向后兼容。
/// </summary>
public sealed class GlobalTransferTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void TransferPassphraseCrypto_RoundTrip_EncryptsAndDecrypts()
    {
        const string secret = "P@ssw0rd!SqlServer#2026";
        const string passphrase = "ExportSecretPassphrase123!";

        string envelope = TransferPassphraseCrypto.Encrypt(secret, passphrase);
        Assert.StartsWith("enc:v1:", envelope);
        Assert.DoesNotContain(secret, envelope);

        string decrypted = TransferPassphraseCrypto.Decrypt(envelope, passphrase);
        Assert.Equal(secret, decrypted);
    }

    [Fact]
    public void TransferPassphraseCrypto_WrongPassphrase_ThrowsCryptographicException()
    {
        string envelope = TransferPassphraseCrypto.Encrypt("db-secret-01", "CorrectPassphrase123");
        Assert.Throws<CryptographicException>(() =>
            TransferPassphraseCrypto.Decrypt(envelope, "WrongPassphrase999"));
    }

    [Fact]
    public void TransferPassphraseCrypto_ShortPassphrase_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            TransferPassphraseCrypto.Encrypt("db-secret-01", "short"));
    }

    [Fact]
    public void TransferBundle_DefaultValues_MatchBackwardCompatibilityExpectations()
    {
        var bundle = new TransferBundle();
        Assert.Equal(TransferBundle.CurrentFormatVersion, bundle.FormatVersion);
        Assert.Equal(2, bundle.FormatVersion);
        Assert.Equal(TransferSecretMode.Omit, bundle.SecretMode);
        Assert.False(bundle.HasEncryptedPayload);
        Assert.Null(bundle.PayloadCounts);
        Assert.Empty(bundle.Environments);
        Assert.Empty(bundle.Users);
        Assert.Empty(bundle.DataSources);
        Assert.Empty(bundle.Jobs);
        Assert.Empty(bundle.JobGrants);
    }

    /// <summary>
    /// 验证带口令导出（PassphraseEncrypted）对整个导出载荷执行二次加密：
    /// 导出 JSON 外层不泄漏任何明文用户名、密码哈希、主机地址或数据源密码，仅保留模块条数摘要与密文信封；
    /// 跨实例导入时缺口令/错口令均阻断，输入正确导出密码可完整还原用户密码哈希与数据源加密密码。
    /// </summary>
    [Fact]
    public async Task PassphraseEncryptedExport_ShouldEncryptWholePayload_AndRoundTripAcrossInstances()
    {
        const string exportPassphrase = "ExportWholeBundle#2026";
        const string alicePassword = "AliceUserPass!2026";
        const string dbPassword = "SuperSecretDbPwd!99";

        using var sourceFactory = new IsolatedTransferWebApplicationFactory();
        using var targetFactory = new IsolatedTransferWebApplicationFactory();

        using HttpClient sourceAdmin = await CreateAuthenticatedAdminClientAsync(sourceFactory);
        using HttpClient targetAdmin = await CreateAuthenticatedAdminClientAsync(targetFactory);

        // 在源实例创建普通用户与含密数据源
        HttpResponseMessage createUserResp = await sourceAdmin.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = "alice_transfer",
            DisplayName = "迁移测试用户",
            Password = alicePassword,
            Role = UserRole.Operator
        });
        Assert.Equal(HttpStatusCode.Created, createUserResp.StatusCode);

        HttpResponseMessage createDsResp = await sourceAdmin.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = "pg_encrypted_source",
            Engine = DbEngine.Postgres,
            Host = "pg-prod.internal.local",
            Port = 5432,
            DatabaseName = "erp_core",
            Username = "sync_reader",
            Password = dbPassword,
            EnvironmentKey = "Dev"
        });
        Assert.Equal(HttpStatusCode.Created, createDsResp.StatusCode);

        // 1. 以口令整包加密模式导出
        HttpResponseMessage exportResp = await sourceAdmin.PostAsJsonAsync("/api/transfer/export", new TransferExportRequest
        {
            Selection = new TransferSelection
            {
                IncludeEnvironments = true,
                IncludeUsers = true,
                IncludeDataSources = true,
                IncludeJobs = true,
                IncludeJobGrants = true
            },
            SecretMode = TransferSecretMode.PassphraseEncrypted,
            Passphrase = exportPassphrase
        });
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);

        string rawJson = await exportResp.Content.ReadAsStringAsync();
        TransferBundle? bundle = JsonSerializer.Deserialize<TransferBundle>(rawJson, JsonOptions);
        Assert.NotNull(bundle);

        // 校验外层已整包加密封箱，零明文业务数据、零用户哈希、零数据库密码泄漏
        Assert.Equal(TransferBundle.CurrentFormatVersion, bundle.FormatVersion);
        Assert.Equal(TransferSecretMode.PassphraseEncrypted, bundle.SecretMode);
        Assert.True(bundle.HasEncryptedPayload);
        Assert.StartsWith("enc:v1:", bundle.EncryptedPayload);
        Assert.NotNull(bundle.PayloadCounts);
        Assert.True(bundle.PayloadCounts.Users >= 2);
        Assert.Equal(1, bundle.PayloadCounts.DataSources);
        Assert.Empty(bundle.Environments);
        Assert.Empty(bundle.Users);
        Assert.Empty(bundle.DataSources);
        Assert.Empty(bundle.Jobs);
        Assert.Empty(bundle.JobGrants);

        Assert.DoesNotContain("alice_transfer", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("v1$100000$", rawJson, StringComparison.Ordinal);
        Assert.DoesNotContain("pg-prod.internal.local", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(dbPassword, rawJson, StringComparison.Ordinal);

        var importSelection = new TransferSelection
        {
            IncludeEnvironments = true,
            IncludeUsers = true,
            IncludeDataSources = true,
            IncludeJobs = false,
            IncludeJobGrants = false
        };

        // 2. 目标实例未提供口令预检：必须阻断，同时回传外层模块计数
        HttpResponseMessage noPassPreviewResp = await targetAdmin.PostAsJsonAsync("/api/transfer/preview", new TransferImportRequest
        {
            Bundle = bundle,
            Selection = importSelection,
            ConflictPolicy = TransferConflictPolicy.SkipExisting,
            Passphrase = null
        });
        Assert.Equal(HttpStatusCode.OK, noPassPreviewResp.StatusCode);
        TransferPreviewResponse? noPassPreview = await noPassPreviewResp.Content.ReadFromJsonAsync<TransferPreviewResponse>(JsonOptions);
        Assert.NotNull(noPassPreview);
        Assert.True(noPassPreview.RequiresPassphrase);
        Assert.False(noPassPreview.CanImport);
        Assert.NotEmpty(noPassPreview.Errors);
        Assert.Equal(bundle.PayloadCounts.Users, noPassPreview.Modules.Single(m => m.Module == "Users").TotalInBundle);

        // 3. 目标实例提供错误口令预检：必须阻断
        HttpResponseMessage wrongPassPreviewResp = await targetAdmin.PostAsJsonAsync("/api/transfer/preview", new TransferImportRequest
        {
            Bundle = bundle,
            Selection = importSelection,
            ConflictPolicy = TransferConflictPolicy.SkipExisting,
            Passphrase = "WrongExportPassword#999"
        });
        Assert.Equal(HttpStatusCode.OK, wrongPassPreviewResp.StatusCode);
        TransferPreviewResponse? wrongPassPreview = await wrongPassPreviewResp.Content.ReadFromJsonAsync<TransferPreviewResponse>(JsonOptions);
        Assert.NotNull(wrongPassPreview);
        Assert.False(wrongPassPreview.CanImport);
        Assert.NotEmpty(wrongPassPreview.Errors);

        // 4. 目标实例提供正确口令预检与执行导入
        HttpResponseMessage okPreviewResp = await targetAdmin.PostAsJsonAsync("/api/transfer/preview", new TransferImportRequest
        {
            Bundle = bundle,
            Selection = importSelection,
            ConflictPolicy = TransferConflictPolicy.SkipExisting,
            Passphrase = exportPassphrase
        });
        Assert.Equal(HttpStatusCode.OK, okPreviewResp.StatusCode);
        TransferPreviewResponse? okPreview = await okPreviewResp.Content.ReadFromJsonAsync<TransferPreviewResponse>(JsonOptions);
        Assert.NotNull(okPreview);
        Assert.True(okPreview.CanImport);
        Assert.Equal(1, okPreview.Modules.Single(m => m.Module == "DataSources").ToCreate);

        HttpResponseMessage importResp = await targetAdmin.PostAsJsonAsync("/api/transfer/import", new TransferImportRequest
        {
            Bundle = bundle,
            Selection = importSelection,
            ConflictPolicy = TransferConflictPolicy.SkipExisting,
            Passphrase = exportPassphrase
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
        TransferImportResultResponse? importResult = await importResp.Content.ReadFromJsonAsync<TransferImportResultResponse>(JsonOptions);
        Assert.NotNull(importResult);
        Assert.Empty(importResult.DataSourcesNeedingPassword);

        // 校验导入后的用户可用原密码直接登录目标实例（密码哈希无损还原）
        using HttpClient anonTarget = targetFactory.CreateClient();
        HttpResponseMessage aliceLogin = await anonTarget.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "alice_transfer",
            Password = alicePassword
        });
        Assert.Equal(HttpStatusCode.OK, aliceLogin.StatusCode);

        // 校验导入后的数据源已落库且密码已用目标机密钥重新加密存储
        List<DataSourceResponse>? targetDataSources = await targetAdmin.GetFromJsonAsync<List<DataSourceResponse>>("/api/datasources", JsonOptions);
        Assert.NotNull(targetDataSources);
        DataSourceResponse importedDs = Assert.Single(targetDataSources, d => d.Name == "pg_encrypted_source");
        Assert.True(importedDs.HasPassword);
    }

    /// <summary>
    /// 验证无密码导出（Omit）保持原有明文 JSON 导出行为不变：
    /// 不生成 EncryptedPayload、不含数据源密码、保留用户原 PBKDF2 哈希，且导入无需口令。
    /// </summary>
    [Fact]
    public async Task OmitModeExport_ShouldRemainUnencryptedAndBackwardCompatible()
    {
        const string bobPassword = "BobPlainExport!2026";
        const string dbPassword = "HiddenDbSecret!456";

        using var sourceFactory = new IsolatedTransferWebApplicationFactory();
        using var targetFactory = new IsolatedTransferWebApplicationFactory();

        using HttpClient sourceAdmin = await CreateAuthenticatedAdminClientAsync(sourceFactory);
        using HttpClient targetAdmin = await CreateAuthenticatedAdminClientAsync(targetFactory);

        Assert.Equal(HttpStatusCode.Created, (await sourceAdmin.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = "bob_omit",
            DisplayName = "无密码导出用户",
            Password = bobPassword,
            Role = UserRole.Viewer
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await sourceAdmin.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = "mysql_omit_source",
            Engine = DbEngine.MySql,
            Host = "mysql.local",
            Port = 3306,
            DatabaseName = "app_db",
            Username = "app_user",
            Password = dbPassword,
            EnvironmentKey = "Dev"
        })).StatusCode);

        HttpResponseMessage exportResp = await sourceAdmin.PostAsJsonAsync("/api/transfer/export", new TransferExportRequest
        {
            Selection = new TransferSelection
            {
                IncludeEnvironments = false,
                IncludeUsers = true,
                IncludeDataSources = true,
                IncludeJobs = false,
                IncludeJobGrants = false
            },
            SecretMode = TransferSecretMode.Omit
        });
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);

        string rawJson = await exportResp.Content.ReadAsStringAsync();
        TransferBundle? bundle = JsonSerializer.Deserialize<TransferBundle>(rawJson, JsonOptions);
        Assert.NotNull(bundle);

        Assert.False(bundle.HasEncryptedPayload);
        Assert.Null(bundle.PayloadCounts);
        Assert.DoesNotContain(dbPassword, rawJson, StringComparison.Ordinal);
        TransferUserItem bobItem = Assert.Single(bundle.Users, u => u.Username == "bob_omit");
        Assert.StartsWith("v1$100000$", bobItem.PasswordHash);

        // 无口令直接导入目标实例
        HttpResponseMessage importResp = await targetAdmin.PostAsJsonAsync("/api/transfer/import", new TransferImportRequest
        {
            Bundle = bundle,
            Selection = new TransferSelection
            {
                IncludeEnvironments = false,
                IncludeUsers = true,
                IncludeDataSources = true,
                IncludeJobs = false,
                IncludeJobGrants = false
            },
            ConflictPolicy = TransferConflictPolicy.SkipExisting
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
        TransferImportResultResponse? result = await importResp.Content.ReadFromJsonAsync<TransferImportResultResponse>(JsonOptions);
        Assert.NotNull(result);
        Assert.Contains("mysql_omit_source", result.DataSourcesNeedingPassword);

        using HttpClient anonTarget = targetFactory.CreateClient();
        HttpResponseMessage bobLogin = await anonTarget.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = "bob_omit",
            Password = bobPassword
        });
        Assert.Equal(HttpStatusCode.OK, bobLogin.StatusCode);
    }

    /// <summary>
    /// 验证向后兼容：旧版 v1 逐数据源加密包（无 EncryptedPayload，仅含 ProtectedPasswordEnvelope）仍可正常预检与导入。
    /// </summary>
    [Fact]
    public async Task LegacyV1PassphraseBundle_ShouldStillPreviewAndImport()
    {
        const string legacyPassphrase = "LegacyV1Passphrase!2026";
        const string legacyDbSecret = "LegacyDbPwd#88";

        using var targetFactory = new IsolatedTransferWebApplicationFactory();
        using HttpClient targetAdmin = await CreateAuthenticatedAdminClientAsync(targetFactory);

        var legacyBundle = new TransferBundle
        {
            FormatVersion = 1,
            SecretMode = TransferSecretMode.PassphraseEncrypted,
            EncryptedPayload = null,
            DataSources =
            [
                new TransferDataSourceItem
                {
                    Id = Guid.NewGuid(),
                    Name = "legacy_v1_ds",
                    Engine = DbEngine.SqlServer,
                    Host = "sql-legacy.local",
                    Port = 1433,
                    DatabaseName = "legacy_db",
                    Username = "sa",
                    ProtectedPasswordEnvelope = TransferPassphraseCrypto.Encrypt(legacyDbSecret, legacyPassphrase),
                    EnvironmentKey = "Dev"
                }
            ]
        };

        var selection = new TransferSelection
        {
            IncludeEnvironments = false,
            IncludeUsers = false,
            IncludeDataSources = true,
            IncludeJobs = false,
            IncludeJobGrants = false
        };

        HttpResponseMessage previewResp = await targetAdmin.PostAsJsonAsync("/api/transfer/preview", new TransferImportRequest
        {
            Bundle = legacyBundle,
            Selection = selection,
            Passphrase = legacyPassphrase
        });
        Assert.Equal(HttpStatusCode.OK, previewResp.StatusCode);
        TransferPreviewResponse? preview = await previewResp.Content.ReadFromJsonAsync<TransferPreviewResponse>(JsonOptions);
        Assert.NotNull(preview);
        Assert.True(preview.RequiresPassphrase);
        Assert.True(preview.CanImport);

        HttpResponseMessage importResp = await targetAdmin.PostAsJsonAsync("/api/transfer/import", new TransferImportRequest
        {
            Bundle = legacyBundle,
            Selection = selection,
            Passphrase = legacyPassphrase
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
        TransferImportResultResponse? result = await importResp.Content.ReadFromJsonAsync<TransferImportResultResponse>(JsonOptions);
        Assert.NotNull(result);
        Assert.Empty(result.DataSourcesNeedingPassword);

        List<DataSourceResponse>? dataSources = await targetAdmin.GetFromJsonAsync<List<DataSourceResponse>>("/api/datasources", JsonOptions);
        Assert.NotNull(dataSources);
        DataSourceResponse imported = Assert.Single(dataSources, d => d.Name == "legacy_v1_ds");
        Assert.True(imported.HasPassword);
    }

    private static async Task<HttpClient> CreateAuthenticatedAdminClientAsync(IsolatedTransferWebApplicationFactory factory)
    {
        HttpClient client = factory.CreateClient();
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = IsolatedTransferWebApplicationFactory.AdminUsername,
            Password = IsolatedTransferWebApplicationFactory.AdminPassword
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AuthLoginResponse? login = await resp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions);
        Assert.NotNull(login);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return client;
    }

    private sealed class IsolatedTransferWebApplicationFactory : WebApplicationFactory<Program>
    {
        public const string AdminUsername = "transfer_admin";
        public const string AdminPassword = "TransferAdmin!2026";

        private readonly string _tempDir = Path.Combine(
            Path.GetTempPath(),
            "etlkit-sync-tests",
            $"transfer-test-{Guid.NewGuid():N}");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_tempDir);
            string dbPath = Path.Combine(_tempDir, "transfer_synchronizer.db");
            string dpKeys = Path.Combine(_tempDir, "dp-keys");

            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={dbPath}");
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", dpKeys);
            builder.UseSetting("Auth:SeedAdminUsername", AdminUsername);
            builder.UseSetting("Auth:SeedAdminPassword", AdminPassword);
            builder.UseSetting("Auth:SeedAdminDisplayName", "系统管理员");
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
