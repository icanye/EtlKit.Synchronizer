using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 控制数据流式同步开始前如何校验、自动创建或演进目标表 DDL 结构。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SchemaSyncPolicy
{
    /// <summary>
    /// 要求目标表已存在且结构兼容，不自动执行任何建表或改表 DDL。
    /// </summary>
    RequireExisting = 0,

    /// <summary>
    /// 若目标表不存在则自动建表（同构引擎无损克隆原生 DDL，异构引擎按 5x5 规范映射建表），但不修改已存在的目标表结构。
    /// </summary>
    CreateIfMissing = 1,

    /// <summary>
    /// 若目标表不存在则自动建表；若已存在则自动执行非破坏性增量 DDL（如 <c>ADD COLUMN</c>、非键字符串列安全扩宽），
    /// 同时拦截并阻断删列、缩窄精度、变更主键等破坏性差异。
    /// </summary>
    AutoSyncSafeAdditive = 2
}
