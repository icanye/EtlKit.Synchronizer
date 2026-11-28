namespace EtlKit.Synchronizer.Api.Security;

/// <summary>
/// 认证方案名称、RBAC 授权策略常量及自定义声明类型集中定义。
/// </summary>
public static class AuthPolicies
{
    /// <summary>
    /// 自定义原生不透明 Bearer Token 认证方案名称。
    /// </summary>
    public const string SchemeName = "Bearer";

    /// <summary>
    /// 仅允许系统管理员（<c>Admin</c>）访问的授权策略名称。
    /// </summary>
    public const string RequireAdmin = "RequireAdmin";

    /// <summary>
    /// 允许系统管理员（<c>Admin</c>）与运维操作员（<c>Operator</c>）执行写操作的授权策略名称。
    /// </summary>
    public const string RequireOperator = "RequireOperator";

    /// <summary>
    /// 当前登录会话主键（<c>AuthSession.Id</c>）声明键，用于登出时精准吊销当前会话。
    /// </summary>
    public const string SessionIdClaimType = "etlkit_sid";

    /// <summary>
    /// 当前登录用户展示名声明键。
    /// </summary>
    public const string DisplayNameClaimType = "display_name";

    /// <summary>
    /// 在 <see cref="HttpContext.Items"/> 中暂存中文认证失败原因的键名，供 401 ProblemDetails 输出清晰指引。
    /// </summary>
    public const string AuthFailureReasonItemKey = "EtlKit.AuthFailureReason";
}
