using System.Data.Common;
using System.Net.Sockets;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Doris;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace EtlKit.Synchronizer.Infrastructure.Orchestration;

/// <summary>
/// 单次同步运行（<see cref="SyncRun"/>）的分阶段并发执行器：
/// 按 <see cref="SyncTableTask.ExecutionStage"/> 升序推进，结合 Polly 瞬态重试、心跳节流刷新与延迟水位线提交。
/// </summary>
public sealed class SyncRunExecutor
{
    private readonly SyncRunStateStore _stateStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IEnvironmentInterpolator _interpolator;
    private readonly ICredentialProtector _credentialProtector;
    private readonly ILogger<SyncRunExecutor> _logger;

    /// <summary>
    /// 初始化 <see cref="SyncRunExecutor"/> 实例。
    /// </summary>
    /// <param name="stateStore">运行状态与水位线并发安全持久化组件。</param>
    /// <param name="scopeFactory">DI 作用域工厂，为每个并行子表分支创建独立作用域。</param>
    /// <param name="interpolator">环境变量占位符解析器。</param>
    /// <param name="credentialProtector">数据库凭据加解密器。</param>
    /// <param name="logger">日志记录器。</param>
    public SyncRunExecutor(
        SyncRunStateStore stateStore,
        IServiceScopeFactory scopeFactory,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector credentialProtector,
        ILogger<SyncRunExecutor> logger)
    {
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(interpolator);
        ArgumentNullException.ThrowIfNull(credentialProtector);
        ArgumentNullException.ThrowIfNull(logger);

        _stateStore = stateStore;
        _scopeFactory = scopeFactory;
        _interpolator = interpolator;
        _credentialProtector = credentialProtector;
        _logger = logger;
    }

    /// <summary>
    /// 执行已入队的 <paramref name="runId"/>，管理阶段并发、取消传播、进度心跳及最终状态收口。
    /// </summary>
    /// <param name="runId">目标运行实例 ID。</param>
    /// <param name="ct">合并了手动取消与宿主停机信号的取消令牌。</param>
    public async Task ExecuteRunAsync(Guid runId, CancellationToken ct)
    {
        RunExecutionSnapshot? snapshot = await _stateStore.InitializeRunningStateAsync(runId, ct.IsCancellationRequested);
        if (snapshot is null)
        {
            return;
        }

        SyncJob job = snapshot.Job;
        int maxParallel = job.MaxParallelTables > 0
            ? job.MaxParallelTables
            : snapshot.Environment?.MaxParallelTables > 0 ? snapshot.Environment.MaxParallelTables : 4;
        maxParallel = Math.Max(1, maxParallel);

        // 分阶段编排原因：按 ExecutionStage 升序分组（如 Stage 1 维度父表 -> Stage 2 事实明细表），
        // 保证前置阶段全部成功后再启动依赖阶段，解决跨库主外键及业务时序约束。
        var stageGroups = job.Tasks
            .Where(t => t.IsEnabled)
            .OrderBy(t => t.ExecutionStage)
            .ThenBy(t => t.SourceTable, StringComparer.OrdinalIgnoreCase)
            .GroupBy(t => t.ExecutionStage)
            .ToList();

        bool hasPriorStageFailure = false;

        foreach (IGrouping<int, SyncTableTask> stage in stageGroups)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (hasPriorStageFailure && !job.ContinueOnStageFailure)
            {
                await _stateStore.MarkStageTasksSkippedAsync(
                    stage, snapshot.TaskLogIds, "Blocked because an earlier execution stage failed.");
                continue;
            }

            int stageFailures = 0;
            try
            {
                await Parallel.ForEachAsync(
                    stage,
                    new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct },
                    async (task, tableCt) =>
                    {
                        if (!snapshot.TaskLogIds.TryGetValue(task.Id, out Guid logId))
                        {
                            return;
                        }

                        bool succeeded = await ExecuteSingleTableAsync(
                            runId,
                            job,
                            task,
                            logId,
                            snapshot.Environment,
                            snapshot.DataSources,
                            tableCt);

                        if (!succeeded)
                        {
                            Interlocked.Increment(ref stageFailures);
                        }
                    });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }

