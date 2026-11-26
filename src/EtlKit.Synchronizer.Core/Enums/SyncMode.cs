using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 定义同步任务将源表行数据写入目标表的策略模式。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncMode
{
    /// <summary>
    /// 全量覆盖：先写入同结构影子临时表，全部批次落盘并完成序列校准后执行原子表置换切换（严禁在流式传输完成前直接清空正式目标表）。
    /// 无物理主键且未显式指定 <c>LogicalKeyColumns</c> 的源表仅允许使用此模式。
    /// </summary>
    FullOverwrite = 0,

    /// <summary>
    /// 增量追加：按参数化水位线拉取大于 <c>LastWatermarkValue</c> 的增量源数据，直接追加写入目标表。
    /// </summary>
    IncrementalAppend = 1,

    /// <summary>
    /// 增量合并（Upsert）：拉取源数据（支持可选水位线过滤），按物理主键或逻辑主键幂等插入/更新至目标表。
    /// </summary>
    IncrementalUpsert = 2
}
