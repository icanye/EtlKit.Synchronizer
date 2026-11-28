using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 同步作业显式共享授权级别枚举（落盘于 <c>SyncJobGrants</c> 表）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncJobGrantPermission
{
    /// <summary>
    /// 只读查看授权：允许查看指定作业配置、子表映射摘要及对应运行监控与脱敏诊断日志，禁止触发、启停、取消或编辑。
    /// </summary>
    ReadOnly = 0,

    /// <summary>
    /// 运维替班授权：仅对 <c>Operator</c> 生效，允许查看作业并执行手动触发、取消运行及启停 Cron 调度；
    /// 不可修改表结构/数据源绑定、不可删除、不可再转授，且绝不传递原创建者私有数据源的引用权。
    /// </summary>
    Operate = 1
}
