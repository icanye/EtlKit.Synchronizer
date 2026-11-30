using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 持久化的源端或目标端数据源连接档案与驱动调优选项。
/// 系统严禁接收或存储裸 ADO.NET 连接字符串，所有连接串统一由 <c>IConnectionStringGuard</c> 按白名单安全构造。
/// </summary>
public sealed class DataSourceProfile
{
    /// <summary>数据源配置的唯一主键标识。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>数据源的人类可读显示名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>所属数据库或接口数据源引擎类型。</summary>
    public DbEngine Engine { get; set; }

    /// <summary>数据库服务器主机名或 IP 地址，或 HTTP API 基础地址（支持 <c>${VAR}</c> 环境变量插值）。</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>协议 TCP 端口（配置为 <c>0</c> 时通过 <see cref="EffectivePort"/> 自动回退至对应引擎标准端口）。</summary>
    public int Port { get; set; }

    /// <summary>数据库/Catalog 名称，或 Oracle Service Name（HTTP API 引擎下可留空；支持 <c>${VAR}</c> 环境变量插值）。</summary>
    public string DatabaseName { get; set; } = string.Empty;

    /// <summary>可选默认 Schema（如 <c>dbo</c>、<c>public</c> 或 Oracle 属主名，支持 <c>${VAR}</c> 插值）。</summary>
    public string? DefaultSchema { get; set; }

    /// <summary>数据库登录用户名或 HTTP API 认证账号/AppId（支持 <c>${VAR}</c> 环境变量插值）。</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// 经 <c>ICredentialProtector</c>（DataProtection）加密存储的密码或 API 密钥密文。
    /// 在 OpenAPI 边界严格保持只写脱敏，绝不向外部响应明文或原始密文。
    /// </summary>
    public string? EncryptedPassword { get; set; }

    /// <summary>可选绑定的默认环境键（关联 <see cref="EnvironmentProfile.Key"/>）。</summary>
    public string? EnvironmentKey { get; set; }

    /// <summary>强类型驱动超时参数、TLS 开关、白名单扩展参数、Doris Stream Load 专属配置及 HTTP API 认证与默认请求头配置。</summary>
    public DriverProfileOptions Options { get; set; } = new();

    /// <summary>数据源所属创建者用户 ID（历史升级未认领前可能为空，初始化或首次引导管理员时自动认领）。</summary>
    public Guid? OwnerUserId { get; set; }

    /// <summary>数据源共享范围（默认 <see cref="DataSourceShareScope.Private"/>；仅管理员可设置为公共只读或公共读写）。</summary>
    public DataSourceShareScope ShareScope { get; set; } = DataSourceShareScope.Private;

    /// <summary>记录创建时间（UTC）。</summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>记录最后更新时间（UTC）。</summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>获取实际生效的协议端口：当 <see cref="Port"/> 大于 0 时取配置值，否则取引擎标准默认端口。</summary>
    public int EffectivePort => Port > 0 ? Port : GetDefaultPort(Engine);

    /// <summary>返回指定引擎的标准默认 TCP 协议端口。</summary>
    /// <param name="engine">目标数据源引擎。</param>
    /// <returns>对应的标准默认端口号。</returns>
    public static int GetDefaultPort(DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => 1433,
        DbEngine.MySql => 3306,
        // Apache Doris SQL 查询与 DDL 走 FE MySQL 协议端口 9030（HTTP Stream Load 端口在 DorisDriverOptions 中单独配置）
        DbEngine.Doris => 9030,
        DbEngine.Oracle => 1521,
        DbEngine.Postgres => 5432,
        DbEngine.HttpApi => 443,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "不支持的数据源引擎类型。")
    };
}

/// <summary>
/// 数据库驱动级别的超时阈值、传输层加密开关、安全门控、白名单扩展参数以及 HTTP API 专属配置。
/// </summary>
public sealed class DriverProfileOptions
{
    /// <summary>可选的单条 SQL 命令超时秒数覆盖值（未设置时回退至 <see cref="EnvironmentProfile.DefaultCommandTimeoutSeconds"/>）。</summary>
    public int? CommandTimeoutSeconds { get; set; }

