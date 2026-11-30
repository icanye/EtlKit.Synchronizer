using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 平台元数据库引导配置持久化模型（落盘至 <c>App_Data/bootstrap.json</c>）。
/// 严禁持久化裸连接字符串或明文密码；密码字段仅以 <c>IDataProtectionProvider</c> 密文形式存储。
/// </summary>
public sealed class MetadataDatabaseConfig
{
    /// <summary>
    /// 默认 SQLite 元数据库文件相对路径。
    /// </summary>
    public const string DefaultSqliteFilePath = "App_Data/synchronizer.db";

    /// <summary>
    /// 元数据库引擎类型（默认 <see cref="MetadataDbProvider.Sqlite"/>）。
    /// </summary>
    public MetadataDbProvider Provider { get; set; } = MetadataDbProvider.Sqlite;

    /// <summary>
    /// SQLite 文件路径（仅 <see cref="MetadataDbProvider.Sqlite"/> 生效，默认 <c>App_Data/synchronizer.db</c>）。
    /// </summary>
    public string? SqliteFilePath { get; set; } = DefaultSqliteFilePath;

    /// <summary>
    /// 外置关系型元数据库主机名或 IP 地址（PostgreSQL / MySQL / SQL Server / Oracle 必填）。
    /// </summary>
    public string? Host { get; set; }

    /// <summary>
    /// 外置关系型元数据库端口（为空或 0 时按引擎自动回退至 5432 / 3306 / 1433 / 1521）。
    /// </summary>
    public int? Port { get; set; }

    /// <summary>
    /// 外置元数据库名称或 Oracle Service Name。
    /// </summary>
    public string? DatabaseName { get; set; }

    /// <summary>
    /// 外置元数据库登录用户名。
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// 经 <c>ICredentialProtector</c> 加密后的数据库密码密文（绝不明文持久化）。
    /// </summary>
    public string? EncryptedPassword { get; set; }

    /// <summary>
    /// 是否强制启用 TLS/SSL 加密连接。
    /// </summary>
    public bool UseSsl { get; set; }

    /// <summary>
    /// 启用加密连接时是否信任服务端自签名证书（默认 <see langword="true"/>）。
    /// </summary>
    public bool TrustServerCertificate { get; set; } = true;

    /// <summary>
    /// 元数据库配置写入时间（UTC）。
    /// </summary>
    public DateTime ConfiguredAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 获取当前引擎对应的有效端口号（当 <see cref="Port"/> 为空或 0 时返回标准默认端口）。
    /// </summary>
    /// <returns>外置库返回对应默认或显式端口；SQLite 返回 0。</returns>
    public int GetEffectivePort() => Port is > 0 ? Port.Value : GetDefaultPort(Provider);

    /// <summary>
    /// 返回指定元数据库引擎的标准默认端口。
    /// </summary>
    /// <param name="provider">元数据库引擎类型。</param>
    /// <returns>标准端口号（SQLite 返回 0）。</returns>
    public static int GetDefaultPort(MetadataDbProvider provider) => provider switch
    {
        MetadataDbProvider.Sqlite => 0,
        MetadataDbProvider.Postgres => 5432,
        MetadataDbProvider.MySql => 3306,
        MetadataDbProvider.SqlServer => 1433,
        MetadataDbProvider.Oracle => 1521,
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported metadata database provider.")
    };
}
