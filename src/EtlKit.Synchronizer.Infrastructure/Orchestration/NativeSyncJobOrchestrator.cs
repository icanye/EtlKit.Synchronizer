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
    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;
    private readonly SyncRunExecutor _runExecutor;
    private readonly ILogger<NativeSyncJobOrchestrator> _logger;
    private readonly Channel<Guid> _runQueue;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeRunTokens = new();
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
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        ArgumentNullException.ThrowIfNull(runExecutor);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContextFactory = dbContextFactory;
        _runExecutor = runExecutor;
        _logger = logger;

        _runQueue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(256)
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

        var runCts = new CancellationTokenSource();
        _activeRunTokens[runId] = runCts;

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
                    SourceTable = FormatQualifiedName(task.SourceSchema, task.SourceTable),
                    TargetTable = FormatQualifiedName(task.TargetSchema, task.TargetTable),
                    SyncMode = task.SyncMode,
                    Status = SyncRunStatus.Queued
                }).ToList()
            };

            db.SyncRuns.Add(run);
            await db.SaveChangesAsync(ct);

            await _runQueue.Writer.WriteAsync(runId, ct);
            _logger.LogInformation(
                "Enqueued SyncRun {RunId} for job '{JobName}' ({JobId}) via {TriggerSource} in environment '{Env}'.",
                runId, job.Name, job.Id, run.TriggerSource, effectiveEnvKey);

            return run;
        }
        catch
        {
            if (_activeRunTokens.TryRemove(runId, out CancellationTokenSource? removedCts))
            {
                removedCts.Dispose();
            }

            _activeJobRuns.TryRemove(syncJobId, out _);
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
        if (_activeRunTokens.TryGetValue(syncRunId, out CancellationTokenSource? cts))
        {
            await cts.CancelAsync();
            signaledInMemory = true;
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
            ReleaseRunTracking(run.Id, run.SyncJobId);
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
    public IReadOnlyCollection<Guid> GetActiveRunIds() => _activeRunTokens.Keys.ToArray();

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
    /// 供后台调度工作协程拉取并执行单个排队运行，保证结束时释放取消令牌与防重入锁。
    /// </summary>
    internal async Task ProcessQueuedRunAsync(Guid runId, CancellationToken hostStoppingToken)
    {
        Guid jobId = Guid.Empty;
        await using (SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None))
        {
            jobId = await db.SyncRuns
                .AsNoTracking()
                .Where(r => r.Id == runId)
                .Select(r => r.SyncJobId)
                .FirstOrDefaultAsync(CancellationToken.None);
        }

        if (!_activeRunTokens.TryGetValue(runId, out CancellationTokenSource? runCts))
        {
            if (jobId != Guid.Empty)
            {
                _activeJobRuns.TryRemove(jobId, out _);
            }

            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token, hostStoppingToken);
        try
        {
            await _runExecutor.ExecuteRunAsync(runId, linkedCts.Token);
        }
        finally
        {
            ReleaseRunTracking(runId, jobId);
        }
    }

    private void ReleaseRunTracking(Guid runId, Guid syncJobId)
    {
        if (_activeRunTokens.TryRemove(runId, out CancellationTokenSource? cts))
        {
            cts.Dispose();
        }

        if (syncJobId != Guid.Empty)
        {
            _activeJobRuns.TryRemove(syncJobId, out _);
        }
    }

    private static string FormatQualifiedName(string? schema, string table) =>
        string.IsNullOrWhiteSpace(schema) ? table : $"{schema}.{table}";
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
