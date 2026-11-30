using System.Data.Common;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 平台元数据库多引擎安全连接串构造器与 EF Core 9 <see cref="DbContextOptions{TContext}"/> 工厂。
/// 严禁接受裸连接字符串，统一通过各官方驱动的强类型 <c>*ConnectionStringBuilder</c> 生成安全连接串，
/// 并在五库间提供统一的约束冲突错误分类器（映射 HTTP <c>409 Conflict</c>）。
/// </summary>
public static class MetadataConnectionStringBuilder
{
    /// <summary>
    /// Pomelo MySQL 默认服务端版本声明（避免启动期调用 <c>ServerVersion.AutoDetect</c> 强连网络导致无库崩溃）。
    /// </summary>
    public static readonly MySqlServerVersion DefaultMySqlServerVersion = new(new Version(8, 0, 36));

    /// <summary>
    /// 校验元数据库结构化配置合法性：拦截路径穿越、裸连接串注入字符（如分号/等号）、非法端口与缺失必填字段。
    /// </summary>
    /// <param name="config">待校验的元数据库结构化配置。</param>
    /// <returns>校验失败原因；合法时返回 <see langword="null"/>。</returns>
    public static string? ValidateConfig(MetadataDatabaseConfig? config)
    {
        if (config is null)
        {
            return "元数据库配置不能为空。";
        }

        if (!Enum.IsDefined(config.Provider))
        {
            return $"不支持的元数据库引擎类型 '{config.Provider}'。";
        }

        if (config.Provider == MetadataDbProvider.Sqlite)
        {
            return ValidateSqliteFilePath(config.SqliteFilePath);
        }

        if (string.IsNullOrWhiteSpace(config.Host))
        {
            return $"{config.Provider} 元数据库主机地址（Host）不能为空。";
        }

        string host = config.Host.Trim();
        if (host.Length > 256 || host.Any(char.IsWhiteSpace) || ContainsUnsafeDelimiter(host, forbidEqualsAndParens: true))
        {
            return "元数据库主机地址（Host）包含非法空白、连接串分隔符或控制字符。";
        }

        if (config.Port.HasValue && config.Port.Value is < 0 or > 65535)
        {
            return "元数据库端口必须为 0（使用引擎默认端口）或介于 1 到 65535 之间。";
        }

        if (string.IsNullOrWhiteSpace(config.DatabaseName))
        {
            return $"{config.Provider} 元数据库名称（DatabaseName / Service Name）不能为空。";
        }

        string databaseName = config.DatabaseName.Trim();
        bool isOracle = config.Provider == MetadataDbProvider.Oracle;
        if (databaseName.Length > 256 || ContainsUnsafeDelimiter(databaseName, forbidEqualsAndParens: isOracle))
        {
            return "元数据库名称（DatabaseName）包含非法分隔符或控制字符。";
        }

        if (string.IsNullOrWhiteSpace(config.Username))
        {
            return $"{config.Provider} 元数据库登录用户名（Username）不能为空。";
        }

        string username = config.Username.Trim();
        if (username.Length > 128 || ContainsUnsafeDelimiter(username, forbidEqualsAndParens: false))
        {
            return "元数据库登录用户名（Username）包含非法分隔符或控制字符。";
        }

        // 防止通过数据库名或用户名传入裸连接串片段（如 "Server=a;Integrated Security=true"）。
        if (databaseName.Contains('=', StringComparison.Ordinal) || username.Contains('=', StringComparison.Ordinal))
        {
            return "元数据库配置仅接受结构化连接字段，严禁传入裸连接字符串。";
        }

        return null;
    }

