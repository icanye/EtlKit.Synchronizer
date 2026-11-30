using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Api.Contracts;

/// <summary>
/// 创建或测试数据源的结构化连接请求基类（严禁接收裸连接字符串）。
/// </summary>
public class UpsertDataSourceRequest
{
    /// <summary>
    /// 数据源唯一展示名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 数据库引擎类型。
    /// </summary>
    public DbEngine Engine { get; init; }

    /// <summary>
    /// 数据库主机名或 IP 地址（支持 <c>${VAR}</c> 占位符）。
    /// </summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>
    /// 数据库端口（传 0 时自动使用对应引擎标准默认端口）。
    /// </summary>
    public int Port { get; init; }

    /// <summary>
    /// 数据库名、Catalog 名或 Oracle Service Name（支持 <c>${VAR}</c> 占位符）。
    /// </summary>
    public string DatabaseName { get; init; } = string.Empty;

    /// <summary>
    /// 可选默认 Schema 名称（如 <c>dbo</c>、<c>public</c> 或 Oracle 用户名；支持 <c>${VAR}</c>）。
    /// </summary>
    public string? DefaultSchema { get; init; }

    /// <summary>
    /// 数据库登录用户名（支持 <c>${VAR}</c> 占位符）。
    /// </summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// 只写数据库明文密码：创建时加密入库；更新时若传 <see langword="null"/> 或空字符串则保持原加密密码不变。
    /// </summary>
    public string? Password { get; init; }

    /// <summary>
    /// 默认绑定的环境 Key（可选）。
    /// </summary>
    public string? EnvironmentKey { get; init; }

    /// <summary>
    /// 可选数据源共享范围（默认 <c>Private</c>；仅系统管理员可设置为 <c>SharedReadOnly</c> 或 <c>SharedReadWrite</c>，非管理员提交非私有值将返回 403）。
    /// </summary>
    public DataSourceShareScope? ShareScope { get; init; }

    /// <summary>
    /// 强类型驱动调优与安全参数选项。
    /// </summary>
    public DriverProfileOptionsDto? Options { get; init; }
}

/// <summary>
/// 保存前临时测试数据源连接可用性的请求载荷（支持编辑态在寻址/认证参数未变更时复用既有加密凭据）。
/// </summary>
public sealed class TestAdHocDataSourceRequest : UpsertDataSourceRequest
{
    /// <summary>
    /// 编辑已有数据源时传入的数据源 ID：当 <see cref="UpsertDataSourceRequest.Password"/> 留空且未修改引擎、主机、端口、用户名、环境或降级 SSL 时，允许复用库中已加密密码。
    /// </summary>
    public Guid? ExistingDataSourceId { get; init; }
}

/// <summary>
/// 探查数据库服务器上可见数据库名清单的请求（支持未落盘配置与编辑态复用既有加密密码）。
/// </summary>
public sealed class DiscoverDatabasesRequest : UpsertDataSourceRequest
{
    /// <summary>
    /// 编辑已有数据源时传入的数据源 ID：当 <see cref="UpsertDataSourceRequest.Password"/> 留空且未修改引擎、主机、端口、用户名、环境或降级 SSL 时，允许复用库中已加密密码。
    /// </summary>
    public Guid? ExistingDataSourceId { get; init; }
}

/// <summary>
/// 数据库服务器上可见数据库（或 Oracle 服务/PDB）名称清单响应。
/// </summary>
public sealed class DiscoverDatabasesResponse
{
    /// <summary>
    /// 探查到的可选数据库名列表。
    /// </summary>
    public IReadOnlyList<string> Databases { get; init; } = [];
}

/// <summary>
/// 已保存数据源连通性测试的可选覆盖请求。
/// </summary>
public sealed class TestSavedDataSourceRequest
{
    /// <summary>
    /// 测试时临时指定的环境 Key（覆盖数据源默认环境）。
    /// </summary>
    public string? EnvironmentKey { get; init; }
}

