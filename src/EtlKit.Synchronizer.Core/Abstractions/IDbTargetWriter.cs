using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 目标数据库高吞吐批量写入器契约：负责消费归一化后的 <see cref="RowBatch"/> 流，严格保真源端主键与自增列值，
/// 在 <see cref="SyncMode.FullOverwrite"/> 模式下执行影子临时表原子置换切换，并在提交后校准目标表自增序列高水位。
/// 在 DI 容器中按 <see cref="DbEngine"/> 注册为无状态键控单例。
/// </summary>
public interface IDbTargetWriter
{
    /// <summary>当前写入器负责的目标数据库引擎类型。</summary>
    DbEngine Engine { get; }

    /// <summary>
    /// 将异步批次流 <paramref name="batches"/> 批量写入 <paramref name="target"/>，每提交一批触发 <paramref name="onProgress"/> 回调，
    /// 并在全部完成后返回包含写入总行数与自增序列重置高水位的 <see cref="TargetWriteSummary"/>。
    /// </summary>
    /// <param name="target">目标库安全连接上下文。</param>
    /// <param name="task">当前表同步任务配置。</param>
    /// <param name="targetSchema">目标表生效的结构元数据。</param>
    /// <param name="batches">待写入的归一化微批次异步流。</param>
    /// <param name="onProgress">可选的单批次提交完成进度回调（用于刷新运行心跳与实时计数）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>目标端批量写入与序列校准结果汇总。</returns>
    Task<TargetWriteSummary> WriteBatchesAsync(
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress = null,
        CancellationToken ct = default);
}
