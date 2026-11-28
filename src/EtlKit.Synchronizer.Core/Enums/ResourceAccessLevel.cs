using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 当前登录用户对特定数据源或同步作业实际生效的有效访问级别，供后端统一裁决与前端精细控制按钮可用态。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ResourceAccessLevel
{
    /// <summary>
    /// 只读访问：仅可查看作业/运行记录，或将公共只读数据源用作同步源端。
    /// </summary>
    ReadOnly = 0,

    /// <summary>
    /// 操作/替班访问：对共享作业可执行触发、启停与取消运行；对公共读写数据源可同时用作源端与目标端（不可修改或删除配置）。
    /// </summary>
    Operate = 1,

    /// <summary>
    /// 资源所有者权限：拥有完整编辑、删除以及对自有作业进行成员授权管理的能力。
    /// </summary>
    Owner = 2,

    /// <summary>
    /// 系统管理员全局权限：拥有全站全部资源的无限制查看、编辑、删除、共享配置与所有权过户权限。
    /// </summary>
    Admin = 3
}
