using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 数据源共享可见性与使用边界枚举，用于区分私有数据源与管理员发布的公共基建数据源。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DataSourceShareScope
{
    /// <summary>
    /// 私有数据源：仅系统管理员与数据源所有者可见并可读写使用。
    /// </summary>
    Private = 0,

    /// <summary>
    /// 公共只读数据源：所有运维操作员可见并可用于探查表结构、预演 DDL 及作为同步源端，但禁止作为同步目标端、禁止修改或删除。
    /// </summary>
    SharedReadOnly = 1,

    /// <summary>
    /// 公共读写数据源：所有运维操作员可见并可同时作为同步源端或目标端使用，但仅系统管理员或所有者可修改配置或删除。
    /// </summary>
    SharedReadWrite = 2
}
