namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 身份认证与会话配置选项，绑定至配置文件 <c>Auth</c> 节点。
/// </summary>
public sealed class AuthOptions
{
    /// <summary>
    /// 配置文件节点名称。
    /// </summary>
    public const string SectionName = "Auth";

    /// <summary>
    /// 默认会话有效时长（小时）。
    /// </summary>
    public const int DefaultSessionHours = 12;

    /// <summary>
    /// 会话有效时长最小允许值（小时）。
    /// </summary>
    public const int MinSessionHours = 1;

    /// <summary>
    /// 会话有效时长最大允许值（小时，30 天）。
    /// </summary>
    public const int MaxSessionHours = 720;

    /// <summary>
    /// 连续登录失败触发账号锁定的默认阈值。
    /// </summary>
    public const int DefaultMaxFailedLoginAttempts = 5;

    /// <summary>
    /// 账号触发防爆破锁定后的默认锁定时长（分钟）。
    /// </summary>
    public const int DefaultLockoutMinutes = 15;

    /// <summary>
    /// 会话有效时长（小时），默认 12 小时，允许范围 1..720。
    /// </summary>
    public int SessionHours { get; set; } = DefaultSessionHours;

    /// <summary>
    /// 连续登录失败触发锁定的最大次数（默认 5 次）。
    /// </summary>
    public int MaxFailedLoginAttempts { get; set; } = DefaultMaxFailedLoginAttempts;

    /// <summary>
    /// 防爆破锁定时长（分钟，默认 15 分钟）。
    /// </summary>
    public int LockoutMinutes { get; set; } = DefaultLockoutMinutes;

    /// <summary>
    /// 可选启动种子管理员用户名（用于容器部署或自动化测试；未配置时不自动创建默认账号）。
    /// </summary>
    public string? SeedAdminUsername { get; set; }

    /// <summary>
    /// 可选启动种子管理员初始密码（长度须满足 8..128；未配置时不硬编码弱密码）。
    /// </summary>
    public string? SeedAdminPassword { get; set; }

    /// <summary>
    /// 可选启动种子管理员展示名称。
    /// </summary>
    public string? SeedAdminDisplayName { get; set; }

    /// <summary>
    /// 获取经安全范围裁剪（1..720 小时）后的实际生效会话时长。
    /// </summary>
    public int EffectiveSessionHours => Math.Clamp(SessionHours, MinSessionHours, MaxSessionHours);

    /// <summary>
    /// 获取至少为 1 的实际生效最大失败登录次数阈值。
    /// </summary>
    public int EffectiveMaxFailedLoginAttempts => Math.Max(1, MaxFailedLoginAttempts);

    /// <summary>
    /// 获取至少为 1 分钟的实际生效防爆破锁定时长。
    /// </summary>
    public int EffectiveLockoutMinutes => Math.Max(1, LockoutMinutes);
}
