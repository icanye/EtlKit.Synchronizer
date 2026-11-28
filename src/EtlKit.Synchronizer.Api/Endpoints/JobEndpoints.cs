using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Api.Validation;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Orchestration;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 多表同步作业编排管理与手动触发（<c>/api/jobs</c>）OpenAPI 端点注册器。
/// </summary>
public static class JobEndpoints
{
    /// <summary>
    /// 注册同步作业列表、详情、创建、热更新、启停切换、安全删除与即时触发端点。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>作业管理路由组构建器。</returns>
    public static RouteGroupBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/jobs")
            .WithTags("Jobs");

        group.MapGet("/", GetJobsAsync)
            .WithSummary("获取所有同步作业摘要、下次 Cron 计划触发时间与最近运行状态")
            .Produces<IReadOnlyList<SyncJobSummaryResponse>>(StatusCodes.Status200OK);

        group.MapGet("/{id:guid}", GetJobByIdAsync)
            .WithSummary("获取单个同步作业完整配置及所有分阶段子表任务")
            .Produces<SyncJobDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", CreateJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("创建多表同步作业并实时热加载 Cron 调度计划")
            .Produces<SyncJobDetailResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/update", UpdateJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("更新同步作业及子表任务配置（默认保留既有增量水位线）并刷新调度器")
            .Produces<SyncJobDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/enabled", SetJobEnabledAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("快捷开启或暂停同步作业定时调度")
            .Produces<SyncJobSummaryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/delete", DeleteJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("删除无活跃运行实例的同步作业")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/trigger", TriggerJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("立即手动触发一次同步作业入队执行（支持可选运行环境覆盖）")
            .Produces<SyncRunSummaryResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return group;
    }

    private static async Task<IResult> GetJobsAsync(
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        List<SyncJob> jobs = await db.SyncJobs
            .AsNoTracking()
            .Include(j => j.Tasks)
            .OrderBy(j => j.Name)
            .ToListAsync(ct);

        Dictionary<Guid, SyncRun> latestRunsByJob = await LoadLatestRunsByJobAsync(
            db, jobs.Select(j => j.Id).ToList(), ct);

        HashSet<Guid> activeRunIds = orchestrator.GetActiveRunIds().ToHashSet();
        DateTime nowUtc = DateTime.UtcNow;

        var responses = jobs.Select(job =>
        {
            latestRunsByJob.TryGetValue(job.Id, out SyncRun? latest);
            bool isRunning = IsJobRunning(job.Id, latest, activeRunIds, orchestrator);
            return ApiDtoMapper.ToSummaryResponse(job, latest, isRunning, nowUtc);
        }).ToList();

        return Results.Ok(responses);
    }

    private static async Task<IResult> GetJobByIdAsync(
        Guid id,
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        SyncJob? job = await db.SyncJobs
            .AsNoTracking()
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        if (job is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "SyncJob not found",
                detail: $"SyncJob '{id}' does not exist.");
        }

        SyncRun? latestRun = await LoadLatestRunForJobAsync(db, id, ct);

        bool isRunning = IsJobRunning(id, latestRun, orchestrator.GetActiveRunIds().ToHashSet(), orchestrator);
        return Results.Ok(ApiDtoMapper.ToDetailResponse(job, latestRun, isRunning, DateTime.UtcNow));
    }

    private static async Task<IResult> CreateJobAsync(
        UpsertSyncJobRequest request,
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        string? validationError = ApiInputValidator.ValidateSyncJobRequest(request);
        if (validationError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid SyncJob configuration", detail: validationError);
        }

        string trimmedName = request.Name.Trim();
        bool duplicateName = await db.SyncJobs.AnyAsync(j => j.Name.ToLower() == trimmedName.ToLower(), ct);
        if (duplicateName)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Duplicate SyncJob name",
                detail: $"A SyncJob named '{trimmedName}' already exists.");
        }

        (EnvironmentProfile? env, string? refError) = await ValidateJobReferencesAsync(db, request, ct);
        if (refError is not null || env is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid SyncJob reference", detail: refError);
        }

        DateTime nowUtc = DateTime.UtcNow;
        Guid jobId = Guid.NewGuid();
        int maxParallel = ResolveMaxParallelTables(request, env);

        var job = new SyncJob
        {
            Id = jobId,
            Name = trimmedName,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            EnvironmentKey = env.Key,
            IsEnabled = request.IsEnabled,
            CronExpression = string.IsNullOrWhiteSpace(request.CronExpression) ? null : request.CronExpression.Trim(),
            TimeZoneId = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "UTC" : request.TimeZoneId.Trim(),
            MaxParallelTables = maxParallel,
            MaxRetryAttempts = request.MaxRetryAttempts,
            ContinueOnStageFailure = request.ContinueOnStageFailure,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            Tasks = request.Tasks.Select(t => ApiDtoMapper.ToTaskEntity(t, jobId, allowPreserveExistingId: false)).ToList()
        };

        db.SyncJobs.Add(job);
        await db.SaveChangesAsync(ct);
        await orchestrator.ReloadSchedulesAsync(ct);

        return Results.Created(
            $"/api/jobs/{job.Id}",
            ApiDtoMapper.ToDetailResponse(job, latestRun: null, isRunning: false, nowUtc));
    }

    private static async Task<IResult> UpdateJobAsync(
        Guid id,
        UpsertSyncJobRequest request,
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        string? validationError = ApiInputValidator.ValidateSyncJobRequest(request);
        if (validationError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid SyncJob configuration", detail: validationError);
        }

        SyncJob? job = await db.SyncJobs
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        if (job is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "SyncJob not found",
                detail: $"SyncJob '{id}' does not exist.");
        }

        // 并发一致性防线：作业处于 Queued 或 Running 时禁止修改任务列表与水位线配置，避免破坏在途运行日志或错写增量水位线。
        bool hasActiveRun = (orchestrator is NativeSyncJobOrchestrator native && native.IsJobActive(id)) ||
            await db.SyncRuns.AnyAsync(
                r => r.SyncJobId == id && (r.Status == SyncRunStatus.Queued || r.Status == SyncRunStatus.Running), ct);
        if (hasActiveRun)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "SyncJob has an active run",
                detail: $"SyncJob '{job.Name}' is currently queued or running. Wait for completion or cancel the active run before updating.");
        }

        string trimmedName = request.Name.Trim();
        bool duplicateName = await db.SyncJobs.AnyAsync(j => j.Id != id && j.Name.ToLower() == trimmedName.ToLower(), ct);
        if (duplicateName)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Duplicate SyncJob name",
                detail: $"Another SyncJob named '{trimmedName}' already exists.");
        }

        (EnvironmentProfile? env, string? refError) = await ValidateJobReferencesAsync(db, request, ct);
        if (refError is not null || env is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid SyncJob reference", detail: refError);
        }

        job.Name = trimmedName;
        job.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        job.EnvironmentKey = env.Key;
        job.IsEnabled = request.IsEnabled;
        job.CronExpression = string.IsNullOrWhiteSpace(request.CronExpression) ? null : request.CronExpression.Trim();
        job.TimeZoneId = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "UTC" : request.TimeZoneId.Trim();
        job.MaxParallelTables = ResolveMaxParallelTables(request, env);
        job.MaxRetryAttempts = request.MaxRetryAttempts;
        job.ContinueOnStageFailure = request.ContinueOnStageFailure;
        job.UpdatedAtUtc = DateTime.UtcNow;

        SynchronizeChildTasksInPlace(db, job, request.Tasks);

        await db.SaveChangesAsync(ct);
        await orchestrator.ReloadSchedulesAsync(ct);

        SyncRun? latestRun = await LoadLatestRunForJobAsync(db, id, ct);

        bool isRunning = IsJobRunning(id, latestRun, orchestrator.GetActiveRunIds().ToHashSet(), orchestrator);
        return Results.Ok(ApiDtoMapper.ToDetailResponse(job, latestRun, isRunning, DateTime.UtcNow));
    }

    private static async Task<IResult> SetJobEnabledAsync(
        Guid id,
        SetJobEnabledRequest request,
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        SyncJob? job = await db.SyncJobs
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        if (job is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "SyncJob not found",
                detail: $"SyncJob '{id}' does not exist.");
        }

        job.IsEnabled = request.IsEnabled;
        job.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await orchestrator.ReloadSchedulesAsync(ct);

        SyncRun? latestRun = await LoadLatestRunForJobAsync(db, id, ct);

        bool isRunning = IsJobRunning(id, latestRun, orchestrator.GetActiveRunIds().ToHashSet(), orchestrator);
        return Results.Ok(ApiDtoMapper.ToSummaryResponse(job, latestRun, isRunning, DateTime.UtcNow));
    }

    private static async Task<IResult> DeleteJobAsync(
        Guid id,
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        SyncJob? job = await db.SyncJobs.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "SyncJob not found",
                detail: $"SyncJob '{id}' does not exist.");
        }

        bool hasActiveRun = (orchestrator is NativeSyncJobOrchestrator native && native.IsJobActive(id)) ||
            await db.SyncRuns.AnyAsync(
                r => r.SyncJobId == id && (r.Status == SyncRunStatus.Queued || r.Status == SyncRunStatus.Running), ct);

        if (hasActiveRun)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "SyncJob has an active run",
                detail: $"SyncJob '{job.Name}' is currently queued or running. Cancel the active run before deleting.");
        }

        db.SyncJobs.Remove(job);
        await db.SaveChangesAsync(ct);
        await orchestrator.ReloadSchedulesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> TriggerJobAsync(
        Guid id,
        string? environmentKey,
        TriggerJobRequest? body,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        string? envOverride = !string.IsNullOrWhiteSpace(environmentKey)
            ? environmentKey
            : body?.EnvironmentKey;

        try
        {
            SyncRun run = await orchestrator.TriggerJobAsync(id, "Manual", envOverride, ct);
            return Results.Accepted($"/api/runs/{run.Id}", ApiDtoMapper.ToSummaryResponse(run));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "SyncJob not found", detail: ex.Message);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid trigger request", detail: ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "SyncJob already running", detail: ex.Message);
        }
    }

    private static async Task<(EnvironmentProfile? Env, string? Error)> ValidateJobReferencesAsync(
        SynchronizerDbContext db,
        UpsertSyncJobRequest request,
        CancellationToken ct)
    {
        string envKeyLower = request.EnvironmentKey.Trim().ToLowerInvariant();
        EnvironmentProfile? env = await db.EnvironmentProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Key.ToLower() == envKeyLower, ct);
        if (env is null)
        {
            return (null, $"Environment '{request.EnvironmentKey}' does not exist.");
        }

        HashSet<Guid> requiredDsIds = request.Tasks
            .SelectMany(t => new[] { t.SourceDataSourceId, t.TargetDataSourceId })
            .ToHashSet();

        List<Guid> existingDsIds = await db.DataSourceProfiles
            .AsNoTracking()
            .Where(d => requiredDsIds.Contains(d.Id))
            .Select(d => d.Id)
            .ToListAsync(ct);

        if (existingDsIds.Count != requiredDsIds.Count)
        {
            Guid missing = requiredDsIds.Except(existingDsIds).First();
            return (null, $"Referenced DataSource '{missing}' does not exist.");
        }

        return (env, null);
    }

    private static void SynchronizeChildTasksInPlace(
        SynchronizerDbContext db,
        SyncJob job,
        IReadOnlyList<UpsertSyncTableTaskRequest> requestedTasks)
    {
        List<SyncTableTask> snapshot = job.Tasks.ToList();
        Dictionary<Guid, SyncTableTask> existingById = snapshot.ToDictionary(t => t.Id);
        var retainedIds = new HashSet<Guid>();

        // 就地更新已追踪子表实体而非先 Clear 再重绑相同主键的新对象，避免 EF Core ChangeTracker 报重复主键跟踪异常。
        foreach (UpsertSyncTableTaskRequest reqTask in requestedTasks)
        {
            SyncTableTask mapped = ApiDtoMapper.ToTaskEntity(reqTask, job.Id, existingById, snapshot);
            if (existingById.TryGetValue(mapped.Id, out SyncTableTask? tracked) && retainedIds.Add(mapped.Id))
            {
                tracked.ExecutionStage = mapped.ExecutionStage;
                tracked.IsEnabled = mapped.IsEnabled;
                tracked.SourceDataSourceId = mapped.SourceDataSourceId;
                tracked.SourceSchema = mapped.SourceSchema;
                tracked.SourceTable = mapped.SourceTable;
                tracked.ParameterizedFilterSql = mapped.ParameterizedFilterSql;
                tracked.TargetDataSourceId = mapped.TargetDataSourceId;
                tracked.TargetSchema = mapped.TargetSchema;
                tracked.TargetTable = mapped.TargetTable;
                tracked.SyncMode = mapped.SyncMode;
                tracked.SchemaSyncPolicy = mapped.SchemaSyncPolicy;
                tracked.BatchSize = mapped.BatchSize;
                tracked.MaxBatchBytes = mapped.MaxBatchBytes;
                tracked.WatermarkColumn = mapped.WatermarkColumn;
                tracked.LastWatermarkValue = mapped.LastWatermarkValue;
                tracked.LogicalKeyColumns = mapped.LogicalKeyColumns;
                tracked.ColumnMappings = mapped.ColumnMappings;
                tracked.OracleEmptyStringPolicy = mapped.OracleEmptyStringPolicy;
                tracked.HighPrecisionNumericPolicy = mapped.HighPrecisionNumericPolicy;
            }
            else
            {
                if (existingById.ContainsKey(mapped.Id) || !retainedIds.Add(mapped.Id))
                {
                    mapped.Id = Guid.NewGuid();
                    retainedIds.Add(mapped.Id);
                }

                db.SyncTableTasks.Add(mapped);
                job.Tasks.Add(mapped);
            }
        }

        foreach (SyncTableTask removed in snapshot.Where(t => !retainedIds.Contains(t.Id)))
        {
            job.Tasks.Remove(removed);
            db.SyncTableTasks.Remove(removed);
        }
    }

    private static int ResolveMaxParallelTables(UpsertSyncJobRequest request, EnvironmentProfile env)
    {
        int configured = request.MaxParallelTables ?? request.MaxParallelTablesOverride ?? env.MaxParallelTables;
        return Math.Max(1, configured);
    }

    private static async Task<Dictionary<Guid, SyncRun>> LoadLatestRunsByJobAsync(
        SynchronizerDbContext db,
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken ct)
    {
        if (jobIds.Count == 0)
        {
            return [];
        }

        // 利用 (SyncJobId, CreatedAtUtc) 复合索引在 SQL 侧按作业分组取最新 1 条，并仅投影摘要所需 4 个标量列，
        // 避免全表加载历史 SyncRuns 及 8KB DiagnosticExcerpt 引发内存膨胀。
        var latestRows = await db.SyncRuns
            .AsNoTracking()
            .Where(r => jobIds.Contains(r.SyncJobId))
            .GroupBy(r => r.SyncJobId)
            .Select(g => g
                .OrderByDescending(r => r.CreatedAtUtc)
                .Select(r => new
                {
                    r.SyncJobId,
                    r.Id,
                    r.Status,
                    r.CreatedAtUtc
                })
                .First())
            .ToListAsync(ct);

        var latest = new Dictionary<Guid, SyncRun>(latestRows.Count);
        foreach (var row in latestRows)
        {
            latest[row.SyncJobId] = new SyncRun
            {
                Id = row.Id,
                SyncJobId = row.SyncJobId,
                Status = row.Status,
                CreatedAtUtc = row.CreatedAtUtc
            };
        }

        return latest;
    }

    private static async Task<SyncRun?> LoadLatestRunForJobAsync(
        SynchronizerDbContext db,
        Guid jobId,
        CancellationToken ct)
    {
        var row = await db.SyncRuns
            .AsNoTracking()
            .Where(r => r.SyncJobId == jobId)
            .OrderByDescending(r => r.CreatedAtUtc)
            .Select(r => new
            {
                r.Id,
                r.SyncJobId,
                r.Status,
                r.CreatedAtUtc
            })
            .FirstOrDefaultAsync(ct);

        return row is null
            ? null
            : new SyncRun
            {
                Id = row.Id,
                SyncJobId = row.SyncJobId,
                Status = row.Status,
                CreatedAtUtc = row.CreatedAtUtc
            };
    }

    private static bool IsJobRunning(
        Guid jobId,
        SyncRun? latestRun,
        IReadOnlySet<Guid> activeRunIds,
        ISyncJobOrchestrator orchestrator)
    {
        if (orchestrator is NativeSyncJobOrchestrator native && native.IsJobActive(jobId))
        {
            return true;
        }

        return latestRun is not null && activeRunIds.Contains(latestRun.Id);
    }
}
