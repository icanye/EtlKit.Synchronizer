using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Api.Contracts;

/// <summary>
/// 系统身份认证引导状态响应，用于前端判断当前部署是否已完成首个管理员初始化。
/// </summary>
public sealed class AuthBootstrapStatusResponse
{
    /// <summary>
    /// 系统是否已存在至少一个用户账号（<see langword="false"/> 表示需通过 <c>POST /api/auth/setup</c> 初始化管理员）。
    /// </summary>
    public bool IsInitialized { get; init; }

    /// <summary>
    /// 当前配置的会话有效时长（小时）。
    /// </summary>
    public int SessionTimeoutHours { get; init; }
}

/// <summary>
/// 首次部署初始化系统管理员账号的请求载荷。
/// </summary>
public sealed class SetupAdminRequest
{
    /// <summary>
    /// 管理员登录用户名（匹配 <c>^[A-Za-z0-9._-]{3,64}$</c>）。
    /// </summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// 可选页面展示名称（留空时默认与用户名相同）。
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// 初始登录密码（长度 8..128 字符）。
    /// </summary>
    public string Password { get; init; } = string.Empty;
}

/// <summary>
/// 账号密码登录请求载荷。
/// </summary>
public sealed class LoginRequest
{
    /// <summary>
    /// 登录用户名（大小写不敏感匹配）。
    /// </summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// 明文登录密码。
    /// </summary>
    public string Password { get; init; } = string.Empty;
}

/// <summary>
/// 当前登录用户自助修改密码请求载荷。
/// </summary>
public sealed class ChangePasswordRequest
{
    /// <summary>
    /// 当前正在使用的旧密码。
    /// </summary>
    public string CurrentPassword { get; init; } = string.Empty;

    /// <summary>
    /// 新的登录密码（长度 8..128 字符）。
    /// </summary>
    public string NewPassword { get; init; } = string.Empty;
}

/// <summary>
/// 脱敏后的系统用户信息响应视图（绝不包含密码哈希或会话令牌）。
/// </summary>
public sealed class AuthUserResponse
{
    /// <summary>
    /// 用户唯一主键 ID。
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// 登录用户名。
    /// </summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// 页面展示名称。
    /// </summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// RBAC 角色（<c>Admin</c> / <c>Operator</c> / <c>Viewer</c>）。
    /// </summary>
    public UserRole Role { get; init; }

    /// <summary>
    /// 账号是否处于启用状态。
    /// </summary>
    public bool IsEnabled { get; init; }

    /// <summary>
    /// 登录后是否必须强制修改密码。
    /// </summary>
    public bool MustChangePassword { get; init; }

    /// <summary>
    /// 账号当前是否正处于连续登录失败触发的防爆破锁定状态（按 <c>LockoutEndUtc &gt; UtcNow</c> 实时计算）。
    /// </summary>
    public bool IsLockedOut { get; init; }

    /// <summary>
    /// 防爆破锁定截止时间（UTC；未处于锁定时返回 <see langword="null"/>）。
    /// </summary>
    public DateTime? LockoutEndUtc { get; init; }

    /// <summary>
    /// 账号创建时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>
    /// 最近一次登录成功时间（UTC）。
    /// </summary>
    public DateTime? LastLoginAtUtc { get; init; }
}

/// <summary>
/// 登录、初始化或改密成功后的令牌签发响应载荷。
/// </summary>
public sealed class AuthLoginResponse
{
    /// <summary>
    /// 服务端签发的不透明访问令牌（仅本次响应返回明文，服务端仅存 SHA-256 哈希）。
    /// </summary>
    public string AccessToken { get; init; } = string.Empty;

    /// <summary>
    /// 令牌认证方案类型，固定为 <c>Bearer</c>。
    /// </summary>
    public string TokenType { get; init; } = "Bearer";

    /// <summary>
    /// 会话过期时间（UTC）。
    /// </summary>
    public DateTime ExpiresAtUtc { get; init; }

    /// <summary>
    /// 当前登录用户的脱敏信息。
    /// </summary>
    public AuthUserResponse User { get; init; } = new();
}

/// <summary>
/// 系统管理员创建新用户的请求载荷。
/// </summary>
public sealed class CreateUserRequest
{
    /// <summary>
    /// 登录用户名（匹配 <c>^[A-Za-z0-9._-]{3,64}$</c>，大小写不敏感唯一）。
    /// </summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>
    /// 可选页面展示名称（留空时默认与用户名一致）。
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// 初始密码（长度 8..128 字符）。
    /// </summary>
    public string Password { get; init; } = string.Empty;

