using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 同步作业显式共享授权记录（对应 SQLite 第 9 张表 <c>SyncJobGrants</c>），
/// 用于向指定 <c>Operator</c> 授予运维替班权或向指定 <c>Viewer</c> 授予单作业只读观察权。
/// </summary>
public sealed class SyncJobGrant
{
    /// <summary>被授权的同步作业主键标识。</summary>
    public Guid SyncJobId { get; set; }

    /// <summary>接收授权的用户主键标识。</summary>
    public Guid UserId { get; set; }

    /// <summary>授予的作业权限级别（运行期强制按 <c>min(UserRole, Permission)</c> 对 <c>Viewer</c> 封顶为只读）。</summary>
    public SyncJobGrantPermission Permission { get; set; } = SyncJobGrantPermission.ReadOnly;

    /// <summary>执行本次授权操作的管理员或作业所有者用户 ID（可选，供审计溯源）。</summary>
    public Guid? GrantedByUserId { get; set; }

    /// <summary>授权创建或最近更新的时间（UTC）。</summary>
    public DateTime GrantedAtUtc { get; set; } = DateTime.UtcNow;
}
