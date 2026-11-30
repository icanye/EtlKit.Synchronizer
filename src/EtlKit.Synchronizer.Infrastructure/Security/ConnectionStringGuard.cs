using System.Collections.Frozen;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 连接字符串安全卫士：拒绝裸连接串注入，统一使用各官方驱动的 <c>*ConnectionStringBuilder</c> 与引擎白名单构造安全连接串。
/// </summary>
public sealed class ConnectionStringGuard : IConnectionStringGuard
{
    /// <summary>
    /// 扩展连接参数键名最大允许字符数：防止恶意超长键名触发无界栈分配（StackOverflowException DoS）。
    /// </summary>
    public const int MaxExtraParameterKeyLength = 128;

    /// <summary>
    /// 跨数据库高危连接参数黑名单（归一化去空格/下划线后比对）：
    /// 拦截宿主进程身份冒用（Integrated Security）、本地文件挂载/读取（AttachDBFilename / Passfile / SslKey / AllowLoadLocalInfile）与外部配置劫持（TNS_ADMIN / Wallet_Location）。
    /// </summary>
    private static readonly FrozenSet<string> BlockedNormalizedKeys = new[]
    {
        "integratedsecurity",
        "trustedconnection",
        "attachdbfilename",
        "initialfilename",
        "userinstance",
        "contextconnection",
        "passfile",
        "sslkey",
        "sslcert",
        "sslcertificate",
        "sslpassword",
        "rootcertificate",
        "tnsadmin",
        "walletlocation",
        "walletpassword",
        "tokenlocation",
        "proxyuserid",
        "proxypassword",
        "dbaprivilege",
        "allowloadlocalinfile",
        "allowloadlocalinfileinpath",
        "serverrsapublickeyfile",
        "certificatefile",
        "certificatepassword"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 禁止在 <see cref="DriverProfileOptions.ExtraSafeParameters"/> 中覆盖的基础寻址与凭据键，防止绕过结构化字段审计。
    /// </summary>
    private static readonly FrozenSet<string> ReservedCoreNormalizedKeys = new[]
    {
        "datasource",
        "server",
        "host",
        "addr",
        "address",
        "networkaddress",
        "port",
        "database",
        "initialcatalog",
        "userid",
        "uid",
        "user",
        "username",
        "password",
        "pwd",
        "persistsecurityinfo"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SqlServerAllowlist = new[]
    {
        "ApplicationIntent",
        "MultiSubnetFailover",
        "Max Pool Size",
        "Min Pool Size",
        "Pooling",
        "Packet Size",
        "Load Balance Timeout",
        "ConnectRetryCount",
        "ConnectRetryInterval"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> MySqlAndDorisAllowlist = new[]
    {
        "CharSet",
        "CharacterSet",
        "Pooling",
        "MinimumPoolSize",
        "MaximumPoolSize",
        "ConnectionLifeTime",
        "ConnectionReset",
        "Keepalive",
        "ConvertZeroDateTime",
        "AllowZeroDateTime",
        "TreatTinyAsBoolean",
        "GuidFormat",
        "Pipelining",
        "UseCompression"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> PostgresAllowlist = new[]
    {
        "ApplicationName",
        "Pooling",
        "MinPoolSize",
        "MaxPoolSize",
        "ConnectionIdleLifetime",
        "ConnectionLifetime",
        "KeepAlive",
        "TcpKeepAlive",
        "Timezone",
        "SearchPath",
        "ClientEncoding",
        "IncludeErrorDetail",
        "MaxAutoPrepare",
        "AutoPrepareMinUsages",
        "ReadBufferSize",
        "WriteBufferSize",
        "NoResetOnClose",
        "ServerCompatibilityMode"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> OracleAllowlist = new[]
    {
        "Pooling",
        "Min Pool Size",
        "Max Pool Size",
        "Incr Pool Size",
        "Decr Pool Size",
        "Connection Lifetime",
        "Statement Cache Size",
        "Self Tuning",
        "Validate Connection",
        "Load Balancing",
        "HA Events",
        "Application Continuity"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 基于已解析且完成环境变量插值的 <see cref="ResolvedConnectionContext"/> 构造安全的 ADO.NET 连接串。
    /// </summary>
    /// <param name="ctx">已插值并解密的内存态连接上下文。</param>
    /// <returns>由官方驱动构造器生成的安全连接串。</returns>
    public string BuildSafeConnectionString(ResolvedConnectionContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        // HTTP/REST API 引擎不构造 ADO.NET 连接串，改为执行 BaseUrl / SSRF 与请求头 CRLF 安全校验
        if (ctx.Engine == DbEngine.HttpApi)
        {
            return ValidateHttpApiConnection(ctx);
        }

        ValidateEndpointFields(ctx);
        ValidateExtraParameters(ctx.Engine, ctx.Options.ExtraSafeParameters);

        return ctx.Engine switch
        {
            DbEngine.SqlServer => BuildSqlServer(ctx),
            DbEngine.MySql => BuildMySqlOrDoris(ctx, isDoris: false),
            DbEngine.Doris => BuildMySqlOrDoris(ctx, isDoris: true),
            DbEngine.Postgres => BuildPostgres(ctx),
            DbEngine.Oracle => BuildOracle(ctx),
            _ => throw new ArgumentOutOfRangeException(nameof(ctx), ctx.Engine, "Unsupported database engine.")
        };
    }

    private static string ValidateHttpApiConnection(ResolvedConnectionContext ctx)
    {
        HttpApiDriverOptions apiOpts = ctx.Options.HttpApi ?? new HttpApiDriverOptions();
        string baseUrl = HttpApiUrlGuard.ResolveBaseUrlString(
            apiOpts.BaseUrl, ctx.Host, ctx.Port, ctx.Options.UseSsl);
        Uri validBase = HttpApiUrlGuard.ValidateAbsoluteUrl(baseUrl, "BaseUrl");

        foreach (var (hKey, hVal) in apiOpts.DefaultHeaders)
        {
            HttpApiUrlGuard.ValidateHeader(hKey, hVal);
        }

        HttpApiAuthOptions auth = apiOpts.PreSyncAuth ?? new HttpApiAuthOptions();
        foreach (var (hKey, hVal) in auth.Headers)
        {
            HttpApiUrlGuard.ValidateHeader(hKey, hVal);
        }

        if (auth.Mode == HttpApiAuthMode.PreSyncEndpoint)
        {
            _ = HttpApiUrlGuard.ValidateHttpMethod(auth.HttpMethod);
            if (string.IsNullOrWhiteSpace(auth.AuthUrl))
            {
                throw new ArgumentException("同步前认证模式（PreSyncEndpoint）必须配置 AuthUrl。", nameof(ctx));
            }

            if (!auth.AuthUrl.Contains("${", StringComparison.Ordinal))
            {
                _ = HttpApiUrlGuard.CombineAndValidate(validBase.ToString(), auth.AuthUrl);
            }
        }

        return validBase.ToString();
    }

    private static string BuildSqlServer(ResolvedConnectionContext ctx)
    {
        var builder = new SqlConnectionStringBuilder();
        ApplyExtraParameters(builder, ctx.Options.ExtraSafeParameters);

        // 先应用扩展参数再强制覆盖核心身份与安全位，杜绝任何参数别名篡改 SQL 认证模式。
        builder.DataSource = $"{ctx.Host},{ctx.Port}";
        builder.InitialCatalog = ctx.DatabaseName;
        builder.UserID = ctx.Username;
        builder.Password = ctx.DecryptedPassword;
        builder.IntegratedSecurity = false;
        builder.PersistSecurityInfo = false;
        builder.ConnectTimeout = Math.Max(1, ctx.EffectiveConnectTimeoutSeconds);
        builder.CommandTimeout = Math.Max(1, ctx.EffectiveCommandTimeoutSeconds);
        builder.Encrypt = ctx.Options.UseSsl
            ? SqlConnectionEncryptOption.Mandatory
            : SqlConnectionEncryptOption.Optional;
        builder.TrustServerCertificate = ctx.Options.TrustServerCertificate;
        builder.ApplicationName = "EtlKit.Synchronizer";

        return builder.ConnectionString;
    }

    private static string BuildMySqlOrDoris(ResolvedConnectionContext ctx, bool isDoris)
    {
        var builder = new MySqlConnectionStringBuilder();
        ApplyExtraParameters(builder, ctx.Options.ExtraSafeParameters);

        builder.Server = ctx.Host;
        builder.Port = (uint)ctx.Port;
        builder.Database = ctx.DatabaseName;
        builder.UserID = ctx.Username;
        builder.Password = ctx.DecryptedPassword;
        builder.PersistSecurityInfo = false;
        builder.ConnectionTimeout = (uint)Math.Max(1, ctx.EffectiveConnectTimeoutSeconds);
        builder.DefaultCommandTimeout = (uint)Math.Max(1, ctx.EffectiveCommandTimeoutSeconds);
        builder.AllowUserVariables = true;
        builder.UseAffectedRows = true;
        builder.SslMode = ctx.Options.UseSsl
            ? (ctx.Options.TrustServerCertificate ? MySqlSslMode.Required : MySqlSslMode.VerifyFull)
            : MySqlSslMode.None;

        // 安全硬门控原因：恶意 MySQL 服务端可发送 0xFB LOCAL INFILE 数据包诱导客户端上传宿主机任意敏感文件（如 appsettings.json）。
        // 因此 Doris 一律禁用，MySQL 仅当管理员显式勾选 TrustedForLocalInfile = true 时才放行。
        builder.AllowLoadLocalInfile = !isDoris && ctx.Options.TrustedForLocalInfile;

        return builder.ConnectionString;
    }

    private static string BuildPostgres(ResolvedConnectionContext ctx)
    {
        var builder = new NpgsqlConnectionStringBuilder();
        ApplyExtraParameters(builder, ctx.Options.ExtraSafeParameters);

        builder.Host = ctx.Host;
        builder.Port = ctx.Port;
        builder.Database = ctx.DatabaseName;
        builder.Username = ctx.Username;
        builder.Password = ctx.DecryptedPassword;
        builder.PersistSecurityInfo = false;
        builder.Timeout = Math.Max(1, ctx.EffectiveConnectTimeoutSeconds);
        builder.CommandTimeout = Math.Max(1, ctx.EffectiveCommandTimeoutSeconds);
        builder.SslMode = ctx.Options.UseSsl
            ? (ctx.Options.TrustServerCertificate ? SslMode.Require : SslMode.VerifyFull)
            : SslMode.Disable;

        if (string.IsNullOrWhiteSpace(builder.ApplicationName))
        {
            builder.ApplicationName = "EtlKit.Synchronizer";
        }

        return builder.ConnectionString;
    }

    private static string BuildOracle(ResolvedConnectionContext ctx)
    {
        var builder = new OracleConnectionStringBuilder();
        ApplyExtraParameters(builder, ctx.Options.ExtraSafeParameters);

        // 采用 Easy Connect Plus / Easy Connect 语法构造 DataSource，避免引入外部 tnsnames.ora 文件解析风险。
        string protocolPrefix = ctx.Options.UseSsl ? "tcps://" : "//";
        builder.DataSource = $"{protocolPrefix}{ctx.Host}:{ctx.Port}/{ctx.DatabaseName}";
        builder.UserID = ctx.Username;
        builder.Password = ctx.DecryptedPassword;
        builder.PersistSecurityInfo = false;
        builder.ConnectionTimeout = Math.Max(1, ctx.EffectiveConnectTimeoutSeconds);

        return builder.ConnectionString;
    }

    private static void ValidateEndpointFields(ResolvedConnectionContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.Host))
        {
            throw new ArgumentException("Database Host must not be empty.", nameof(ctx));
        }

        if (ContainsUnsafeEndpointCharacters(ctx.Host, forbidParenthesesAndEquals: true) || ctx.Host.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"Database Host '{ctx.Host}' contains disallowed control or delimiter characters.", nameof(ctx));
        }

        if (ctx.Port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(ctx), ctx.Port, "Database Port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(ctx.DatabaseName))
        {
            throw new ArgumentException("DatabaseName must not be empty.", nameof(ctx));
        }

        bool isOracle = ctx.Engine == DbEngine.Oracle;
        if (ContainsUnsafeEndpointCharacters(ctx.DatabaseName, forbidParenthesesAndEquals: isOracle))
        {
            throw new ArgumentException($"DatabaseName '{ctx.DatabaseName}' contains disallowed delimiter characters.", nameof(ctx));
        }

        if (string.IsNullOrWhiteSpace(ctx.Username) || ContainsUnsafeEndpointCharacters(ctx.Username, forbidParenthesesAndEquals: false))
        {
            throw new ArgumentException("Database Username is empty or contains disallowed delimiter characters.", nameof(ctx));
        }
    }

    private static void ValidateExtraParameters(DbEngine engine, IDictionary<string, string>? extraParameters)
    {
        if (extraParameters is null || extraParameters.Count == 0)
        {
            return;
        }

        FrozenSet<string> allowlist = engine switch
        {
            DbEngine.SqlServer => SqlServerAllowlist,
            DbEngine.MySql or DbEngine.Doris => MySqlAndDorisAllowlist,
            DbEngine.Postgres => PostgresAllowlist,
            DbEngine.Oracle => OracleAllowlist,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unsupported database engine.")
        };

        foreach (var (rawKey, rawValue) in extraParameters)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                throw new ArgumentException("ExtraSafeParameters must not contain blank keys.");
            }

            if (rawKey.Length > MaxExtraParameterKeyLength)
            {
                throw new ArgumentException(
                    $"Connection option key length ({rawKey.Length}) exceeds the maximum allowed limit of {MaxExtraParameterKeyLength} characters.");
            }

            string normalized = NormalizeKey(rawKey);
            if (BlockedNormalizedKeys.Contains(normalized))
            {
                throw new ArgumentException(
                    $"High-risk connection option '{rawKey}' is strictly forbidden by security policy.");
            }

            if (ReservedCoreNormalizedKeys.Contains(normalized))
            {
                throw new ArgumentException(
                    $"Core endpoint/credential option '{rawKey}' cannot be overridden via ExtraSafeParameters.");
            }

            if (!allowlist.Contains(rawKey.Trim()))
            {
                throw new ArgumentException(
                    $"Connection option '{rawKey}' is not on the allowlist for database engine '{engine}'.");
            }

            if (rawValue is not null && ContainsUnsafeValueCharacters(rawValue))
            {
                throw new ArgumentException(
                    $"Value for connection option '{rawKey}' contains forbidden semicolon or control characters.");
            }
        }
    }

    private static void ApplyExtraParameters(System.Data.Common.DbConnectionStringBuilder builder, IDictionary<string, string> extra)
    {
        foreach (var (key, value) in extra)
        {
            builder[key.Trim()] = value;
        }
    }

    private static string NormalizeKey(string key)
    {
        // 安全防线原因：仅对不超过 128 字符的短键使用 stackalloc，超长输入自动回退堆分配，杜绝不可捕获的 StackOverflowException。
        Span<char> buffer = key.Length <= MaxExtraParameterKeyLength
            ? stackalloc char[key.Length]
            : new char[key.Length];
        int pos = 0;
        foreach (char c in key)
        {
            if (c is not (' ' or '_' or '-'))
            {
                buffer[pos++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buffer[..pos]);
    }

    private static bool ContainsUnsafeEndpointCharacters(string value, bool forbidParenthesesAndEquals)
    {
        foreach (char c in value)
        {
            if (c is ';' or '\0' or '\r' or '\n' or '\'' or '"')
            {
                return true;
            }

            if (forbidParenthesesAndEquals && c is '(' or ')' or '=')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsUnsafeValueCharacters(string value) =>
        value.AsSpan().IndexOfAny(";\0\r\n") >= 0;
}
