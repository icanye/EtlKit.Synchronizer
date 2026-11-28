using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 系统用户账号领域实体，记录角色、启用状态、PBKDF2 密码哈希与防爆破锁定状态。
/// </summary>
public sealed class UserAccount
{
    /// <summary>
    /// 用户唯一主键 ID。
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// 登录用户名（仅允许字母、数字及 <c>.</c>、<c>_</c>、<c>-</c>，长度 3..64）。
    /// </summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// 归一化后的小写用户名，用于在 SQLite 中建立大小写不敏感唯一索引。
    /// </summary>
    public string NormalizedUsername { get; set; } = string.Empty;

    /// <summary>
    /// 页面展示名称。
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 使用 PBKDF2-SHA256 派生的加盐密码哈希（格式：<c>v1$100000$&lt;saltB64&gt;$&lt;hashB64&gt;</c>），绝不存明文。
    /// </summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>
    /// 用户所属 RBAC 角色。
    /// </summary>
    public UserRole Role { get; set; } = UserRole.Viewer;

    /// <summary>
    /// 是否启用该账号；禁用后立即拒绝认证并吊销所有既有会话。
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 是否要求用户在下次登录后强制修改密码（如管理员重置密码后默认置为 <see langword="true"/>）。
    /// </summary>
    public bool MustChangePassword { get; set; }

    /// <summary>
    /// 连续登录失败计数；达到阈值后触发临时锁定，登录成功或密码重置后清零。
    /// </summary>
    public int FailedLoginAttempts { get; set; }

    /// <summary>
    /// 账号防爆破锁定截止时间（UTC）；为空或早于当前时间表示未锁定。
    /// </summary>
    public DateTime? LockoutEndUtc { get; set; }

    /// <summary>
    /// 账号创建时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 账号最近修改时间（UTC）。
    /// </summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 账号最近一次成功登录时间（UTC）。
    /// </summary>
    public DateTime? LastLoginAtUtc { get; set; }
}
