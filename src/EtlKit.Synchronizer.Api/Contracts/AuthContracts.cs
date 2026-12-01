using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Api.Contracts;

/// <summary>
/// 系统身份认证与元数据库引导状态响应，用于前端判断当前部署是否已完成元数据库选择与首个管理员初始化。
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

    /// <summary>
    /// 当前运行期激活的元数据库引擎类型（<c>Sqlite</c> / <c>Postgres</c> / <c>MySql</c> / <c>SqlServer</c> / <c>Oracle</c>）。
    /// </summary>
    public MetadataDbProvider MetadataProvider { get; init; } = MetadataDbProvider.Sqlite;

    /// <summary>
    /// 元数据库是否已通过 <c>bootstrap.json</c>、显式部署配置或既有用户数据完成绑定（<see langword="false"/> 时前端进入两步引导向导）。
    /// </summary>
    public bool IsDatabaseConfigured { get; init; }

    /// <summary>
    /// 平台支持作为元数据库的关系型引擎枚举列表。
    /// </summary>
    public IReadOnlyList<MetadataDbProvider> SupportedMetadataProviders { get; init; } =
    [
        MetadataDbProvider.Sqlite,
        MetadataDbProvider.Postgres,
        MetadataDbProvider.MySql,
        MetadataDbProvider.SqlServer,
        MetadataDbProvider.Oracle
    ];
}

/// <summary>
/// 首次部署引导向导中的元数据库结构化连接请求（严禁提交裸连接字符串）。
/// </summary>
public sealed class MetadataDatabaseSetupRequest
{
    /// <summary>
    /// 目标元数据库引擎类型（默认 <see cref="MetadataDbProvider.Sqlite"/>）。
    /// </summary>
    public MetadataDbProvider Provider { get; init; } = MetadataDbProvider.Sqlite;

    /// <summary>
    /// SQLite 文件路径（仅 <c>Sqlite</c> 生效，留空默认 <c>App_Data/synchronizer.db</c>，禁止路径穿越）。
    /// </summary>
    public string? SqliteFilePath { get; init; }

    /// <summary>
    /// 外置关系型元数据库主机名或 IP 地址。
    /// </summary>
    public string? Host { get; init; }

    /// <summary>
    /// 外置关系型元数据库端口（留空或 0 时按引擎自动采用 5432 / 3306 / 1433 / 1521）。
    /// </summary>
    public int? Port { get; init; }

    /// <summary>
    /// 外置元数据库名称或 Oracle Service Name。
    /// </summary>
    public string? DatabaseName { get; init; }

    /// <summary>
    /// 外置元数据库登录用户名。
    /// </summary>
    public string? Username { get; init; }

    /// <summary>
    /// 外置元数据库明文登录密码（服务端经 DataProtection 加密后写入 <c>bootstrap.json</c>，绝不明文落盘或回显）。
    /// </summary>
    public string? Password { get; init; }

    /// <summary>
    /// 是否强制启用 TLS/SSL 加密连接。
    /// </summary>
    public bool UseSsl { get; init; }

    /// <summary>
    /// 启用加密连接时是否信任服务端自签名证书（默认 <see langword="true"/>）。
    /// </summary>
    public bool TrustServerCertificate { get; init; } = true;
}

/// <summary>
/// 首次引导向导中测试目标元数据库连通性与初始化状态（<c>POST /api/auth/setup/test-database</c>）的响应载荷。
/// </summary>
public sealed class MetadataDatabaseTestResponse
{
    /// <summary>
    /// 目标元数据库是否连通成功。
    /// </summary>
    public bool IsSuccess { get; init; }

    /// <summary>
    /// 被探测的元数据库引擎类型。
    /// </summary>
    public MetadataDbProvider Provider { get; init; }

    /// <summary>
    /// 目标数据库服务端版本字符串（连通失败时为 <see langword="null"/>）。
    /// </summary>
    public string? ServerVersion { get; init; }

    /// <summary>
    /// 连接握手耗时（毫秒）。
    /// </summary>
    public long LatencyMs { get; init; }

    /// <summary>
    /// 目标数据库中是否已存在 <c>UserAccounts</c> 用户记录（为 <see langword="true"/> 时不可用于全新初始化）。
    /// </summary>
    public bool HasExistingUsers { get; init; }

    /// <summary>
    /// 连通失败时的脱敏诊断信息（已通过 <c>SecretRedactor</c> 擦除潜在口令）。
    /// </summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 首次部署初始化系统管理员账号的请求载荷（支持可选附带元数据库配置并执行免重启热切换）。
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

    /// <summary>
    /// 可选目标元数据库结构化配置；传入时自动完成建 9 表、加密落盘 <c>bootstrap.json</c> 与运行期免重启热切换，留空则沿用当前默认元数据库。
    /// </summary>
    public MetadataDatabaseSetupRequest? Database { get; init; }

    /// <summary>
    /// 是否以“接入已有历史元数据库”模式完成引导（默认 <see langword="false"/> 为全新初始化）：
    /// 设为 <see langword="true"/> 时，后端将校验 <see cref="Username"/> 与 <see cref="Password"/> 为目标历史库中已启用的系统管理员，
    /// 验证通过后直接执行幂等结构升级、落盘 <c>bootstrap.json</c> 并热切换接入，保留全部历史作业与数据源。
    /// </summary>
    public bool ConnectExistingDatabase { get; init; }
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
