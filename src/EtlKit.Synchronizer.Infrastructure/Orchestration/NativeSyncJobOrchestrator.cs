using System.Collections.Concurrent;
using System.Threading.Channels;
using Cronos;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Infrastructure.Orchestration;

/// <summary>
/// 原生 .NET 同步作业编排器：基于 <see cref="Channel{T}"/> 有界队列、同作业防重入锁与 <see cref="CancellationTokenSource"/> 注册表管理作业生命周期。
/// </summary>
public sealed class NativeSyncJobOrchestrator : ISyncJobOrchestrator
{
    private const int DefaultQueueCapacity = 256;

    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;
    private readonly SyncRunExecutor _runExecutor;
    private readonly ILogger<NativeSyncJobOrchestrator> _logger;
    private readonly Channel<Guid> _runQueue;
    private readonly ConcurrentDictionary<Guid, ActiveRunControl> _activeRunControls = new();
    private readonly ConcurrentDictionary<Guid, Guid> _activeJobRuns = new();
    private volatile IReadOnlyList<ScheduledJobEntry> _schedules = [];

    /// <summary>
    /// 初始化 <see cref="NativeSyncJobOrchestrator"/> 实例。
    /// </summary>
    /// <param name="dbContextFactory">数据库上下文工厂。</param>
    /// <param name="runExecutor">单次同步分阶段执行器。</param>
    /// <param name="logger">日志记录器。</param>
    public NativeSyncJobOrchestrator(
        IDbContextFactory<SynchronizerDbContext> dbContextFactory,
        SyncRunExecutor runExecutor,
        ILogger<NativeSyncJobOrchestrator> logger)
        : this(dbContextFactory, runExecutor, logger, DefaultQueueCapacity)
    {
    }