    /// <summary>TCP / 会话建立连接超时秒数（默认 <c>15</c> 秒）。</summary>
    public int ConnectTimeoutSeconds { get; set; } = 15;

    /// <summary>数据源级别的默认批次大小覆盖值（低于任务级显式配置，高于环境默认值）。</summary>
    public int? BatchSizeOverride { get; set; }

    /// <summary>是否要求在数据库连接上启用 TLS/SSL 传输加密。</summary>
    public bool UseSsl { get; set; }

    /// <summary>启用 <see cref="UseSsl"/> 时是否信任自签名服务端证书（默认 <see langword="true"/>）。</summary>
    public bool TrustServerCertificate { get; set; } = true;

    /// <summary>
    /// MySQL <c>AllowLoadLocalInfile</c> 本地文件读取安全门控。
    /// 为防范恶意 MySQL 服务端读取宿主机敏感文件，仅当管理员显式设为 <see langword="true"/> 时才允许尝试 <c>MySqlBulkCopy</c>，默认关闭并走安全多行参数化 <c>INSERT</c>。
    /// </summary>
    public bool TrustedForLocalInfile { get; set; }

    /// <summary>
    /// 附加连接参数键值字典，由 <c>IConnectionStringGuard</c> 严格对照各数据库驱动白名单校验，拦截高危连接键。
    /// </summary>
    public Dictionary<string, string> ExtraSafeParameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Apache Doris HTTP Stream Load 端口与 FE/BE 拓扑路由配置（当引擎为 <see cref="DbEngine.Doris"/> 时生效）。</summary>
    public DorisDriverOptions Doris { get; set; } = new();

    /// <summary>HTTP/REST API 数据源基础地址、默认请求头与同步前认证接口配置（当引擎为 <see cref="DbEngine.HttpApi"/> 时生效）。</summary>
    public HttpApiDriverOptions HttpApi { get; set; } = new();
}

/// <summary>
/// Apache Doris HTTP Stream Load 端口、容器/NAT 环境 BE 地址映射及导入容错参数。
/// </summary>
public sealed class DorisDriverOptions
{
    /// <summary>接收初始 <c>_stream_load</c> PUT 请求的 Frontend (FE) HTTP 端口（默认 <c>8030</c>）。</summary>
    public int FeHttpPort { get; set; } = 8030;

    /// <summary>回退重写容器内网重定向地址时默认使用的 Backend (BE) HTTP 端口（默认 <c>8040</c>）。</summary>
    public int BeHttpPort { get; set; } = 8040;

    /// <summary>
    /// 可选的显式 BE 地址映射表（例如将 FE 返回的内网 IP <c>172.17.0.3</c> 映射为外部可达的 <c>host</c> 或 <c>host:port</c>）。
    /// 未配置时，Doris 写入器会自动使用短超时直连探测并在失败时自适应回退至 <c>feHost:bePort</c>。
    /// </summary>
    public Dictionary<string, string> BeHostMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>是否在 Stream Load 请求头中启用两阶段提交（<c>two_phase_commit: true</c>）。</summary>
    public bool TwoPhaseCommit { get; set; }

    /// <summary>单批次 HTTP Stream Load 请求超时秒数（默认 <c>600</c> 秒）。</summary>
    public int StreamLoadTimeoutSeconds { get; set; } = 600;

    /// <summary>允许的最大过滤脏数据比例 <c>max_filter_ratio</c>（默认 <c>0</c>，即严格零丢行）。</summary>
    public double MaxFilterRatio { get; set; }

    /// <summary>自适应探测 FE <c>307</c> 返回的 BE 节点是否直连可达时的快速 TCP 连接超时毫秒数（默认 <c>1500</c> ms）。</summary>
    public int ProbeConnectTimeoutMilliseconds { get; set; } = 1500;
}
