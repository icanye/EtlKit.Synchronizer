using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 单表 <c>EtlKit</c> 批次同步管道运行器契约：串联源表探查、<see cref="ISchemaSynchronizer"/> 目标表结构准备、
/// <see cref="IDbSourceReader"/> 批次提取、跨库值归一化与水位线追踪，以及 <see cref="IDbTargetWriter"/> 批量落盘。
/// </summary>
public interface ISyncPipelineRunner
{
    /// <summary>
    /// 在 <paramref name="source"/> 与 <paramref name="target"/> 之间执行 <paramref name="task"/> 的端到端有界流式同步管道。
    /// </summary>
    /// <param name="source">源库安全连接上下文。</param>
    /// <param name="target">目标库安全连接上下文。</param>
    /// <param name="task">当前表同步任务配置。</param>
    /// <param name="onProgress">可选的批次提交进度回调。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>单表端到端同步执行汇总结果。</returns>
    Task<TableSyncResult> ExecuteTableSyncAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        Action<SyncBatchProgress>? onProgress = null,
        CancellationToken ct = default);
}