    /// <summary>
    /// 供单元测试自定义队列容量的内部构造函数。
    /// </summary>
    internal NativeSyncJobOrchestrator(
        IDbContextFactory<SynchronizerDbContext> dbContextFactory,
        SyncRunExecutor runExecutor,
        ILogger<NativeSyncJobOrchestrator> logger,
        int queueCapacity)
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        ArgumentNullException.ThrowIfNull(runExecutor);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);

        _dbContextFactory = dbContextFactory;
        _runExecutor = runExecutor;
        _logger = logger;

        _runQueue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    /// <summary>
    /// 供后台宿主服务消费待执行 <c>RunId</c> 的有界通道读取端。
    /// </summary>
    internal ChannelReader<Guid> RunQueueReader => _runQueue.Reader;

    /// <summary>
    /// 立即触发一次指定同步作业并将其推入有界执行队列。
    /// </summary>
    /// <param name="syncJobId">同步作业主键。</param>
    /// <param name="triggerSource">触发来源标识（如 <c>Manual</c> 或 <c>Cron</c>）。</param>
    /// <param name="environmentKeyOverride">可选的临时运行环境覆盖 Key。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>已持久化的排队态 <see cref="SyncRun"/> 快照。</returns>
    public async Task<SyncRun> TriggerJobAsync(
        Guid syncJobId,
        string triggerSource = "Manual",
        string? environmentKeyOverride = null,
        CancellationToken ct = default)
    {
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);

        SyncJob? job = await db.SyncJobs
            .AsNoTracking()
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == syncJobId, ct)
            ?? throw new KeyNotFoundException($"SyncJob '{syncJobId}' was not found.");

        string effectiveEnvKey = !string.IsNullOrWhiteSpace(environmentKeyOverride)
            ? environmentKeyOverride.Trim()
            : job.EnvironmentKey;

        bool envExists = await db.EnvironmentProfiles
            .AsNoTracking()
            .AnyAsync(e => e.Key == effectiveEnvKey, ct);
        if (!envExists)
        {
            throw new ArgumentException($"Environment '{effectiveEnvKey}' does not exist.", nameof(environmentKeyOverride));
        }

        Guid runId = Guid.NewGuid();

        // 同作业防重入锁：同一 SyncJob 在同一时刻只允许一个活跃运行实例，防止影子临时表互踩与增量水位线竞争。
        if (!_activeJobRuns.TryAdd(syncJobId, runId))
        {
            Guid existingRunId = _activeJobRuns.GetValueOrDefault(syncJobId);
            throw new InvalidOperationException(
                $"SyncJob '{job.Name}' ({syncJobId}) already has an active run '{existingRunId}'.");
        }

        var control = new ActiveRunControl(syncJobId, new CancellationTokenSource());
        _activeRunControls[runId] = control;
        bool persistedToDb = false;

        try
        {
            List<SyncTableTask> enabledTasks = job.Tasks
                .Where(t => t.IsEnabled)
                .OrderBy(t => t.ExecutionStage)
                .ThenBy(t => t.SourceTable, StringComparer.OrdinalIgnoreCase)
                .ToList();

            DateTime nowUtc = DateTime.UtcNow;
            var run = new SyncRun
            {
                Id = runId,
                SyncJobId = job.Id,
                JobNameSnapshot = job.Name,
                EnvironmentKey = effectiveEnvKey,
                TriggerSource = string.IsNullOrWhiteSpace(triggerSource) ? "Manual" : triggerSource.Trim(),
                Status = SyncRunStatus.Queued,
                TotalTables = enabledTasks.Count,
                CreatedAtUtc = nowUtc,
                TableLogs = enabledTasks.Select(task => new SyncTableRunLog
                {
                    SyncRunId = runId,
                    SyncJobId = job.Id,
                    SyncTableTaskId = task.Id,
                    EnvironmentKey = effectiveEnvKey,
                    TriggerSource = string.IsNullOrWhiteSpace(triggerSource) ? "Manual" : triggerSource.Trim(),
                    ExecutionStage = task.ExecutionStage,
                    SourceTable = task.SourceKind == SyncSourceKind.CustomSql
                        ? (string.IsNullOrWhiteSpace(task.SourceTable) ? $"[SQL] {task.TargetTable}" : task.SourceTable)
                        : task.SourceKind == SyncSourceKind.HttpApi
                            ? (string.IsNullOrWhiteSpace(task.SourceTable) ? $"[API] {task.TargetTable}" : task.SourceTable)
                            : FormatQualifiedName(task.SourceSchema, task.SourceTable),
                    TargetTable = FormatQualifiedName(task.TargetSchema, task.TargetTable),
                    SyncMode = task.SyncMode,
                    Status = SyncRunStatus.Queued
                }).ToList()
            };

            db.SyncRuns.Add(run);
            await db.SaveChangesAsync(ct);
            persistedToDb = true;

            // 先尝试非阻塞入队；若队列已满，Cron 定时触发限制短超时快速失败防阻塞调度环，手动触发响应调用方取消令牌。
            if (!_runQueue.Writer.TryWrite(runId))
            {
                if (string.Equals(run.TriggerSource, "Cron", StringComparison.OrdinalIgnoreCase))
                {
                    using var cronEnqueueCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cronEnqueueCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await _runQueue.Writer.WriteAsync(runId, cronEnqueueCts.Token);
                }
                else
                {
                    await _runQueue.Writer.WriteAsync(runId, ct);
                }
            }

            _logger.LogInformation(
                "Enqueued SyncRun {RunId} for job '{JobName}' ({JobId}) via {TriggerSource} in environment '{Env}'.",
                runId, job.Name, job.Id, run.TriggerSource, effectiveEnvKey);

            return run;
        }
        catch (Exception ex)
        {
            // 入队从未成功，ProcessQueuedRunAsync 不会消费该 runId，因此此处可安全释放 CTS 并按 (jobId, runId) 原子移除防重入锁。
            if (_activeRunControls.TryRemove(runId, out ActiveRunControl? removedControl))
            {
                removedControl.Cts.Dispose();
            }

            _activeJobRuns.TryRemove(new KeyValuePair<Guid, Guid>(syncJobId, runId));

            // 补偿机制原因：若 SyncRun 已落库但入队被取消或失败，必须用 CancellationToken.None 将其终态化，
            // 避免数据库永久滞留 Queued 僵尸记录从而阻断后续删除或更新作业。
            if (persistedToDb)
            {
                await CompensateFailedEnqueueAsync(runId, ex);
            }

            throw;
        }
    }

    /// <summary>
    /// 向排队中或执行中的 <paramref name="syncRunId"/> 发送协作式取消信号，立即中断底层读写连接。
    /// </summary>
    /// <param name="syncRunId">待取消的运行实例 ID。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若运行实例处于排队或运行态且成功发出取消信号则返回 <see langword="true"/>。</returns>
    public async Task<bool> CancelRunAsync(Guid syncRunId, CancellationToken ct = default)
    {
        bool signaledInMemory = false;
        bool cancelledBeforeStart = false;
        Guid trackedJobId = Guid.Empty;

        if (_activeRunControls.TryGetValue(syncRunId, out ActiveRunControl? control))
        {
            trackedJobId = control.SyncJobId;

            // 单一释放所有权原因：此处绝不 Dispose CTS（统一由 ProcessQueuedRunAsync.finally 释放），仅发送协作取消信号，
            // 并通过原子状态机判定该运行是否尚未被工作协程认领执行，杜绝并发 Dispose 与误删新运行锁竞态。
            cancelledBeforeStart = control.TryMarkCancelledBeforeStart();
            try
            {
                await control.Cts.CancelAsync();
                signaledInMemory = true;
            }
            catch (ObjectDisposedException)
            {
                // 工作协程恰好在读取与取消之间完成收尾并释放了 CTS，忽略即可。
            }
        }

        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);
        SyncRun? run = await db.SyncRuns
            .Include(r => r.TableLogs)
            .FirstOrDefaultAsync(r => r.Id == syncRunId, ct);

        if (run is null)
        {
            return false;
        }

        if (run.Status == SyncRunStatus.Queued)
        {
            DateTime nowUtc = DateTime.UtcNow;
            run.Status = SyncRunStatus.Cancelled;
            run.FinishedAtUtc = nowUtc;
            run.ErrorSummary = "Cancelled while queued.";
            foreach (SyncTableRunLog log in run.TableLogs.Where(l => l.Status == SyncRunStatus.Queued))
            {
                log.Status = SyncRunStatus.Cancelled;
                log.FinishedAtUtc = nowUtc;
                log.ErrorSummary = run.ErrorSummary;
            }

            await db.SaveChangesAsync(ct);

            // 仅当确认本运行尚未启动（或内存中无活跃跟踪）时才提前释放本 runId 对应的作业防重入锁，允许用户立刻重新触发；
            // 使用 KeyValuePair 原子比对移除，绝不误伤同作业后续启动的新运行锁。
            if (cancelledBeforeStart || trackedJobId == Guid.Empty)
            {
                _activeJobRuns.TryRemove(new KeyValuePair<Guid, Guid>(run.SyncJobId, run.Id));
            }

            return true;
        }

        return signaledInMemory || run.Status == SyncRunStatus.Running;
    }

    /// <summary>
    /// 从持久化库热重载所有启用状态的 Cron 作业计划快照至内存调度环。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public async Task ReloadSchedulesAsync(CancellationToken ct = default)
    {
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);
        List<SyncJob> enabledCronJobs = await db.SyncJobs
            .AsNoTracking()
            .Where(j => j.IsEnabled && j.CronExpression != null && j.CronExpression != "")
            .ToListAsync(ct);

        DateTime nowUtc = DateTime.UtcNow;
        var entries = new List<ScheduledJobEntry>(enabledCronJobs.Count);

        foreach (SyncJob job in enabledCronJobs)
        {
            if (!CronScheduleParser.TryParseCron(job.CronExpression, out CronExpression? cron, out string? cronErr))
            {
                _logger.LogWarning("Skipping invalid Cron expression on SyncJob '{JobName}' ({JobId}): {Error}",
                    job.Name, job.Id, cronErr);
                continue;
            }

            if (!CronScheduleParser.TryResolveTimeZone(job.TimeZoneId, out TimeZoneInfo tz, out string? tzErr))
            {
                _logger.LogWarning("Invalid TimeZoneId '{Tz}' on SyncJob '{JobName}', falling back to UTC: {Error}",
                    job.TimeZoneId, job.Name, tzErr);
                tz = TimeZoneInfo.Utc;
            }

            DateTime? nextUtc = cron.GetNextOccurrence(nowUtc, tz, inclusive: false);
            entries.Add(new ScheduledJobEntry(job.Id, job.Name, cron, tz, nextUtc));
        }

        _schedules = entries;
        _logger.LogInformation("Reloaded {Count} active Cron job schedule(s).", entries.Count);
    }

    /// <summary>
    /// 返回当前所有处于排队或活跃执行中的 <see cref="SyncRun"/> ID 列表。
    /// </summary>
    public IReadOnlyCollection<Guid> GetActiveRunIds() =>
        _activeRunControls
            .Where(kv => !kv.Value.IsCancelledBeforeStart)
            .Select(kv => kv.Key)
            .ToArray();

    /// <summary>
    /// 判断指定作业当前是否存在正在排队或执行中的运行实例。
    /// </summary>
    /// <param name="syncJobId">同步作业 ID。</param>
    public bool IsJobActive(Guid syncJobId) => _activeJobRuns.ContainsKey(syncJobId);

    /// <summary>
    /// 获取当前内存态 Cron 调度表快照。
    /// </summary>
    internal IReadOnlyList<ScheduledJobEntry> GetSchedulesSnapshot() => _schedules;

    /// <summary>
    /// 供后台调度工作协程拉取并执行单个排队运行，由单一 <c>finally</c> 路径释放取消令牌与原子防重入锁。
    /// </summary>
    internal async Task ProcessQueuedRunAsync(Guid runId, CancellationToken hostStoppingToken)
    {
        if (!_activeRunControls.TryGetValue(runId, out ActiveRunControl? control))
        {
            Guid fallbackJobId;
            await using (SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None))
            {
                fallbackJobId = await db.SyncRuns
                    .AsNoTracking()
                    .Where(r => r.Id == runId)
                    .Select(r => r.SyncJobId)
                    .FirstOrDefaultAsync(CancellationToken.None);
            }

            if (fallbackJobId != Guid.Empty)
            {
                // 仅在锁值仍指向当前 runId 时移除，严禁抹除同作业后续启动的新运行锁。
                _activeJobRuns.TryRemove(new KeyValuePair<Guid, Guid>(fallbackJobId, runId));
            }

            return;
        }

        try
        {
            // 若在排队期间已被 CancelRunAsync 抢先取消，直接跳过执行并在 finally 中统一释放 CTS。
            if (!control.TryMarkStarted())
            {
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(control.Cts.Token, hostStoppingToken);
            await _runExecutor.ExecuteRunAsync(runId, linkedCts.Token);
        }
        finally
        {
            ReleaseRunTracking(runId, control.SyncJobId);
        }
    }

    private void ReleaseRunTracking(Guid runId, Guid syncJobId)
    {
        if (_activeRunControls.TryRemove(runId, out ActiveRunControl? control))
        {
            control.Cts.Dispose();
        }

        if (syncJobId != Guid.Empty)
        {
            _activeJobRuns.TryRemove(new KeyValuePair<Guid, Guid>(syncJobId, runId));
        }
    }

    private async Task CompensateFailedEnqueueAsync(Guid runId, Exception enqueueException)
    {
        try
        {
            DateTime nowUtc = DateTime.UtcNow;
            bool isCancelled = enqueueException is OperationCanceledException;
            SyncRunStatus terminalStatus = isCancelled ? SyncRunStatus.Cancelled : SyncRunStatus.Failed;
            string reason = isCancelled
                ? "Cancelled before run could be enqueued."
                : $"Failed to enqueue sync run: {enqueueException.Message}";

            await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);
            SyncRun? run = await db.SyncRuns
                .Include(r => r.TableLogs)
                .FirstOrDefaultAsync(r => r.Id == runId, CancellationToken.None);
            if (run is null || run.Status != SyncRunStatus.Queued)
            {
                return;
            }

            run.Status = terminalStatus;
            run.FinishedAtUtc = nowUtc;
            run.ErrorSummary = reason;
            foreach (SyncTableRunLog log in run.TableLogs.Where(l => l.Status == SyncRunStatus.Queued))
            {
                log.Status = terminalStatus;
                log.FinishedAtUtc = nowUtc;
                log.ErrorSummary = reason;
            }

            run.FailedTables = run.TableLogs.Count(l => l.Status == SyncRunStatus.Failed);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception compEx)
        {
            _logger.LogError(compEx, "Failed to compensate orphaned SyncRun {RunId} after enqueue error.", runId);
        }
    }

    private static string FormatQualifiedName(string? schema, string table) =>
        string.IsNullOrWhiteSpace(schema) ? table : $"{schema}.{table}";

    /// <summary>
    /// 单个活跃运行的取消令牌与启动/排队取消原子状态机，确保 CTS 仅在单一路径释放且无并发竞态。
    /// </summary>
    private sealed class ActiveRunControl(Guid syncJobId, CancellationTokenSource cts)
    {
        private const int PhaseQueued = 0;
        private const int PhaseStarted = 1;
        private const int PhaseCancelledBeforeStart = 2;

        private int _phase = PhaseQueued;

        public Guid SyncJobId { get; } = syncJobId;

        public CancellationTokenSource Cts { get; } = cts;

        public bool IsCancelledBeforeStart => Volatile.Read(ref _phase) == PhaseCancelledBeforeStart;

        public bool TryMarkStarted() =>
            Interlocked.CompareExchange(ref _phase, PhaseStarted, PhaseQueued) == PhaseQueued;

        public bool TryMarkCancelledBeforeStart() =>
            Interlocked.CompareExchange(ref _phase, PhaseCancelledBeforeStart, PhaseQueued) == PhaseQueued;
    }
}

/// <summary>
/// 内存中缓存的单个已启用作业 Cron 定时触发状态项。
/// </summary>
internal sealed class ScheduledJobEntry
{
    public ScheduledJobEntry(Guid jobId, string jobName, CronExpression cron, TimeZoneInfo timeZone, DateTime? nextOccurrenceUtc)
    {
        JobId = jobId;
        JobName = jobName;
        Cron = cron;
        TimeZone = timeZone;
        NextOccurrenceUtc = nextOccurrenceUtc;
    }

    public Guid JobId { get; }

    public string JobName { get; }

    public CronExpression Cron { get; }

    public TimeZoneInfo TimeZone { get; }

    public DateTime? NextOccurrenceUtc { get; set; }
}
