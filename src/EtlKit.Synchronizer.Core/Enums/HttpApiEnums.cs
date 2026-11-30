using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// HTTP/REST API 数据源的认证方式。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HttpApiAuthMode
{
    /// <summary>无认证（公开接口或完全由自定义 Header 控制）。</summary>
    None = 0,

    /// <summary>HTTP Basic 认证（使用数据源 <c>Username</c> 与解密后的 <c>Password</c> 自动填充 <c>Authorization: Basic ...</c>）。</summary>
    Basic = 1,

    /// <summary>静态 Bearer Token 认证（使用解密后的 <c>Password</c> 自动填充 <c>Authorization: Bearer ...</c>）。</summary>
    BearerToken = 2,

    /// <summary>静态 API Key 认证（将解密后的 <c>Password</c> 注入指定请求头或查询参数）。</summary>
    ApiKey = 3,

    /// <summary>同步前认证接口模式：先调用独立认证端点获取动态令牌与扩展字段，再自动填充认证头或查询参数。</summary>
    PreSyncEndpoint = 4
}

/// <summary>
/// 认证凭据或动态令牌注入业务数据请求的位置。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HttpApiAuthInjectLocation
{
    /// <summary>注入到 HTTP 请求头（默认，如 <c>Authorization</c> 或 <c>X-API-Key</c>）。</summary>
    Header = 0,

    /// <summary>注入到 URL 查询参数（如 <c>?access_token=...</c>）。</summary>
    Query = 1
}

/// <summary>
/// HTTP/REST API 接口的分页遍历模式。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HttpApiPaginationMode
{
    /// <summary>不分页：仅发起单次请求。</summary>
    None = 0,

    /// <summary>页码分页：按 <c>page</c>（从 <c>StartPage</c> 递增）与 <c>pageSize</c> 逐页拉取。</summary>
    PageNumber = 1,

    /// <summary>偏移量分页：按 <c>offset</c>（每次递增 <c>PageSize</c>）与 <c>limit</c> 逐页拉取。</summary>
    OffsetLimit = 2,

    /// <summary>游标分页：从每页响应 JSON 路径提取 <c>nextCursor</c> 令牌并注入下一页请求。</summary>
    Cursor = 3,

    /// <summary>下一页链接分页：从每页响应 JSON 路径直接提取下一页完整或相对 URL（如 <c>links.next</c> / <c>odata.nextLink</c>）。</summary>
    NextUrl = 4
}
