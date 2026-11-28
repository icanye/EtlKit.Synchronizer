namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 服务端可即时吊销的不透明 Bearer Token 会话记录；仅持久化 Token 的 SHA-256 摘要，严禁落盘明文凭据。
/// </summary>
public sealed class AuthSession
{
    /// <summary>
    /// 会话唯一主键 ID。
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// 会话归属的用户主键 ID（关联 <see cref="UserAccount.Id"/>）。
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// 不透明 Bearer Token 明文经 SHA-256 计算得到的小写十六进制哈希，用于安全索引与零明文落盘校验。
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// 会话签发时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 会话过期时间（UTC）。
    /// </summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// 会话最近一次通过认证的时间（UTC，用于节流更新活跃度）。
    /// </summary>
    public DateTime? LastUsedAtUtc { get; set; }

    /// <summary>
    /// 会话被主动吊销的时间（UTC）；非空即表示会话已立即失效。
    /// </summary>
    public DateTime? RevokedAtUtc { get; set; }
}
