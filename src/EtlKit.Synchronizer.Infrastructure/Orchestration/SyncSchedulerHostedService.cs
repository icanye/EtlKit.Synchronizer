using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Infrastructure.Orchestration;

/// <summary>
/// 后台常驻调度与执行宿主服务：驱动 <c>Cronos</c> 定时评估环与 <see cref="NativeSyncJobOrchestrator"/> 有界队列消费池。
/// </summary>
public sealed class SyncSchedulerHostedService : BackgroundService
{
    private const int MaxConcurrentJobRuns = 4;

    private readonly NativeSyncJobOrchestrator _orchestrator;
    private readonly ILogger<SyncSchedulerHostedService> _logger;

    /// <summary>
    /// 初始化 <see cref="SyncSchedulerHostedService"/> 实例。
    /// </summary>
    /// <param name="orchestrator">原生同步作业编排器。</param>
    /// <param name="logger">日志记录器。</param>
    public SyncSchedulerHostedService(
        NativeSyncJobOrchestrator orchestrator,
        ILogger<SyncSchedulerHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(logger);
        _orchestrator = orchestrator;
        _logger = logger;
    }

    /// <summary>
    /// 启动 Cron 周期定时器与多路有界队列工作协程，并在宿主停机时优雅等待在途任务收尾。
    /// </summary>
    /// <param name="stoppingToken">宿主停机取消令牌。</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _orchestrator.ReloadSchedulesAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Initial Cron schedule load failed; schedules will reload on next mutation.");
        }

        Task cronLoopTask = RunCronTimerLoopAsync(stoppingToken);
        Task[] workerTasks = Enumerable
            .Range(0, MaxConcurrentJobRuns)
            .Select(_ => ConsumeRunQueueAsync(stoppingToken))
            .ToArray();

        await Task.WhenAll([cronLoopTask, .. workerTasks]);
    }

    private async Task RunCronTimerLoopAsync(CancellationToken stoppingToken)
    {
        // 使用 1 秒粒度的 PeriodicTimer 同时兼容 5 段分钟级与 6 段秒级 Cron 表达式；
        // 由于计划表缓存在内存中仅做 DateTime 比较，空闲滴答完全不产生 SQLite I/O。
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                DateTime nowUtc = DateTime.UtcNow;
                IReadOnlyList<ScheduledJobEntry> schedules = _orchestrator.GetSchedulesSnapshot();

                foreach (ScheduledJobEntry entry in schedules)
                {
                    if (entry.NextOccurrenceUtc is null || nowUtc < entry.NextOccurrenceUtc.Value)
                    {
                        continue;
                    }

                    entry.NextOccurrenceUtc = entry.Cron.GetNextOccurrence(nowUtc, entry.TimeZone, inclusive: false);

                    if (_orchestrator.IsJobActive(entry.JobId))
                    {
                        _logger.LogWarning(
                            "Skipping scheduled Cron trigger for SyncJob '{JobName}' ({JobId}) because previous run is still active.",
                            entry.JobName, entry.JobId);
                        continue;
                    }

                    try
                    {
                        await _orchestrator.TriggerJobAsync(entry.JobId, triggerSource: "Cron", ct: stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Failed to enqueue scheduled Cron run for SyncJob '{JobName}' ({JobId}).",
                            entry.JobName, entry.JobId);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 宿主优雅停机，正常退出定时循环。
        }
    }

    private async Task ConsumeRunQueueAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (Guid runId in _orchestrator.RunQueueReader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await _orchestrator.ProcessQueuedRunAsync(runId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // 单任务异常隔离原因：BackgroundService 未捕获异常默认按 StopHost 策略关闭整个 API 进程，
                    // 因此必须在工作协程循环内捕获并记录单次运行的意外异常，保障宿主与其他作业持续可用。
                    _logger.LogError(ex, "Unhandled exception while processing queued SyncRun {RunId}; worker loop will continue.", runId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 宿主停机取消读取通道，正常退出消费循环。
        }
    }
}