/// <summary>
/// 探查自定义只读 SQL 查询结果集列结构的请求载荷（<c>POST /api/datasources/{id}/query/schema</c>）。
/// </summary>
public sealed class InspectQuerySchemaRequest
{
    /// <summary>
    /// 待探查的自定义只读 SQL 查询语句（仅允许以 <c>SELECT</c> 或 <c>WITH</c> 开头的单条只读查询）。
    /// </summary>
    public string QuerySql { get; init; } = string.Empty;

    /// <summary>
    /// 可选的运行环境 Key 覆盖值（用于解析数据源模板中的 <c>${VAR}</c> 占位符）。
    /// </summary>
    public string? EnvironmentKey { get; init; }
}

/// <summary>
/// 强类型驱动连接与安全配置 DTO。
/// </summary>
public sealed class DriverProfileOptionsDto
{
    /// <summary>
    /// 可选命令超时覆盖秒数。
    /// </summary>
    public int? CommandTimeoutSeconds { get; init; }

    /// <summary>
    /// 连接建立超时秒数（默认 15 秒）。
    /// </summary>
    public int ConnectTimeoutSeconds { get; init; } = 15;

    /// <summary>
    /// 可选数据源级批次大小覆盖行数。
    /// </summary>
    public int? BatchSizeOverride { get; init; }

    /// <summary>
    /// 是否启用传输层 SSL/TLS 加密。
    /// </summary>
    public bool UseSsl { get; init; }

    /// <summary>
    /// 启用 SSL 时是否信任服务端自签名证书（默认 <see langword="true"/>）。
    /// </summary>
    public bool TrustServerCertificate { get; init; } = true;

    /// <summary>
    /// MySQL <c>AllowLoadLocalInfile</c> 安全门控开关（默认 <see langword="false"/>，仅授信内网 MySQL 可开启）。
    /// </summary>
    public bool TrustedForLocalInfile { get; init; }

    /// <summary>
    /// 经由各引擎连接白名单严格校验的扩展安全参数。
    /// </summary>
    public Dictionary<string, string> ExtraSafeParameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Apache Doris Stream Load 专属 HTTP 端口与拓扑参数。
    /// </summary>
    public DorisDriverOptionsDto? Doris { get; init; }

    /// <summary>
    /// HTTP/REST API 数据源基础地址、默认请求头、默认查询参数与同步前认证接口配置。
    /// </summary>
    public HttpApiDriverOptionsDto? HttpApi { get; init; }
}

/// <summary>
/// HTTP/REST API 数据源驱动选项 DTO。
/// </summary>
public sealed class HttpApiDriverOptionsDto
{
    /// <summary>可选完整基础 URL（为空时自动按 Host/Port/UseSsl 推导）。</summary>
    public string? BaseUrl { get; init; }

    /// <summary>数据源级默认自定义 HTTP 请求头。</summary>
    public Dictionary<string, string> DefaultHeaders { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>数据源级默认附加 URL 查询参数。</summary>
    public Dictionary<string, string> DefaultQueryParameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>单次 HTTP 请求超时秒数（默认 60 秒）。</summary>
    public int RequestTimeoutSeconds { get; init; } = 60;

    /// <summary>是否允许自动跟随 HTTP 重定向（默认 false）。</summary>
    public bool FollowRedirects { get; init; }

    /// <summary>同步前认证接口与默认认证头自动填充配置。</summary>
    public HttpApiAuthOptionsDto? PreSyncAuth { get; init; }
}

/// <summary>
/// HTTP/REST API 同步前认证与默认认证头配置 DTO。
/// </summary>
public sealed class HttpApiAuthOptionsDto
{
    /// <summary>认证模式。</summary>
    public HttpApiAuthMode Mode { get; init; } = HttpApiAuthMode.None;

    /// <summary>同步前认证接口 URL 或相对路径。</summary>
    public string? AuthUrl { get; init; }

    /// <summary>认证接口 HTTP 方法（GET 或 POST，默认 POST）。</summary>
    public string HttpMethod { get; init; } = "POST";

    /// <summary>认证请求体内容类型（默认 application/json）。</summary>
    public string ContentType { get; init; } = "application/json";

