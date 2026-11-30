using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// HTTP/REST API 数据源级别的连接、默认请求头、默认查询参数及同步前认证配置（当引擎为 <see cref="DbEngine.HttpApi"/> 时生效）。
/// </summary>
public sealed class HttpApiDriverOptions
{
    /// <summary>
    /// 可选的完整基础 URL（例如 <c>https://api.example.com/v1</c> 或 <c>${API_BASE_URL}</c>）；
    /// 为空时自动回退使用 <see cref="DataSourceProfile.Host"/> 与 <see cref="DataSourceProfile.Port"/> 组装。
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// 数据源级别默认填充的自定义 HTTP 请求头字典（支持 <c>${VAR}</c>、<c>${auth.*}</c> 与内置函数占位符）。
    /// 任务级同名 Header 可覆盖数据源默认 Header。
    /// </summary>
    public Dictionary<string, string> DefaultHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 数据源级别默认附加的 URL 查询参数字典（支持静态文本、<c>${VAR}</c> 与内置函数占位符）。
    /// </summary>
    public Dictionary<string, string> DefaultQueryParameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>单次 HTTP 请求超时秒数（默认 <c>60</c> 秒）。</summary>
    public int RequestTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// 是否允许自动跟随 HTTP 3xx 重定向（默认 <see langword="false"/>，防止重定向引发 SSRF 或认证头外泄）。
    /// </summary>
    public bool FollowRedirects { get; set; }

    /// <summary>同步前认证接口与默认认证头填充配置。</summary>
    public HttpApiAuthOptions PreSyncAuth { get; set; } = new();
}

/// <summary>
/// HTTP/REST API 同步前认证接口及默认认证头自动填充规则。
/// 敏感密钥统一复用 <see cref="DataSourceProfile.EncryptedPassword"/>（在模板中通过 <c>${PASSWORD}</c> 与 <c>${USERNAME}</c> 引用），严禁明文落盘。
/// </summary>
public sealed class HttpApiAuthOptions
{
    /// <summary>认证模式（默认 <see cref="HttpApiAuthMode.None"/>）。</summary>
    public HttpApiAuthMode Mode { get; set; } = HttpApiAuthMode.None;

    /// <summary>
    /// 当 <see cref="Mode"/> 为 <see cref="HttpApiAuthMode.PreSyncEndpoint"/> 时调用的认证接口完整 URL 或相对路径
    /// （支持 <c>${VAR}</c> 与内置函数占位符）。
    /// </summary>
    public string? AuthUrl { get; set; }

    /// <summary>认证接口 HTTP 方法（仅允许 <c>POST</c> 或 <c>GET</c>，默认 <c>POST</c>）。</summary>
    public string HttpMethod { get; set; } = "POST";

    /// <summary>认证请求体内容类型（默认 <c>application/json</c>，亦支持 <c>application/x-www-form-urlencoded</c>）。</summary>
    public string ContentType { get; set; } = "application/json";

    /// <summary>调用认证接口时附加的自定义请求头（支持 <c>${USERNAME}</c>、<c>${PASSWORD}</c>、<c>${VAR}</c> 与函数占位符）。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 调用认证接口时的请求体模板（例如 <c>{"username":"${USERNAME}","password":"${PASSWORD}"}</c> 或表单键值对），
    /// 运行期动态替换凭据与函数占位符。
    /// </summary>
    public string? BodyTemplate { get; set; }

    /// <summary>
    /// 从认证接口 JSON 响应中提取主令牌的深度属性路径（例如 <c>data.access_token</c>、<c>access_token</c> 或 <c>$header:X-Auth-Token</c>）。
    /// 提取结果自动注册为 <c>${auth.token}</c>。
    /// </summary>
    public string? TokenJsonPath { get; set; }

    /// <summary>
    /// 从认证响应中额外提取的命名字段映射表（键为变量名，值为 JSON 点路径或 <c>$header:HeaderName</c>）。
    /// 例如 <c>"tenantId": "data.tenant.id"</c> 提取后可在后续请求头/URL/请求体中通过 <c>${auth.tenantId}</c> 引用。
    /// </summary>
    public Dictionary<string, string> ExtractFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>认证令牌自动注入位置（默认 <see cref="HttpApiAuthInjectLocation.Header"/>）。</summary>
    public HttpApiAuthInjectLocation InjectLocation { get; set; } = HttpApiAuthInjectLocation.Header;

    /// <summary>
    /// 自动填充的认证请求头名称或查询参数名（默认 <c>Authorization</c>）。
    /// </summary>
    public string InjectName { get; set; } = "Authorization";