    /// <summary>
    /// 分配的 RBAC 角色（<c>Admin</c> / <c>Operator</c> / <c>Viewer</c>）。
    /// </summary>
    public UserRole Role { get; init; } = UserRole.Viewer;

    /// <summary>
    /// 是否要求新用户首次登录后强制修改密码（默认 <see langword="false"/>）。
    /// </summary>
    public bool? MustChangePassword { get; init; }
}

/// <summary>
/// 系统管理员更新用户展示名、角色与启用状态的请求载荷。
/// </summary>
public sealed class UpdateUserRequest
{
    /// <summary>
    /// 新的页面展示名称。
    /// </summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// 新的 RBAC 角色。
    /// </summary>
    public UserRole Role { get; init; }

    /// <summary>
    /// 新的启用状态（置为 <see langword="false"/> 时立即吊销该用户全部活跃会话）。
    /// </summary>
    public bool IsEnabled { get; init; }
}

/// <summary>
/// 系统管理员快捷切换目标用户启用或停用状态（<c>POST /api/users/{id}/status</c>）的请求载荷。
/// </summary>
public sealed class SetUserEnabledRequest
{
    /// <summary>
    /// 目标启用状态（<see langword="false"/> 停用时立即删除全部活跃会话；<see langword="true"/> 重新启用时同步清零旧锁定状态）。
    /// </summary>
    public bool IsEnabled { get; init; }
}

/// <summary>
/// 系统管理员重置目标用户密码的请求载荷。
/// </summary>
public sealed class ResetUserPasswordRequest
{
    /// <summary>
    /// 新的明文密码（长度 8..128 字符）。
    /// </summary>
    public string NewPassword { get; init; } = string.Empty;

    /// <summary>
    /// 重置后是否强制用户在下次登录时修改密码（留空时默认为 <see langword="true"/>）。
    /// </summary>
    public bool? MustChangePassword { get; init; }
}

/// <summary>
/// 供运维操作员在共享自有同步作业时选人的最小只读用户信息视图（仅返回已启用账号，不含敏感管理字段）。
/// </summary>
public sealed class ShareableUserResponse
{
    /// <summary>用户唯一主键 ID。</summary>
    public Guid Id { get; init; }

    /// <summary>登录用户名。</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>页面展示名称。</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>RBAC 角色（<c>Admin</c> / <c>Operator</c> / <c>Viewer</c>）。</summary>
    public UserRole Role { get; init; }
}

/// <summary>
/// 管理员在用户管理侧批量同步目标用户被授权作业列表的单项配置。
/// </summary>
public sealed class UserJobGrantItemRequest
{
    /// <summary>被授权的同步作业 ID。</summary>
    public Guid SyncJobId { get; init; }

    /// <summary>授予该用户的作业权限级别（对 <c>Viewer</c> 仅允许 <c>ReadOnly</c>）。</summary>
    public SyncJobGrantPermission Permission { get; init; } = SyncJobGrantPermission.ReadOnly;
}

/// <summary>
/// 管理员原子同步单个用户被授权作业列表（<c>POST /api/users/{id}/grants/sync</c>）的请求载荷。
/// </summary>
public sealed class SyncUserJobGrantsRequest
{
    /// <summary>目标用户期望最终持有的全部作业授权列表（传空数组将清空该用户所有作业授权）。</summary>
    public List<UserJobGrantItemRequest> Grants { get; init; } = [];
}

/// <summary>
/// 离职或岗位变动时，管理员将某用户名下全部数据源与作业一键过户给目标成员的请求载荷。
/// </summary>
public sealed class TransferUserAssetsRequest
{
    /// <summary>接收资产所有权的目标用户 ID（必须为已启用的 <c>Admin</c> 或 <c>Operator</c>）。</summary>
    public Guid TargetUserId { get; init; }
}

/// <summary>
/// 离职资产一键过户结果响应。
/// </summary>
public sealed class TransferUserAssetsResponse
{
    /// <summary>本次成功过户的数据源数量。</summary>
    public int TransferredDataSources { get; init; }

    /// <summary>本次成功过户的同步作业数量。</summary>
    public int TransferredJobs { get; init; }
}
