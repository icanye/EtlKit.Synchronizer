using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 单元测试套件：验证环境占位符插值、凭据加密与脱敏、以及连接串白名单安全卫士。
/// </summary>
public sealed class SecurityAndConfigTests
{
    private readonly IEnvironmentInterpolator _interpolator = new EnvironmentInterpolator();
    private readonly ICredentialProtector _protector;

    public SecurityAndConfigTests()
    {
        var services = new ServiceCollection();
        services.AddDataProtection();
        using var sp = services.BuildServiceProvider();
        _protector = new DataProtectionCredentialProtector(sp.GetRequiredService<IDataProtectionProvider>());
    }

    /// <summary>
    /// 测试环境占位符正常替换与复合变量解析。
    /// </summary>
    [Fact]
    public void EnvironmentInterpolator_ShouldReplacePlaceholders_WhenVariablesExist()
    {
        var env = new EnvironmentProfile
        {
            Key = "Dev",
            Variables = new Dictionary<string, string>
            {
                ["DB_HOST"] = "192.168.1.100",
                ["DB_PORT"] = "1433",
                ["APP_ENV"] = "development"
            }
        };

        string? template = "Server=${DB_HOST}:${DB_PORT};Env=${APP_ENV};Fixed=123";
        string? resolved = _interpolator.Interpolate(template, env);

        Assert.Equal("Server=192.168.1.100:1433;Env=development;Fixed=123", resolved);
    }

    /// <summary>
    /// 测试环境占位符在缺失变量时抛出明确异常。
    /// </summary>
    [Fact]
    public void EnvironmentInterpolator_ShouldThrow_WhenVariableMissing()
    {
        var env = new EnvironmentProfile
        {
            Key = "Prod",
            Variables = new Dictionary<string, string> { ["EXISTING"] = "val" }
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            _interpolator.Interpolate("Host=${MISSING_VAR}", env));

        Assert.Contains("Missing required environment variable", ex.Message);
        Assert.Contains("${MISSING_VAR}", ex.Message);
    }

    /// <summary>
    /// 测试未闭合占位符（如 ${UNCLOSED）抛出异常。
    /// </summary>
    [Fact]
    public void EnvironmentInterpolator_ShouldThrow_WhenPlaceholderUnclosed()
    {
        var env = new EnvironmentProfile { Key = "Dev" };
        var ex = Assert.Throws<InvalidOperationException>(() =>
            _interpolator.Interpolate("Prefix_${UNCLOSED_NAME", env));

        Assert.Contains("Unclosed environment variable placeholder", ex.Message);
    }

    /// <summary>
    /// 测试凭据加密、解密与脱敏掩码，以及安全连接标识不会输出明文密码。
    /// </summary>
    [Fact]
    public void CredentialProtector_AndContextToString_ShouldNeverLeakPlaintext()
    {
        const string rawSecret = "P@ssw0rd!123";
        string encrypted = _protector.Protect(rawSecret);

        Assert.NotEmpty(encrypted);
        Assert.NotEqual(rawSecret, encrypted);

        string decrypted = _protector.Unprotect(encrypted);
        Assert.Equal(rawSecret, decrypted);

        string mask = _protector.Mask(encrypted);
        Assert.Equal("******", mask);

        var ctx = new ResolvedConnectionContext
        {
            DataSourceName = "TestSqlServer",
            Engine = DbEngine.SqlServer,
            Host = "10.0.0.1",
            Port = 1433,
            DatabaseName = "master",
            Username = "sa",
            DecryptedPassword = rawSecret
        };

        string summary = ctx.ToString();
        Assert.DoesNotContain(rawSecret, summary);
        Assert.Contains("TestSqlServer", summary);
        Assert.Contains("SqlServer://sa@10.0.0.1:1433/master", summary);
    }

    /// <summary>
    /// 测试连接串卫士对五种数据库构建安全标准连接串。
    /// </summary>
    [Theory]
    [InlineData(DbEngine.SqlServer, 1433)]
    [InlineData(DbEngine.MySql, 3306)]
    [InlineData(DbEngine.Doris, 9030)]
    [InlineData(DbEngine.Postgres, 5432)]
    [InlineData(DbEngine.Oracle, 1521)]
    public void ConnectionStringGuard_ShouldBuildValidConnectionString_ForAllEngines(DbEngine engine, int port)
    {
        var guard = new ConnectionStringGuard();
        var ctx = new ResolvedConnectionContext
        {
            Engine = engine,
            Host = "127.0.0.1",
            Port = port,
            DatabaseName = "testdb",
            Username = "user1",
            DecryptedPassword = "secretPassword"
        };

        string connStr = guard.BuildSafeConnectionString(ctx);

        Assert.NotEmpty(connStr);
        Assert.Contains("127.0.0.1", connStr);
        Assert.Contains("user1", connStr);
    }