    /// <summary>
    /// 基于结构化 <see cref="MetadataDatabaseConfig"/> 与内存态明文密码，使用官方强类型构造器生成安全连接字符串。
    /// </summary>
    /// <param name="config">元数据库结构化配置。</param>
    /// <param name="decryptedPassword">内存态明文密码（SQLite 可为空）。</param>
    /// <param name="connectTimeoutSeconds">连接握手超时时间（秒，默认 15 秒）。</param>
    /// <returns>经过安全护栏约束的官方驱动连接字符串。</returns>
    public static string BuildSafeConnectionString(
        MetadataDatabaseConfig config,
        string? decryptedPassword,
        int connectTimeoutSeconds = 15)
    {
        ArgumentNullException.ThrowIfNull(config);

        string? validationError = ValidateConfig(config);
        if (validationError is not null)
        {
            throw new ArgumentException(validationError, nameof(config));
        }

        int safeTimeout = Math.Clamp(connectTimeoutSeconds, 1, 300);

        return config.Provider switch
        {
            MetadataDbProvider.Sqlite => BuildSqliteConnectionString(config),
            MetadataDbProvider.Postgres => BuildPostgresConnectionString(config, decryptedPassword, safeTimeout),
            MetadataDbProvider.MySql => BuildMySqlConnectionString(config, decryptedPassword, safeTimeout),
            MetadataDbProvider.SqlServer => BuildSqlServerConnectionString(config, decryptedPassword, safeTimeout),
            MetadataDbProvider.Oracle => BuildOracleConnectionString(config, decryptedPassword, safeTimeout),
            _ => throw new ArgumentOutOfRangeException(nameof(config), config.Provider, "Unsupported metadata database provider.")
        };
    }

    /// <summary>
    /// 基于结构化 <see cref="MetadataDatabaseConfig"/> 构造对应引擎的 EF Core 9 <see cref="DbContextOptions{TContext}"/>。
    /// </summary>
    /// <param name="config">元数据库结构化配置。</param>
    /// <param name="decryptedPassword">内存态明文密码。</param>
    /// <param name="sqliteInterceptor">SQLite 连接级 PRAGMA 拦截器（仅 SQLite 引擎挂载）。</param>
    /// <param name="connectTimeoutSeconds">连接握手超时时间（秒）。</param>
    /// <returns>可安全供多线程共享的不可变 <see cref="DbContextOptions{SynchronizerDbContext}"/>。</returns>
    public static DbContextOptions<SynchronizerDbContext> BuildDbContextOptions(
        MetadataDatabaseConfig config,
        string? decryptedPassword,
        SqlitePragmaConnectionInterceptor sqliteInterceptor,
        int connectTimeoutSeconds = 15)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(sqliteInterceptor);

