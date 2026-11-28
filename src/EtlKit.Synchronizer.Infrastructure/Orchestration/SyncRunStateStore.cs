using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Infrastructure.Orchestration;

/// <summary>
/// 同步运行期状态与水位线持久化存储组件：每次读写均通过 <see cref="IDbContextFactory{TContext}"/> 创建独立瞬时上下文，保障并发线程隔离。
/// </summary>
public sealed class SyncRunStateStore
{
    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;

    /// <summary>
    /// 初始化 <see cref="SyncRunStateStore"/> 实例。
    /// </summary>
    /// <param name="dbContextFactory">数据库上下文工厂。</param>
    public SyncRunStateStore(IDbContextFactory<SynchronizerDbContext> dbContextFactory)
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        _dbContextFactory = dbContextFactory;
    }

    /// <summary>
    /// 加载运行启动所需的作业、环境及数据源只读快照，并将运行状态原子切换至 <see cref="SyncRunStatus.Running"/>。
    /// </summary>
    internal async Task<RunExecutionSnapshot?> InitializeRunningStateAsync(Guid runId, bool cancelRequested)
    {
        // 并发隔离原因：后台编排线程绝不持有长生命周期 DbContext，每次状态切面独立创建并释放短连接上下文。
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);

        SyncRun? run = await db.SyncRuns
            .Include(r => r.TableLogs)
            .FirstOrDefaultAsync(r => r.Id == runId, CancellationToken.None);

        if (run is null || run.Status is SyncRunStatus.Cancelled or SyncRunStatus.Succeeded or SyncRunStatus.Failed)
        {
            return null;
        }

        if (cancelRequested)
        {
            DateTime cancelUtc = DateTime.UtcNow;
            run.Status = SyncRunStatus.Cancelled;
            run.FinishedAtUtc = cancelUtc;
            run.ErrorSummary = "Cancelled before execution started.";
            foreach (SyncTableRunLog log in run.TableLogs.Where(l => l.Status == SyncRunStatus.Queued))
            {
                log.Status = SyncRunStatus.Cancelled;
                log.FinishedAtUtc = cancelUtc;
                log.ErrorSummary = run.ErrorSummary;
            }

            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }

        SyncJob? job = await db.SyncJobs
            .AsNoTracking()
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == run.SyncJobId, CancellationToken.None);

        if (job is null)
        {
            run.Status = SyncRunStatus.Failed;
            run.FinishedAtUtc = DateTime.UtcNow;
            run.ErrorSummary = $"SyncJob '{run.SyncJobId}' no longer exists.";
            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }

        EnvironmentProfile? environment = await db.EnvironmentProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Key == run.EnvironmentKey, CancellationToken.None);

        HashSet<Guid> dsIds = job.Tasks
            .Where(t => t.IsEnabled)
            .SelectMany(t => new[] { t.SourceDataSourceId, t.TargetDataSourceId })
            .ToHashSet();

        Dictionary<Guid, DataSourceProfile> dataSources = await db.DataSourceProfiles
            .AsNoTracking()
            .Where(d => dsIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, CancellationToken.None);

        Dictionary<Guid, Guid> taskLogIds = run.TableLogs.ToDictionary(l => l.SyncTableTaskId, l => l.Id);

        DateTime nowUtc = DateTime.UtcNow;
        run.Status = SyncRunStatus.Running;
        run.StartedAtUtc = nowUtc;
        run.LastHeartbeatUtc = nowUtc;
        await db.SaveChangesAsync(CancellationToken.None);

        return new RunExecutionSnapshot(job, environment, dataSources, taskLogIds);
    }

    /// <summary>
    /// 将单表日志标记为运行中，并在发生瞬态重试时记录当前尝试次数与上次错误提示。
    /// </summary>
    public async Task MarkTableRunningAsync(Guid logId, int attemptCount, string? retryNote = null)
    {
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        SyncTableRunLog? log = await db.SyncTableRunLogs.FirstOrDefaultAsync(l => l.Id == logId);
        if (log is null)
        {
            return;
        }

        DateTime nowUtc = DateTime.UtcNow;
        log.Status = SyncRunStatus.Running;
        log.AttemptCount = attemptCount;
        log.StartedAtUtc ??= nowUtc;
        log.LastHeartbeatUtc = nowUtc;
        log.RowsRead = 0;
        log.RowsWritten = 0;
        log.BatchesProcessed = 0;
        if (!string.IsNullOrWhiteSpace(retryNote))
        {
            log.DiagnosticExcerpt = $"Retry #{attemptCount - 1}: {retryNote}";
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// 刷新单表与父运行实例的批次写入进度和最近心跳时间戳。
    /// </summary>
    public async Task PersistBatchHeartbeatAsync(Guid runId, Guid logId, SyncBatchProgress progress)
    {
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        SyncTableRunLog? log = await db.SyncTableRunLogs.FirstOrDefaultAsync(l => l.Id == logId);
        if (log is not null && log.Status == SyncRunStatus.Running)
        {
            log.RowsWritten = progress.CumulativeRowsWritten;
            log.BatchesProcessed = (int)progress.BatchSequence;
            log.LastHeartbeatUtc = progress.TimestampUtc;
        }

        SyncRun? run = await db.SyncRuns.FirstOrDefaultAsync(r => r.Id == runId);
        if (run is not null && run.Status == SyncRunStatus.Running)
        {
            run.LastHeartbeatUtc = progress.TimestampUtc;
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// 在单表所有批次与目标自增序列校准全部完成后，原子提交最新增量水位线与成功日志。
    /// </summary>
    public async Task PersistTableSuccessAndWatermarkAsync(
        SyncTableTask taskSnapshot,
        Guid logId,
        TableSyncResult result,
        string? sourceSecret,
        string? targetSecret)
    {
        DateTime nowUtc = DateTime.UtcNow;
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);

        // 水位线延迟提交硬护栏：仅在整表落盘与序列高水位校准全部成功且库中 WatermarkColumn 未发生变更时才推进 LastWatermarkValue，
        // 杜绝中途异常漏采或并发编辑修改水位线列后将旧列值写回新列。
        if (!string.IsNullOrWhiteSpace(taskSnapshot.WatermarkColumn) &&
            !string.IsNullOrWhiteSpace(result.NewWatermarkValue))
        {
            SyncTableTask? persistedTask = await db.SyncTableTasks.FirstOrDefaultAsync(t => t.Id == taskSnapshot.Id);
            if (persistedTask is not null &&
                string.Equals(
                    persistedTask.WatermarkColumn?.Trim(),
                    taskSnapshot.WatermarkColumn.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                persistedTask.LastWatermarkValue = result.NewWatermarkValue;
            }
        }

        SyncTableRunLog? log = await db.SyncTableRunLogs.FirstOrDefaultAsync(l => l.Id == logId);
        if (log is not null)
        {
            log.Status = SyncRunStatus.Succeeded;
            log.RowsRead = result.RowsRead;
            log.RowsWritten = result.RowsWritten;
            log.BatchesProcessed = result.BatchesProcessed;
            log.NewWatermarkValue = result.NewWatermarkValue;
            log.AutoIncrementReseededTo = result.AutoIncrementReseededTo;
            log.FinishedAtUtc = nowUtc;
            log.LastHeartbeatUtc = nowUtc;
            log.ErrorSummary = null;
            log.DiagnosticExcerpt = SecretRedactor.Redact(result.DiagnosticExcerpt, 8192, sourceSecret, targetSecret);
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// 记录单表终态失败或取消状态及脱敏后的诊断摘要。
    /// </summary>
    public async Task MarkTableTerminalFailureAsync(
        Guid logId,
        SyncRunStatus status,
        string? errorSummary,
        string? diagnosticExcerpt)
    {
        DateTime nowUtc = DateTime.UtcNow;
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        SyncTableRunLog? log = await db.SyncTableRunLogs.FirstOrDefaultAsync(l => l.Id == logId);
        if (log is null)
        {
            return;
        }

        log.Status = status;
        log.FinishedAtUtc = nowUtc;
        log.LastHeartbeatUtc = nowUtc;
        log.ErrorSummary = errorSummary;
        log.DiagnosticExcerpt = diagnosticExcerpt;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// 当前置阶段失败阻断后续依赖阶段时，将后续阶段尚未启动的任务标记为跳过取消。
    /// </summary>
    public async Task MarkStageTasksSkippedAsync(
        IEnumerable<SyncTableTask> tasks,
        IReadOnlyDictionary<Guid, Guid> taskLogIds,
        string reason)
    {
        List<Guid> ids = tasks
            .Where(t => taskLogIds.ContainsKey(t.Id))
            .Select(t => taskLogIds[t.Id])
            .ToList();

        if (ids.Count == 0)
        {
            return;
        }

        DateTime nowUtc = DateTime.UtcNow;
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        List<SyncTableRunLog> logs = await db.SyncTableRunLogs.Where(l => ids.Contains(l.Id)).ToListAsync();
        foreach (SyncTableRunLog log in logs.Where(l => l.Status == SyncRunStatus.Queued))
        {
            log.Status = SyncRunStatus.Cancelled;
            log.FinishedAtUtc = nowUtc;
            log.ErrorSummary = reason;
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// 聚合所有子表运行日志指标并收口父级 <see cref="SyncRun"/> 最终状态。
    /// </summary>
    public async Task FinalizeRunSummaryAsync(Guid runId, bool wasCancelled)
    {
        DateTime nowUtc = DateTime.UtcNow;
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        SyncRun? run = await db.SyncRuns
            .Include(r => r.TableLogs)
            .FirstOrDefaultAsync(r => r.Id == runId);

        if (run is null)
        {
            return;
        }

        foreach (SyncTableRunLog pending in run.TableLogs.Where(l => l.Status is SyncRunStatus.Queued or SyncRunStatus.Running))
        {
            pending.Status = wasCancelled ? SyncRunStatus.Cancelled : SyncRunStatus.Failed;
            pending.FinishedAtUtc = nowUtc;
            pending.ErrorSummary ??= wasCancelled ? "Cancelled before table task completed." : "Terminated unexpectedly.";
        }

        int succeeded = run.TableLogs.Count(l => l.Status == SyncRunStatus.Succeeded);
        int failed = run.TableLogs.Count(l => l.Status == SyncRunStatus.Failed);

        run.SucceededTables = succeeded;
        run.FailedTables = failed;
        run.RowsRead = run.TableLogs.Sum(l => l.RowsRead);
        run.RowsWritten = run.TableLogs.Sum(l => l.RowsWritten);
        run.BatchesProcessed = run.TableLogs.Sum(l => l.BatchesProcessed);
        run.FinishedAtUtc = nowUtc;
        run.LastHeartbeatUtc = nowUtc;

        if (wasCancelled)
        {
            run.Status = SyncRunStatus.Cancelled;
            run.ErrorSummary ??= "Run cancelled by request.";
        }
        else if (failed == 0)
        {
            run.Status = SyncRunStatus.Succeeded;
            run.ErrorSummary = null;
        }
        else if (succeeded > 0)
        {
            run.Status = SyncRunStatus.PartiallyFailed;
            run.ErrorSummary = $"{failed} of {run.TotalTables} table task(s) failed.";
        }
        else
        {
            run.Status = SyncRunStatus.Failed;
            run.ErrorSummary = run.TableLogs.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.ErrorSummary))?.ErrorSummary
                ?? "All table tasks failed.";
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }
}

/// <summary>
/// 单次作业运行启动期的不可变配置快照。
/// </summary>
internal sealed record RunExecutionSnapshot(
    SyncJob Job,
    EnvironmentProfile? Environment,
    IReadOnlyDictionary<Guid, DataSourceProfile> DataSources,
    IReadOnlyDictionary<Guid, Guid> TaskLogIds);