            if (stageFailures > 0)
            {
                hasPriorStageFailure = true;
            }
        }

        await _stateStore.FinalizeRunSummaryAsync(runId, ct.IsCancellationRequested);
    }

    private async Task<bool> ExecuteSingleTableAsync(
        Guid runId,
        SyncJob job,
        SyncTableTask task,
        Guid logId,
        EnvironmentProfile? environment,
        IReadOnlyDictionary<Guid, DataSourceProfile> dataSources,
        CancellationToken ct)
    {
        string? sourceSecret = null;
        string? targetSecret = null;
        using var progressLock = new SemaphoreSlim(1, 1);
        long lastHeartbeatTicks = 0;

        try
        {
            if (!dataSources.TryGetValue(task.SourceDataSourceId, out DataSourceProfile? sourceProfile))
            {
                throw new KeyNotFoundException($"Source DataSource '{task.SourceDataSourceId}' was not found.");
            }

            if (!dataSources.TryGetValue(task.TargetDataSourceId, out DataSourceProfile? targetProfile))
            {
                throw new KeyNotFoundException($"Target DataSource '{task.TargetDataSourceId}' was not found.");
            }

            ResolvedConnectionContext sourceCtx = ResolvedConnectionContext.From(
                sourceProfile, environment, _interpolator, _credentialProtector, task.BatchSize, runId);
            ResolvedConnectionContext targetCtx = ResolvedConnectionContext.From(
                targetProfile, environment, _interpolator, _credentialProtector, task.BatchSize, runId);

            sourceSecret = sourceCtx.DecryptedPassword;
            targetSecret = targetCtx.DecryptedPassword;

            await _stateStore.MarkTableRunningAsync(logId, attemptCount: 1);

            ResiliencePipeline retryPipeline = BuildRetryPipeline(job.MaxRetryAttempts, logId, sourceSecret, targetSecret, ct);

            TableSyncResult result = await retryPipeline.ExecuteAsync(async attemptCt =>
            {
                // DI 作用域隔离原因：每个并行子表分支及重试均新建独立 AsyncServiceScope，绝不跨线程共享作用域对象。
                await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
                ISyncPipelineRunner runner = scope.ServiceProvider.GetRequiredService<ISyncPipelineRunner>();

                return await runner.ExecuteTableSyncAsync(
                    sourceCtx,
                    targetCtx,
                    task,
                    onProgress: progress => QueueHeartbeatUpdate(runId, logId, progress, progressLock, ref lastHeartbeatTicks),
                    ct: attemptCt);
            }, ct);

            await progressLock.WaitAsync(CancellationToken.None);
            try
            {
                await _stateStore.PersistTableSuccessAndWatermarkAsync(task, logId, result, sourceSecret, targetSecret);
            }
            finally
            {
                progressLock.Release();
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await _stateStore.MarkTableTerminalFailureAsync(
                logId, SyncRunStatus.Cancelled, "Cancelled by user or host shutdown.", null);
            return false;
        }
        catch (Exception ex)
        {
            string? redMessage = SecretRedactor.Redact(ex.Message, 1024, sourceSecret, targetSecret);
            string rawExcerpt = ex is DorisStreamLoadException dorisEx && !string.IsNullOrWhiteSpace(dorisEx.DiagnosticExcerpt)
                ? $"{dorisEx.DiagnosticExcerpt}\n---\n{ex}"
                : ex.ToString();
            string? redExcerpt = SecretRedactor.Redact(rawExcerpt, 8192, sourceSecret, targetSecret);

            _logger.LogError(
                "Table sync task {TaskId} ({Source} -> {Target}) failed: {Error}",
                task.Id, task.SourceTable, task.TargetTable, redMessage);

            await _stateStore.MarkTableTerminalFailureAsync(logId, SyncRunStatus.Failed, redMessage, redExcerpt);
            return false;
        }
    }

    private ResiliencePipeline BuildRetryPipeline(
        int maxRetries,
        Guid logId,
        string? sourceSecret,
        string? targetSecret,
        CancellationToken outerCt)
    {
        if (maxRetries <= 0)
        {
            return ResiliencePipeline.Empty;
        }

        return new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = maxRetries,
                BackoffType = DelayBackoffType.Exponential,
                Delay = TimeSpan.FromSeconds(1),
                MaxDelay = TimeSpan.FromSeconds(15),
                UseJitter = true,
                ShouldHandle = new PredicateBuilder().Handle<Exception>(ex => IsTransientException(ex, outerCt)),
                OnRetry = async args =>
                {
                    int nextAttempt = args.AttemptNumber + 2;
                    string? reason = SecretRedactor.Redact(args.Outcome.Exception?.Message, 512, sourceSecret, targetSecret);
                    _logger.LogWarning(
                        "Retrying table log {LogId} (attempt {Attempt}) after transient error: {Reason}",
                        logId, nextAttempt, reason);
                    await _stateStore.MarkTableRunningAsync(logId, nextAttempt, reason);
                }
            })
            .Build();
    }

    private static bool IsTransientException(Exception ex, CancellationToken outerCt)
    {
        if (outerCt.IsCancellationRequested || ex is OperationCanceledException)
        {
            return false;
        }

        if (ex is DorisStreamLoadException dorisEx)
        {
            return string.Equals(dorisEx.Status, "Publish Timeout", StringComparison.OrdinalIgnoreCase) ||
                   dorisEx.InnerException is HttpRequestException or IOException or SocketException or TimeoutException;
        }

        // 参数错误、无主键校验拦截、环境变量缺失与破坏性结构熔断属于确定性异常，严禁重试。
        if (ex is ArgumentException or FormatException or NotSupportedException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }

        return ex is DbException or HttpRequestException or IOException or SocketException or TimeoutException;
    }

    private void QueueHeartbeatUpdate(
        Guid runId,
        Guid logId,
        SyncBatchProgress progress,
        SemaphoreSlim progressLock,
        ref long lastHeartbeatTicks)
    {
        long nowTicks = Environment.TickCount64;
        long previousTicks = Interlocked.Read(ref lastHeartbeatTicks);
        if (progress.BatchSequence > 1 && nowTicks - previousTicks < 500)
        {
            return;
        }

        Interlocked.Exchange(ref lastHeartbeatTicks, nowTicks);
        _ = Task.Run(async () =>
        {
            if (!await progressLock.WaitAsync(0))
            {
                return;
            }

            try
            {
                await _stateStore.PersistBatchHeartbeatAsync(runId, logId, progress);
            }
            catch
            {
                // 心跳属于非关键遥测，偶发写繁忙不应中断流式批次写入。
            }
            finally
            {
                progressLock.Release();
            }
        });
    }
}