    /// <summary>
    /// 测试连接串卫士严格拦截高危参数（如 Integrated Security, Passfile, TNS_ADMIN 等）。
    /// </summary>
    [Theory]
    [InlineData(DbEngine.SqlServer, "Integrated Security", "true")]
    [InlineData(DbEngine.SqlServer, "AttachDBFilename", "C:\\db.mdf")]
    [InlineData(DbEngine.Postgres, "Passfile", "/etc/pgpass")]
    [InlineData(DbEngine.Postgres, "SslKey", "/etc/ssl.key")]
    [InlineData(DbEngine.Oracle, "TNS_ADMIN", "/etc/tns")]
    [InlineData(DbEngine.Oracle, "Wallet_Location", "/etc/wallet")]
    [InlineData(DbEngine.MySql, "AllowLoadLocalInfile", "true")]
    public void ConnectionStringGuard_ShouldReject_BlockedParameters(DbEngine engine, string key, string value)
    {
        var guard = new ConnectionStringGuard();
        var ctx = new ResolvedConnectionContext
        {
            Engine = engine,
            Host = "127.0.0.1",
            Port = 1433,
            DatabaseName = "testdb",
            Username = "user1",
            DecryptedPassword = "secretPassword",
            Options = new DriverProfileOptions
            {
                ExtraSafeParameters = new Dictionary<string, string> { [key] = value }
            }
        };

        var ex = Assert.Throws<ArgumentException>(() => guard.BuildSafeConnectionString(ctx));
        Assert.Contains("strictly forbidden", ex.Message);
    }

    /// <summary>
    /// 测试 MySQL AllowLoadLocalInfile 严格受 TrustedForLocalInfile 门控控制，且 Doris 始终强制禁用。
    /// </summary>
    [Fact]
    public void ConnectionStringGuard_ShouldGate_MySqlAllowLoadLocalInfile()
    {
        var guard = new ConnectionStringGuard();
        var untrustedCtx = new ResolvedConnectionContext
        {
            Engine = DbEngine.MySql,
            Host = "127.0.0.1",
            Port = 3306,
            DatabaseName = "testdb",
            Username = "root",
            DecryptedPassword = "pwd",
            Options = new DriverProfileOptions { TrustedForLocalInfile = false }
        };

        // MySqlConnectionStringBuilder 默认值（false）不会显式序列化到连接串文本中，必须反解析强类型属性断言
        string untrustedConn = guard.BuildSafeConnectionString(untrustedCtx);
        var untrustedParsed = new MySqlConnectionStringBuilder(untrustedConn);
        Assert.False(untrustedParsed.AllowLoadLocalInfile);

        var trustedCtx = new ResolvedConnectionContext
        {
            Engine = DbEngine.MySql,
            Host = "127.0.0.1",
            Port = 3306,
            DatabaseName = "testdb",
            Username = "root",
            DecryptedPassword = "pwd",
            Options = new DriverProfileOptions { TrustedForLocalInfile = true }
        };

        string trustedConn = guard.BuildSafeConnectionString(trustedCtx);
        var trustedParsed = new MySqlConnectionStringBuilder(trustedConn);
        Assert.True(trustedParsed.AllowLoadLocalInfile);

        // Doris 即使误传 TrustedForLocalInfile = true 也必须强制关闭 AllowLoadLocalInfile
        var dorisCtx = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = "127.0.0.1",
            Port = 9030,
            DatabaseName = "dorisdb",
            Username = "root",
            DecryptedPassword = "pwd",
            Options = new DriverProfileOptions { TrustedForLocalInfile = true }
        };

        string dorisConn = guard.BuildSafeConnectionString(dorisCtx);
        var dorisParsed = new MySqlConnectionStringBuilder(dorisConn);
        Assert.False(dorisParsed.AllowLoadLocalInfile);
    }
}