        string connectionString = BuildSafeConnectionString(config, decryptedPassword, connectTimeoutSeconds);
        return BuildDbContextOptionsForConnectionString(config.Provider, connectionString, sqliteInterceptor);
    }

    /// <summary>
    /// 基于指定引擎与连接串构造 EF Core 9 <see cref="DbContextOptions{SynchronizerDbContext}"/>
    /// （供运维环境变量覆盖或既有测试隔离 SQLite 配置复用）。
    /// </summary>
    /// <param name="provider">元数据库引擎类型。</param>
    /// <param name="connectionString">目标数据库连接字符串。</param>
    /// <param name="sqliteInterceptor">SQLite 连接级 PRAGMA 拦截器。</param>
    /// <returns>构造完成的 <see cref="DbContextOptions{SynchronizerDbContext}"/>。</returns>
    public static DbContextOptions<SynchronizerDbContext> BuildDbContextOptionsForConnectionString(
        MetadataDbProvider provider,
        string connectionString,
        SqlitePragmaConnectionInterceptor sqliteInterceptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(sqliteInterceptor);

        var optionsBuilder = new DbContextOptionsBuilder<SynchronizerDbContext>();

        switch (provider)
        {
            case MetadataDbProvider.Sqlite:
                EnsureSqliteDirectoryExists(connectionString);
                optionsBuilder
                    .UseSqlite(connectionString)
                    .AddInterceptors(sqliteInterceptor);
                break;

            case MetadataDbProvider.Postgres:
                optionsBuilder.UseNpgsql(connectionString);
                break;

            case MetadataDbProvider.MySql:
                // 显式指定兼容版本避免 Pomelo 在启动期执行 AutoDetect 强连网络，从而保证无库/离线模型构建与热切换稳定。
                optionsBuilder.UseMySql(connectionString, DefaultMySqlServerVersion);
                break;

            case MetadataDbProvider.SqlServer:
                optionsBuilder.UseSqlServer(connectionString);
                break;

            case MetadataDbProvider.Oracle:
                optionsBuilder.UseOracle(connectionString);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported metadata database provider.");
        }

        return optionsBuilder.Options;
    }

    /// <summary>
    /// 确保 SQLite 连接串指向的本地文件父目录存在（内存模式自动跳过）。
    /// </summary>
    /// <param name="connectionString">SQLite 连接字符串。</param>
    public static void EnsureSqliteDirectoryExists(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.Memory ||
            string.IsNullOrWhiteSpace(builder.DataSource) ||
            string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(builder.DataSource));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// 判断 <see cref="DbUpdateException"/> 是否源于五种元数据库的唯一键或外键约束冲突，
    /// 供全局异常中间件统一映射为 RFC 9457 <c>409 Conflict</c>。
    /// </summary>
    /// <param name="exception">EF Core 持久化异常。</param>
    /// <returns>若底层异常为唯一键或外键约束冲突则返回 <see langword="true"/>。</returns>
    public static bool IsConstraintConflict(DbUpdateException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        Exception? current = exception.InnerException;
        while (current is not null)
        {
            switch (current)
            {
                // SQLite: 19 = SQLITE_CONSTRAINT (含 UNIQUE / FOREIGN KEY / PRIMARY KEY)
                case SqliteException { SqliteErrorCode: 19 }:
                    return true;

                // PostgreSQL: 23505 = unique_violation, 23503 = foreign_key_violation
                case PostgresException { SqlState: "23505" or "23503" }:
                    return true;

                // MySQL: 1062 = ER_DUP_ENTRY, 1451 = ER_ROW_IS_REFERENCED_2, 1452 = ER_NO_REFERENCED_ROW_2
                case MySqlException { Number: 1062 or 1451 or 1452 }:
                    return true;

                // SQL Server: 2601 = 唯一索引重复, 2627 = 主键/唯一约束重复, 547 = 外键约束冲突
                case SqlException { Number: 2601 or 2627 or 547 }:
                    return true;

                // Oracle: ORA-00001 (唯一约束), ORA-02291 (父键不存在), ORA-02292 (存在子记录)
                case OracleException { Number: 1 or 2291 or 2292 }:
                    return true;

                case DbException dbEx when ContainsOracleConstraintCode(dbEx.Message):
                    return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    private static string? ValidateSqliteFilePath(string? rawPath)
    {
        string effectivePath = string.IsNullOrWhiteSpace(rawPath)
            ? MetadataDatabaseConfig.DefaultSqliteFilePath
            : rawPath.Trim();

        if (effectivePath.Length > 512)
        {
            return "SQLite 文件路径长度不能超过 512 个字符。";
        }

        if (string.Equals(effectivePath, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return "持久化引导配置不允许使用内存 SQLite（:memory:），请提供可持久化的文件路径。";
        }

        // 严格拒绝连接串注入分隔符与控制字符，防止绕过结构化字段注入裸 SQLite 连接串参数。
        if (ContainsUnsafeDelimiter(effectivePath, forbidEqualsAndParens: false) ||
            effectivePath.Contains('=', StringComparison.Ordinal))
        {
            return "SQLite 文件路径包含非法连接串分隔符（如 ; = 引号或控制字符）。";
        }

        if (effectivePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return "SQLite 文件路径包含操作系统不支持的非法路径字符。";
        }

        // 拦截路径穿越（例如 ../ 或 ..\），避免写入宿主机敏感系统目录。
        string[] segments = effectivePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            return "SQLite 文件路径禁止包含路径穿越段（..）。";
        }

        return null;
    }

    private static string BuildSqliteConnectionString(MetadataDatabaseConfig config)
    {
        string filePath = string.IsNullOrWhiteSpace(config.SqliteFilePath)
            ? MetadataDatabaseConfig.DefaultSqliteFilePath
            : config.SqliteFilePath.Trim();

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };
        return builder.ConnectionString;
    }

    private static string BuildPostgresConnectionString(
        MetadataDatabaseConfig config,
        string? decryptedPassword,
        int connectTimeoutSeconds)
    {
        // 仅使用官方 NpgsqlConnectionStringBuilder 赋值白名单基础字段，天然隔离 Passfile / SslKey / SslCert 等高危键。
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = config.Host!.Trim(),
            Port = config.GetEffectivePort(),
            Database = config.DatabaseName!.Trim(),
            Username = config.Username!.Trim(),
            Password = decryptedPassword ?? string.Empty,
            PersistSecurityInfo = false,
            Timeout = connectTimeoutSeconds,
            CommandTimeout = 60,
            SslMode = config.UseSsl
                ? (config.TrustServerCertificate ? SslMode.Require : SslMode.VerifyFull)
                : SslMode.Disable,
            ApplicationName = "EtlKit.Synchronizer.Metadata"
        };
        return builder.ConnectionString;
    }

    private static string BuildMySqlConnectionString(
        MetadataDatabaseConfig config,
        string? decryptedPassword,
        int connectTimeoutSeconds)
    {
        // 元数据库场景绝不需要本地文件导入，强制关闭 AllowLoadLocalInfile 封堵 0xFB 本地文件读取攻击面。
        var builder = new MySqlConnectionStringBuilder
        {
            Server = config.Host!.Trim(),
            Port = (uint)config.GetEffectivePort(),
            Database = config.DatabaseName!.Trim(),
            UserID = config.Username!.Trim(),
            Password = decryptedPassword ?? string.Empty,
            PersistSecurityInfo = false,
            ConnectionTimeout = (uint)connectTimeoutSeconds,
            DefaultCommandTimeout = 60,
            AllowLoadLocalInfile = false,
            SslMode = config.UseSsl
                ? (config.TrustServerCertificate ? MySqlSslMode.Required : MySqlSslMode.VerifyFull)
                : MySqlSslMode.None
        };
        return builder.ConnectionString;
    }

    private static string BuildSqlServerConnectionString(
        MetadataDatabaseConfig config,
        string? decryptedPassword,
        int connectTimeoutSeconds)
    {
        // 强制禁用 IntegratedSecurity，避免冒用宿主 Windows/Kerberos 进程身份或触发 AttachDBFilename 本地文件挂载。
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{config.Host!.Trim()},{config.GetEffectivePort()}",
            InitialCatalog = config.DatabaseName!.Trim(),
            UserID = config.Username!.Trim(),
            Password = decryptedPassword ?? string.Empty,
            IntegratedSecurity = false,
            PersistSecurityInfo = false,
            ConnectTimeout = connectTimeoutSeconds,
            CommandTimeout = 60,
            Encrypt = config.UseSsl
                ? SqlConnectionEncryptOption.Mandatory
                : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = config.TrustServerCertificate,
            ApplicationName = "EtlKit.Synchronizer.Metadata"
        };
        return builder.ConnectionString;
    }

    private static string BuildOracleConnectionString(
        MetadataDatabaseConfig config,
        string? decryptedPassword,
        int connectTimeoutSeconds)
    {
        // 统一使用 Easy Connect 语法构造 DataSource，彻底杜绝 TNS_ADMIN / Wallet_Location 等外部本地文件劫持风险。
        string protocolPrefix = config.UseSsl ? "tcps://" : "//";
        var builder = new OracleConnectionStringBuilder
        {
            DataSource = $"{protocolPrefix}{config.Host!.Trim()}:{config.GetEffectivePort()}/{config.DatabaseName!.Trim()}",
            UserID = config.Username!.Trim(),
            Password = decryptedPassword ?? string.Empty,
            PersistSecurityInfo = false,
            ConnectionTimeout = connectTimeoutSeconds
        };
        return builder.ConnectionString;
    }

    private static bool ContainsUnsafeDelimiter(string value, bool forbidEqualsAndParens)
    {
        foreach (char c in value)
        {
            if (c is ';' or '\0' or '\r' or '\n' or '\'' or '"')
            {
                return true;
            }

            if (forbidEqualsAndParens && c is '(' or ')' or '=')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsOracleConstraintCode(string? message) =>
        !string.IsNullOrEmpty(message) &&
        (message.Contains("ORA-00001", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("ORA-02291", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("ORA-02292", StringComparison.OrdinalIgnoreCase));
}