    /// <summary>认证请求自定义 Header。</summary>
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>认证请求体模板（支持 ${USERNAME}、${PASSWORD} 与函数占位符）。</summary>
    public string? BodyTemplate { get; init; }

    /// <summary>主令牌 JSON 提取路径（如 data.access_token）或 $header:HeaderName。</summary>
    public string? TokenJsonPath { get; init; }

    /// <summary>额外提取的认证字段映射（键为变量名，值为 JSON 路径或 $header:HeaderName）。</summary>
    public Dictionary<string, string> ExtractFields { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>认证令牌注入位置（Header 或 Query）。</summary>
    public HttpApiAuthInjectLocation InjectLocation { get; init; } = HttpApiAuthInjectLocation.Header;

    /// <summary>自动填充的认证头或查询参数名称（默认 Authorization）。</summary>
    public string InjectName { get; init; } = "Authorization";

    /// <summary>自动填充的认证值模板（默认 Bearer ${auth.token}）。</summary>
    public string InjectValueTemplate { get; init; } = "Bearer ${auth.token}";

    /// <summary>令牌有效期（秒）JSON 路径（可选）。</summary>
    public string? ExpiresInJsonPath { get; init; }

    /// <summary>令牌默认内存缓存秒数（0 表示每次同步实时认证）。</summary>
    public int DefaultCacheSeconds { get; init; }
}

/// <summary>
/// 探查 HTTP/REST API 接口第一页样本并推断列结构的请求载荷（<c>POST /api/datasources/{id}/api/schema</c>）。
/// </summary>
public sealed class InspectApiSchemaRequest
{
    /// <summary>HTTP API 端点、参数占位符、分页及深度节点/数组展平配置。</summary>
    public HttpApiSourceConfig ApiConfig { get; init; } = new();

    /// <summary>可选的运行环境 Key 覆盖值。</summary>
    public string? EnvironmentKey { get; init; }

    /// <summary>可选的虚拟表名提示。</summary>
    public string? VirtualTableName { get; init; }
}

/// <summary>
/// HTTP/REST API 接口探查响应（包含推断的表结构、展平样本行预览与解析后的请求 URL 路径）。
/// </summary>
public sealed class InspectApiSchemaResponse
{
    /// <summary>推断出的跨库标准表结构。</summary>
    public TableSchemaResponse Schema { get; init; } = new();

    /// <summary>展平后的一维样本行预览（最多返回采样上限条数）。</summary>
    public IReadOnlyList<Dictionary<string, object?>> SampleRows { get; init; } = [];

    /// <summary>完成占位符替换后的请求路径摘要。</summary>
    public string ResolvedUrl { get; init; } = string.Empty;

    /// <summary>第一页原始记录条数。</summary>
    public int RawItemCount { get; init; }
}

/// <summary>
/// Apache Doris HTTP Stream Load 专属驱动选项 DTO。
/// </summary>
public sealed class DorisDriverOptionsDto
{
    /// <summary>
    /// Doris FE HTTP 端口（默认 8030）。
    /// </summary>
    public int FeHttpPort { get; init; } = 8030;

    /// <summary>
    /// Doris BE 默认 HTTP 端口（默认 8040）。
    /// </summary>
    public int BeHttpPort { get; init; } = 8040;

    /// <summary>
    /// Docker/NAT 场景下的 BE 内网地址到可达地址映射表。
    /// </summary>
    public Dictionary<string, string> BeHostMap { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 是否启用 Stream Load 两阶段提交。
    /// </summary>
    public bool TwoPhaseCommit { get; init; }

    /// <summary>
    /// 单批次 Stream Load HTTP 请求超时秒数（默认 600 秒）。
    /// </summary>
    public int StreamLoadTimeoutSeconds { get; init; } = 600;

    /// <summary>
    /// 允许的最大过滤容错比例（默认 0.0，严格零丢行）。
    /// </summary>
    public double MaxFilterRatio { get; init; }

    /// <summary>
    /// 探测 BE 重定向地址可达性的快速连接超时毫秒数（默认 1500ms）。
    /// </summary>
    public int ProbeConnectTimeoutMilliseconds { get; init; } = 1500;
}

/// <summary>
/// 数据源详情响应视图（密码已单向脱敏，永不暴露明文或密文）。
/// </summary>
public sealed class DataSourceResponse
{
    /// <summary>
    /// 数据源唯一标识 ID。
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// 数据源名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 数据库引擎。
    /// </summary>
    public DbEngine Engine { get; init; }