    /// <summary>
    /// 自动填充的认证值模板（默认 <c>Bearer ${auth.token}</c>；可按需改为 <c>Token ${auth.token}</c> 或 <c>${auth.token}</c>）。
    /// </summary>
    public string InjectValueTemplate { get; set; } = "Bearer ${auth.token}";

    /// <summary>可选的认证响应中令牌有效期（秒）JSON 路径（例如 <c>data.expires_in</c>），用于内存 TTL 缓存。</summary>
    public string? ExpiresInJsonPath { get; set; }

    /// <summary>
    /// 令牌默认内存缓存秒数（默认 <c>0</c> 表示每次同步运行前实时重新认证；大于 0 时按数据源 ID 在有效期内复用令牌）。
    /// </summary>
    public int DefaultCacheSeconds { get; set; }
}

/// <summary>
/// 单个 <see cref="SyncTableTask"/> 在 <see cref="SyncSourceKind.HttpApi"/> 模式下的接口请求、参数化占位符、分页与深度节点/数组展平配置。
/// </summary>
public sealed class HttpApiSourceConfig
{
    /// <summary>
    /// 业务接口相对路径或完整 URL（例如 <c>/v1/orders?start=${startDate}&amp;page=${page}</c>）。
    /// 支持 URL 路径段与查询串中的 <c>${param}</c> 占位符及 <c>${DateNow()}</c> 等内置函数。
    /// </summary>
    public string EndpointPath { get; set; } = string.Empty;

    /// <summary>业务接口 HTTP 方法（支持 <c>GET</c> 与 <c>POST</c>，默认 <c>GET</c>）。</summary>
    public string HttpMethod { get; set; } = "GET";

    /// <summary>任务级自定义 HTTP 请求头（与数据源默认 Header 及认证头合并，任务级同名键优先）。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 结构化 URL 查询参数字典（键为查询参数名，值支持文本、<c>${param}</c> 占位符及内置函数表达式）。
    /// </summary>
    public Dictionary<string, string> QueryParameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 命名参数字典（供 URL/Header/Body 中的 <c>${param}</c> 引用）。
    /// 参数值既可为纯文本（如 <c>CN</c>），也可直接填写 JS/TS 风格函数占位符（如 <c>DateNow('yyyy-MM-dd')</c>、<c>DateUTCNow()</c>、<c>DateAddDays(-1, 'yyyy-MM-dd')</c>）。
    /// </summary>
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当 <see cref="HttpMethod"/> 为 <c>POST</c> 时发送的请求体模板（支持 <c>${param}</c>、<c>${page}</c>、<c>${auth.*}</c> 与函数占位符）。</summary>
    public string? BodyTemplate { get; set; }

    /// <summary>请求体内容类型（默认 <c>application/json</c>）。</summary>
    public string ContentType { get; set; } = "application/json";

    /// <summary>
    /// 响应 JSON 中目标数据集合所在的深度节点路径（例如 <c>data.result.items</c> 或 <c>一级属性.二级属性.三级属性</c>）；
    /// 为空表示响应根节点本身即为数组或单条对象。
    /// </summary>
    public string? DataPath { get; set; }

    /// <summary>
    /// 需要逐层展开为一维平铺行数据的嵌套数组属性路径列表（支持一级或多级级联展开，如 <c>["items"]</c> 或 <c>["departments", "members"]</c>）。
    /// 展开时自动继承外层父节点的所有标量与嵌套对象属性，实现“一级属性 -&gt; 二级数组 -&gt; 一维数据 -&gt; 目标表”。
    /// </summary>
    public List<string> UnwindArrayPaths { get; set; } = [];

    /// <summary>
    /// 当待展开的二级数组为空或缺失时，是否仍保留一条含父级属性、子级列为 <see langword="null"/> 的记录（类似 LEFT JOIN，默认 <see langword="false"/>）。
    /// </summary>
    public bool PreserveEmptyUnwindParent { get; set; }

    /// <summary>
    /// 是否自动将记录内部的嵌套 JSON 对象按点路径递归展平为列（默认 <see langword="true"/>）。
    /// 关闭时仅提取顶层字段或显式 <see cref="FieldMappings"/> 指定的深度路径。
    /// </summary>
    public bool FlattenNestedObjects { get; set; } = true;

    /// <summary>
    /// 自动展平嵌套对象与展开数组字段生成源列名时使用的层级分隔符（默认 <c>_</c>，如 <c>customer.profile.name</c> 生成 <c>customer_profile_name</c>）。
    /// </summary>
    public string ColumnNameSeparator { get; set; } = "_";

    /// <summary>
    /// 可选的显式深度 JSON 路径到目标列名的映射规则（如 <c>customer.profile.name -&gt; customer_name</c>）。
    /// 配置后仅输出此处声明的列，便于精准裁剪宽 JSON 载荷。
    /// </summary>
    public List<ApiFieldMapping> FieldMappings { get; set; } = [];

