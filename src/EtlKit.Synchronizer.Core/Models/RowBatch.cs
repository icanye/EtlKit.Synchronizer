namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 在 <c>IDbSourceReader</c>、<c>EtlKit</c> 归一化管道块与 <c>IDbTargetWriter</c> 之间流转的有界内存微批次载荷。
/// 同时受行数上限（<see cref="SyncTableTask.BatchSize"/>）与字节预算上限（<see cref="SyncTableTask.MaxBatchBytes"/>）双重约束，避免逐行 <c>ExpandoObject</c> 分配与全表加载 OOM。
/// </summary>
public sealed class RowBatch
{
    /// <summary>初始化一个新的 <see cref="RowBatch"/> 有界批次实例。</summary>
    /// <param name="columns">与每行 <c>object?[]</c> 数组下标严格对齐的列元数据列表。</param>
    /// <param name="rows">当前微批次承载的行数据集合（SQL <c>NULL</c> 统一表示为 <see langword="null"/>，不使用 <see cref="DBNull"/>）。</param>
    /// <param name="batchSequence">单表运行内从 1 开始单调递增的批次序号（用于生成 Doris 确定性幂等 <c>label</c>）。</param>
    /// <param name="estimatedBytes">当前微批次所有行载荷的估算内存占用字节数。</param>
    public RowBatch(
        IReadOnlyList<ColumnSchema> columns,
        IReadOnlyList<object?[]> rows,
        long batchSequence,
        long estimatedBytes)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        Columns = columns;
        Rows = rows;
        BatchSequence = batchSequence;
        EstimatedBytes = estimatedBytes;
    }

    /// <summary>与每行数组槽位严格按序对应的列结构元数据。</summary>
    public IReadOnlyList<ColumnSchema> Columns { get; }

    /// <summary>当前批次的行数据集合（空值统一为 <see langword="null"/>）。</summary>
    public IReadOnlyList<object?[]> Rows { get; }

    /// <summary>
    /// 单表同步运行内从 1 开始单调递增的批次序号。
    /// 在网络重试或 Doris BE 地址回退时用于构造确定性 Stream Load <c>label</c> 以保证批次级幂等。
    /// </summary>
    public long BatchSequence { get; }

    /// <summary>当前批次估算的内存字节大小。</summary>
    public long EstimatedBytes { get; }

    /// <summary>当前批次包含的总行数。</summary>
    public int RowCount => Rows.Count;
}

/// <summary>
/// 目标写入器每成功提交一个 <see cref="RowBatch"/> 后向外回调报告的实时进度快照。
/// </summary>
public sealed class SyncBatchProgress
{
    /// <summary>刚刚完成写入的批次序号（对应 <see cref="RowBatch.BatchSequence"/>）。</summary>
    public long BatchSequence { get; init; }

    /// <summary>本批次实际写入的行数。</summary>
    public int BatchRows { get; init; }

    /// <summary>当前表任务截至本批次累计已写入的总行数。</summary>
    public long CumulativeRowsWritten { get; init; }

    /// <summary>本批次估算的载荷字节数。</summary>
    public long EstimatedBatchBytes { get; init; }

    /// <summary>本批次完成提交的 UTC 时间戳（供编排器刷新 <c>LastHeartbeatUtc</c> 心跳）。</summary>
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// <c>IDbTargetWriter.WriteBatchesAsync</c> 在整张表所有批次落盘、影子表切换及序列重置完成后返回的写入汇总结果。
/// </summary>
public sealed class TargetWriteSummary
{
    /// <summary>成功提交至目标表的总行数。</summary>
    public long RowsWritten { get; init; }

    /// <summary>累计处理的 <see cref="RowBatch"/> 批次总数。</summary>
    public int BatchesProcessed { get; init; }

    /// <summary>
    /// 同步完成后目标表自增序列被校准到的高水位值（如通过 <c>DBCC CHECKIDENT</c>、三参数 <c>setval</c>、
    /// Oracle <c>START WITH LIMIT VALUE</c> 或 MySQL <c>ALTER TABLE AUTO_INCREMENT</c> 重置后的值）。
    /// </summary>
    public long? AutoIncrementReseededTo { get; init; }

    /// <summary>本次实际采用的写入通道或自适应策略说明（例如 <c>MySqlMultiRowInsertFallback</c>、<c>DorisStreamLoad:FeHostRewrite</c>）。</summary>
    public string? AdaptiveStrategyUsed { get; init; }

    /// <summary>写入过程中记录的非致命告警信息列表。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// <c>ISyncPipelineRunner.ExecuteTableSyncAsync</c> 完成单表端到端同步后返回的综合结果。
/// </summary>
public sealed class TableSyncResult
{
    /// <summary>从源表累计读取的总行数。</summary>
    public long RowsRead { get; init; }

    /// <summary>成功写入目标表的总行数。</summary>
    public long RowsWritten { get; init; }

    /// <summary>流经 <c>EtlKit</c> 批次管道的总批次数。</summary>
    public int BatchesProcessed { get; init; }

    /// <summary>全表成功落盘并完成序列校准后提取的新水位线值（仅在配置了 <see cref="SyncTableTask.WatermarkColumn"/> 且读取到数据时非空）。</summary>
    public string? NewWatermarkValue { get; init; }

    /// <summary>目标表自增列序列重置后的高水位值（若目标表存在自增列）。</summary>
    public long? AutoIncrementReseededTo { get; init; }

    /// <summary>数据流转前评估并应用的表结构同步计划。</summary>
    public SchemaSyncPlan? SchemaPlan { get; init; }

    /// <summary>汇总自适应回退路径、DDL 变更或异常上下文的脱敏诊断摘要。</summary>
    public string? DiagnosticExcerpt { get; init; }
}