    /// <summary>
    /// 主机名或 IP 模板。
    /// </summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>
    /// 原始配置的端口号。
    /// </summary>
    public int Port { get; init; }

    /// <summary>
    /// 实际生效端口号。
    /// </summary>
    public int EffectivePort { get; init; }

    /// <summary>
    /// 数据库名称或服务名。
    /// </summary>
    public string DatabaseName { get; init; } = string.Empty;

    /// <summary>
    /// 默认 Schema 名称。
    /// </summary>
    public string? DefaultSchema { get; init; }

    /// <summary>
    /// 登录用户名。
    /// </summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// 标识该数据源是否已保存非空加密密码。
    /// </summary>
    public bool HasPassword { get; init; }

    /// <summary>
    /// 密码脱敏掩码（已设置密码时固定为 <c>"******"</c>，否则为空字符串）。
    /// </summary>
    public string MaskedPassword { get; init; } = string.Empty;

    /// <summary>
    /// 默认关联的环境 Key。
    /// </summary>
    public string? EnvironmentKey { get; init; }

    /// <summary>
    /// 数据源所有者用户 ID。
    /// </summary>
    public Guid? OwnerUserId { get; init; }

    /// <summary>
    /// 数据源所有者登录用户名。
    /// </summary>
    public string? OwnerUsername { get; init; }

    /// <summary>
    /// 数据源所有者页面展示名称。
    /// </summary>
    public string? OwnerDisplayName { get; init; }

    /// <summary>
    /// 数据源共享可见性范围（<c>Private</c> / <c>SharedReadOnly</c> / <c>SharedReadWrite</c>）。
    /// </summary>
    public DataSourceShareScope ShareScope { get; init; }

    /// <summary>
    /// 当前登录用户对该数据源实际生效的有效访问级别。
    /// </summary>
    public ResourceAccessLevel EffectiveAccess { get; init; }

    /// <summary>
    /// 强类型驱动调优与安全选项。
    /// </summary>
    public DriverProfileOptionsDto Options { get; init; } = new();

    /// <summary>
    /// 创建时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>
    /// 最后更新时间（UTC）。
    /// </summary>
    public DateTime UpdatedAtUtc { get; init; }
}

/// <summary>
/// 单表完整结构与主键/自增水位元数据探查响应。
/// </summary>
public sealed class TableSchemaResponse
{
    /// <summary>
    /// 所属数据库引擎。
    /// </summary>
    public DbEngine Engine { get; init; }

    /// <summary>
    /// Schema 名称。
    /// </summary>
    public string? SchemaName { get; init; }

    /// <summary>
    /// 表名。
    /// </summary>
    public string TableName { get; init; } = string.Empty;

    /// <summary>
    /// 表注释。
    /// </summary>
    public string? Comment { get; init; }

    /// <summary>
    /// 是否包含物理主键列。
    /// </summary>
    public bool HasPrimaryKey { get; init; }

    /// <summary>
    /// 按主键序号排序的主键列名列表。
    /// </summary>
    public IReadOnlyList<string> PrimaryKeyColumnNames { get; init; } = [];

    /// <summary>
    /// 自增/Identity 列名（若存在）。
    /// </summary>
    public string? AutoIncrementColumnName { get; init; }

    /// <summary>
    /// 当前表中自增列的最大值（空表或无自增列时为 <see langword="null"/>）。
    /// </summary>
    public long? CurrentMaxAutoIncrementValue { get; init; }

    /// <summary>
    /// 有序字段元数据列表。
    /// </summary>
    public IReadOnlyList<ColumnSchema> Columns { get; init; } = [];

    /// <summary>
    /// 同构探查捕获的原生建表 DDL（若支持）。
    /// </summary>
    public string? NativeCreateTableDdl { get; init; }
}
