using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 原生 .NET 同步作业编排与调度器契约：负责管理手动与 Cron 定时触发、有界队列排队、
/// 按 <see cref="SyncTableTask.ExecutionStage"/> 分阶段并发执行、Polly 瞬态重试、心跳续约以及协同取消。
/// </summary>
public interface ISyncJobOrchestrator
{
    /// <summary>
    /// 立即将指定 <paramref name="syncJobId"/> 入队触发一次运行，并返回创建的 <see cref="SyncRun"/> 初始快照。
    /// </summary>
    /// <param name="syncJobId">待触发的同步作业 ID。</param>
    /// <param name="triggerSource">触发来源标签（默认 <c>"Manual"</c>）。</param>
    /// <param name="environmentKeyOverride">可选的临时环境键覆盖值（为空时使用作业默认环境）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>入队生成的运行记录快照。</returns>
    Task<SyncRun> TriggerJobAsync(
        Guid syncJobId,
        string triggerSource = "Manual",
        string? environmentKeyOverride = null,
        CancellationToken ct = default);

    /// <summary>
    /// 向正在排队或执行中的 <paramref name="syncRunId"/> 发送协同取消信号。
    /// </summary>
    /// <param name="syncRunId">待取消的作业运行 ID。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若找到对应活跃运行并成功触发取消信号则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    Task<bool> CancelRunAsync(Guid syncRunId, CancellationToken ct = default);

    /// <summary>
    /// 从持久化存储重新加载所有已启用作业的 Cron 调度计划至内存定时器。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    Task ReloadSchedulesAsync(CancellationToken ct = default);

    /// <summary>
    /// 获取当前所有处于排队中或运行中的活跃 <see cref="SyncRun.Id"/> 集合。
    /// </summary>
    /// <returns>活跃运行 ID 只读集合。</returns>
    IReadOnlyCollection<Guid> GetActiveRunIds();
}