    /// <summary>分页拉取策略与安全终止条件配置。</summary>
    public HttpApiPaginationOptions Pagination { get; set; } = new();

    /// <summary>Schema 自动探查阶段采样分析的最大记录行数（默认 <c>20</c>，上限 <c>200</c>）。</summary>
    public int SchemaSampleSize { get; set; } = 20;
}

/// <summary>
/// 显式声明单个深度 JSON 节点路径到目标表列的映射与可选类型覆盖规则。
/// </summary>
public sealed class ApiFieldMapping
{
    /// <summary>相对于每条展平记录的 JSON 深度属性路径（例如 <c>customer.profile.name</c>、<c>items.sku</c>、<c>tags[0]</c>）。</summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>映射输出的目标列名（为空时自动将 <see cref="SourcePath"/> 规范化为合法列名）。</summary>
    public string TargetColumn { get; set; } = string.Empty;

    /// <summary>可选的标准中间数据类型强制覆盖值（为空时按采样值自动推断）。</summary>
    public CanonicalDataType? CanonicalType { get; set; }

    /// <summary>是否允许为空（默认 <see langword="true"/>）。</summary>
    public bool IsNullable { get; set; } = true;
}

/// <summary>
/// HTTP/REST API 分页遍历参数与防死循环安全终止条件。
/// </summary>
public sealed class HttpApiPaginationOptions
{
    /// <summary>分页模式（默认 <see cref="HttpApiPaginationMode.None"/>）。</summary>
    public HttpApiPaginationMode Mode { get; set; } = HttpApiPaginationMode.None;

    /// <summary>页码分页的起始页号（默认 <c>1</c>，部分接口为 <c>0</c>）。</summary>
    public int StartPage { get; set; } = 1;

    /// <summary>每页请求条数（默认 <c>100</c>）。</summary>
    public int PageSize { get; set; } = 100;

    /// <summary>最大翻页次数安全上限（默认 <c>1000</c>，防止游标或服务端异常导致无限循环）。</summary>
    public int MaxPages { get; set; } = 1000;

    /// <summary>页码分页自动追加的查询参数名（当 URL/Body 未显式使用 <c>${page}</c> 时生效，默认 <c>page</c>）。</summary>
    public string PageParamName { get; set; } = "page";

    /// <summary>每页条数自动追加的查询参数名（当 URL/Body 未显式使用 <c>${pageSize}</c> 时生效，默认 <c>pageSize</c>）。</summary>
    public string PageSizeParamName { get; set; } = "pageSize";

    /// <summary>偏移量分页自动追加的偏移参数名（默认 <c>offset</c>）。</summary>
    public string OffsetParamName { get; set; } = "offset";

    /// <summary>偏移量分页自动追加的条数参数名（默认 <c>limit</c>）。</summary>
    public string LimitParamName { get; set; } = "limit";

    /// <summary>游标分页自动追加的游标查询参数名（默认 <c>cursor</c>）。</summary>
    public string CursorParamName { get; set; } = "cursor";

    /// <summary>游标分页模式下，从响应 JSON 中提取下一页游标的路径（例如 <c>data.nextCursor</c>）。</summary>
    public string? NextCursorJsonPath { get; set; }

    /// <summary>下一页链接模式下，从响应 JSON 中提取下一页 URL 的路径（例如 <c>links.next</c> 或 <c>@odata.nextLink</c>）。</summary>
    public string? NextUrlJsonPath { get; set; }

    /// <summary>可选的总页数 JSON 路径（例如 <c>data.totalPages</c>），达到总页数后立即停止翻页。</summary>
    public string? TotalPagesJsonPath { get; set; }

    /// <summary>可选的总记录数 JSON 路径（例如 <c>data.total</c>），累计读取行数达到总数后立即停止翻页。</summary>
    public string? TotalCountJsonPath { get; set; }

    /// <summary>可选的“是否还有下一页”布尔标志 JSON 路径（例如 <c>data.hasMore</c>）。</summary>
    public string? HasMoreJsonPath { get; set; }

    /// <summary>当某一页返回的原始数据列表为空时是否立即停止翻页（默认 <see langword="true"/>）。</summary>
    public bool StopWhenEmpty { get; set; } = true;

    /// <summary>在页码/偏移分页下，当本页返回原始条数少于 <see cref="PageSize"/> 时是否自动停止翻页（默认 <see langword="true"/>）。</summary>
    public bool StopWhenLessThanPageSize { get; set; } = true;

    /// <summary>相邻两页请求之间的可选限流间隔毫秒数（默认 <c>0</c>，最高 <c>60000</c> ms）。</summary>
    public int RequestIntervalMs { get; set; }
}
