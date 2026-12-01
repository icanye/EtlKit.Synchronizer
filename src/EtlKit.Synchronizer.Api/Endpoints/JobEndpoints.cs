using System.Security.Claims;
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
/// 多表同步作业编排管理、共享授权与手动触发（<c>/api/jobs</c>）OpenAPI 端点注册器。
/// </summary>
public static class JobEndpoints
{
    /// <summary>
    /// 注册同步作业列表、详情、创建、热更新、启停切换、安全删除、即时触发、作业共享授权与所有权移交端点。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>作业管理路由组构建器。</returns>
    public static RouteGroupBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/jobs")
            .WithTags("Jobs");

        group.MapGet("/", GetJobsAsync)
            .WithSummary("获取当前用户可见的同步作业摘要、下次 Cron 计划触发时间与最近运行状态")
            .Produces<IReadOnlyList<SyncJobSummaryResponse>>(StatusCodes.Status200OK);

        group.MapGet("/paged", GetPagedJobsAsync)
            .WithSummary("按筛选条件分页获取当前用户可见的同步作业摘要、下次 Cron 计划触发时间与最近运行状态")
            .Produces<PagedJobsResponse>(StatusCodes.Status200OK);

        group.MapGet("/{id:guid}", GetJobByIdAsync)
            .WithSummary("获取单个可见同步作业完整配置、内联数据源快照及所有分阶段子表任务")
            .Produces<SyncJobDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", CreateJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("创建多表同步作业（绑定当前用户为所有者、校验源/目标库权限）并热加载 Cron 调度计划")
            .Produces<SyncJobDetailResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/update", UpdateJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("更新同步作业及子表任务配置（仅管理员或作业所有者可执行，默认保留既有增量水位线）并刷新调度器")
            .Produces<SyncJobDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/enabled", SetJobEnabledAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("快捷开启或暂停同步作业定时调度（需管理员、所有者或 Operate 授权）")
            .Produces<SyncJobSummaryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/delete", DeleteJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("删除无活跃运行实例的同步作业（仅管理员或作业所有者可执行）")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/trigger", TriggerJobAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("立即手动触发一次同步作业入队执行（需管理员、所有者或 Operate 授权）")
            .Produces<SyncRunSummaryResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapJobGrantEndpoints();

        return group;
    }

    private static async Task<IResult> GetJobsAsync(
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        List<SyncJob> jobs = await accessGuard.ScopeVisibleJobs(db, user)
            .AsNoTracking()
            .Include(j => j.Tasks)
            .OrderBy(j => j.Name)
            .ToListAsync(ct);

        IReadOnlyList<SyncJobSummaryResponse> responses = await BuildJobSummaryResponsesAsync(
            jobs, user, db, accessGuard, orchestrator, ct);

        return Results.Ok(responses);
    }

    private static async Task<IResult> GetPagedJobsAsync(
        string? keyword,
        string? environmentKey,
        string? scope,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct,
        int page = 1,
        int pageSize = 20)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        IQueryable<SyncJob> query = accessGuard.ScopeVisibleJobs(db, user).AsNoTracking();

        string? normalizedScope = scope?.Trim();
        if (string.Equals(normalizedScope, "MINE", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(j => j.OwnerUserId == user.UserId);
        }
        else if (string.Equals(normalizedScope, "SHARED", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(j =>
                j.OwnerUserId != user.UserId
                && db.SyncJobGrants.Any(g => g.SyncJobId == j.Id && g.UserId == user.UserId));
        }

        if (!string.IsNullOrWhiteSpace(environmentKey))
        {
            string envLower = environmentKey.Trim().ToLower();
            query = query.Where(j => j.EnvironmentKey.ToLower() == envLower);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string kwLower = keyword.Trim().ToLower();
            query = query.Where(j =>
                j.Name.ToLower().Contains(kwLower)
                || (j.Description != null && j.Description.ToLower().Contains(kwLower)));
        }

        int effectivePage = page < 1 ? 1 : page;
        int effectivePageSize = Math.Clamp(pageSize <= 0 ? 20 : pageSize, 1, 100);
        int totalCount = await query.CountAsync(ct);

        // 防范超大页码触发 32 位整型乘法溢出
        long offset = (long)(effectivePage - 1) * effectivePageSize;
        List<SyncJob> pageJobs = offset >= totalCount
            ? []
            : await query
                .Include(j => j.Tasks)
                .OrderBy(j => j.Name)
                .ThenBy(j => j.Id)
                .Skip((int)offset)
                .Take(effectivePageSize)
                .ToListAsync(ct);

        IReadOnlyList<SyncJobSummaryResponse> items = await BuildJobSummaryResponsesAsync(
            pageJobs, user, db, accessGuard, orchestrator, ct);

        return Results.Ok(new PagedJobsResponse
        {
            Items = items,
            TotalCount = totalCount,
            Page = effectivePage,
            PageSize = effectivePageSize,
        });
    }

    private static async Task<IReadOnlyList<SyncJobSummaryResponse>> BuildJobSummaryResponsesAsync(
        IReadOnlyList<SyncJob> jobs,
        CurrentUserContext user,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        if (jobs.Count == 0)
        {
            return [];
        }

        List<Guid> jobIds = jobs.Select(j => j.Id).ToList();
        Dictionary<Guid, SyncRun> latestRunsByJob = await LoadLatestRunsByJobAsync(db, jobIds, ct);
        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(
            db, jobs.Select(j => j.OwnerUserId), ct);
        // 一次性批量投影所有可见作业涉及的源/目标数据源非敏感轻量元数据，彻底避免按作业逐条查库产生 N+1 查询。
        Dictionary<Guid, JobDataSourceRefResponse> dataSourceRefs = await LoadDataSourceRefsAsync(
            db, jobs.SelectMany(j => j.Tasks), ct);

        // 非管理员一次性拉取本人持有的全部 SyncJobGrants，避免逐条计算 EffectiveAccess 产生 N+1 查询。
        Dictionary<Guid, SyncJobGrantPermission> grantMap = user.IsAdmin || jobIds.Count == 0
            ? []
            : await db.SyncJobGrants
                .AsNoTracking()
                .Where(g => g.UserId == user.UserId && jobIds.Contains(g.SyncJobId))
                .ToDictionaryAsync(g => g.SyncJobId, g => g.Permission, ct);

        HashSet<Guid> activeRunIds = orchestrator.GetActiveRunIds().ToHashSet();
        DateTime nowUtc = DateTime.UtcNow;

        return jobs.Select(job =>
        {
            latestRunsByJob.TryGetValue(job.Id, out SyncRun? latest);
            bool isRunning = IsJobRunning(job.Id, latest, activeRunIds, orchestrator);
            OwnerDisplayInfo? ownerInfo = job.OwnerUserId.HasValue
                ? ownerMap.GetValueOrDefault(job.OwnerUserId.Value)
                : null;
            ResourceAccessLevel effectiveAccess = ComputeEffectiveJobAccess(user, job, grantMap, accessGuard);
            return ApiDtoMapper.ToSummaryResponse(job, latest, isRunning, nowUtc, ownerInfo, effectiveAccess, dataSourceRefs);
        }).ToList();
    }

    private static async Task<IResult> GetJobByIdAsync(
        Guid id,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        SyncJob? job = await db.SyncJobs
            .AsNoTracking()
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        ResourceAccessLevel? access = job is null
            ? null
            : await accessGuard.GetJobAccessAsync(db, user, job, ct);

        if (job is null || access is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "SyncJob not found",
                detail: $"SyncJob '{id}' does not exist.");
        }

        SyncRun? latestRun = await LoadLatestRunForJobAsync(db, id, ct);
        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(db, [job.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = job.OwnerUserId.HasValue ? ownerMap.GetValueOrDefault(job.OwnerUserId.Value) : null;
        Dictionary<Guid, JobDataSourceRefResponse> dataSourceRefs = await LoadDataSourceRefsAsync(db, job.Tasks, ct);

        bool isRunning = IsJobRunning(id, latestRun, orchestrator.GetActiveRunIds().ToHashSet(), orchestrator);
        return Results.Ok(ApiDtoMapper.ToDetailResponse(
            job, latestRun, isRunning, DateTime.UtcNow, ownerInfo, access.Value, dataSourceRefs));
    }

    private static async Task<IResult> CreateJobAsync(
        UpsertSyncJobRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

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

        (EnvironmentProfile? env, Dictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs, IResult? refError) =
            await ValidateJobReferencesAndPermissionsAsync(db, user, accessGuard, request, ct);
        if (refError is not null || env is null)
        {
            return refError!;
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
            OwnerUserId = user.UserId,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            Tasks = request.Tasks.Select((t, idx) => ApiDtoMapper.ToTaskEntity(t, jobId, allowPreserveExistingId: false, defaultTaskOrder: idx + 1)).ToList()
        };

        db.SyncJobs.Add(job);
        await db.SaveChangesAsync(ct);
        await orchestrator.ReloadSchedulesAsync(ct);

        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(db, [job.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = ownerMap.GetValueOrDefault(user.UserId);
        ResourceAccessLevel effectiveAccess = user.IsAdmin ? ResourceAccessLevel.Admin : ResourceAccessLevel.Owner;

        return Results.Created(
            $"/api/jobs/{job.Id}",
            ApiDtoMapper.ToDetailResponse(job, latestRun: null, isRunning: false, nowUtc, ownerInfo, effectiveAccess, dataSourceRefs));
    }

    private static async Task<IResult> UpdateJobAsync(
        Guid id,
        UpsertSyncJobRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        SyncJob? job = await db.SyncJobs
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        ResourceAccessLevel? access = job is null
            ? null
            : await accessGuard.GetJobAccessAsync(db, user, job, ct);
        IResult? manageError = accessGuard.EnsureCanManageJob(access, id);
        if (manageError is not null || job is null)
        {
            return manageError!;
        }

        string? validationError = ApiInputValidator.ValidateSyncJobRequest(request);
        if (validationError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid SyncJob configuration", detail: validationError);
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

        (EnvironmentProfile? env, Dictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs, IResult? refError) =
            await ValidateJobReferencesAndPermissionsAsync(db, user, accessGuard, request, ct);
        if (refError is not null || env is null)
        {
            return refError!;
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
        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(db, [job.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = job.OwnerUserId.HasValue ? ownerMap.GetValueOrDefault(job.OwnerUserId.Value) : null;

        bool isRunning = IsJobRunning(id, latestRun, orchestrator.GetActiveRunIds().ToHashSet(), orchestrator);
        return Results.Ok(ApiDtoMapper.ToDetailResponse(
            job, latestRun, isRunning, DateTime.UtcNow, ownerInfo, access!.Value, dataSourceRefs));
    }

    private static async Task<IResult> SetJobEnabledAsync(
        Guid id,
        SetJobEnabledRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        SyncJob? job = await db.SyncJobs
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        ResourceAccessLevel? access = job is null
            ? null
            : await accessGuard.GetJobAccessAsync(db, user, job, ct);
        IResult? operateError = accessGuard.EnsureCanOperateJob(access, id);
        if (operateError is not null || job is null)
        {
            return operateError!;
        }

        job.IsEnabled = request.IsEnabled;
        job.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await orchestrator.ReloadSchedulesAsync(ct);

        SyncRun? latestRun = await LoadLatestRunForJobAsync(db, id, ct);
        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(db, [job.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = job.OwnerUserId.HasValue ? ownerMap.GetValueOrDefault(job.OwnerUserId.Value) : null;
        Dictionary<Guid, JobDataSourceRefResponse> dataSourceRefs = await LoadDataSourceRefsAsync(db, job.Tasks, ct);

        bool isRunning = IsJobRunning(id, latestRun, orchestrator.GetActiveRunIds().ToHashSet(), orchestrator);
        return Results.Ok(ApiDtoMapper.ToSummaryResponse(
            job, latestRun, isRunning, DateTime.UtcNow, ownerInfo, access!.Value, dataSourceRefs));
    }

    private static async Task<IResult> DeleteJobAsync(
        Guid id,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        SyncJob? job = await db.SyncJobs.FirstOrDefaultAsync(j => j.Id == id, ct);

        ResourceAccessLevel? access = job is null
            ? null
            : await accessGuard.GetJobAccessAsync(db, user, job, ct);
        IResult? manageError = accessGuard.EnsureCanManageJob(access, id);
        if (manageError is not null || job is null)
        {
            return manageError!;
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
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        ResourceAccessLevel? access = await accessGuard.GetJobAccessAsync(db, user, id, ct);
        IResult? operateError = accessGuard.EnsureCanOperateJob(access, id);
        if (operateError is not null)
        {
            return operateError;
        }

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

    private static async Task<(EnvironmentProfile? Env, Dictionary<Guid, JobDataSourceRefResponse>? DataSourceRefs, IResult? Error)>
        ValidateJobReferencesAndPermissionsAsync(
            SynchronizerDbContext db,
            CurrentUserContext user,
            IResourceAccessGuard accessGuard,
            UpsertSyncJobRequest request,
            CancellationToken ct)
    {
        string envKeyLower = request.EnvironmentKey.Trim().ToLowerInvariant();
        EnvironmentProfile? env = await db.EnvironmentProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Key.ToLower() == envKeyLower, ct);
        if (env is null)
        {
            return (null, null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid SyncJob reference",
                detail: $"Environment '{request.EnvironmentKey}' does not exist."));
        }

        HashSet<Guid> requiredDsIds = request.Tasks
            .SelectMany(t => new[] { t.SourceDataSourceId, t.TargetDataSourceId })
            .ToHashSet();

        Dictionary<Guid, DataSourceProfile> dsById = await db.DataSourceProfiles
            .AsNoTracking()
            .Where(d => requiredDsIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, ct);

        // 逐个任务核验源端只读可见性与目标端写入权：他人私有库统一返 404 防枚举，SharedReadOnly 作目标返 403。
        foreach (UpsertSyncTableTaskRequest task in request.Tasks)
        {
            dsById.TryGetValue(task.SourceDataSourceId, out DataSourceProfile? srcDs);
            IResult? srcError = accessGuard.EnsureCanUseAsSource(user, srcDs, task.SourceDataSourceId);
            if (srcError is not null)
            {
                return (null, null, srcError);
            }

            dsById.TryGetValue(task.TargetDataSourceId, out DataSourceProfile? dstDs);
            IResult? dstError = accessGuard.EnsureCanUseAsTarget(user, dstDs, task.TargetDataSourceId);
            if (dstError is not null)
            {
                return (null, null, dstError);
            }

            if (dstDs!.Engine == DbEngine.HttpApi)
            {
                return (null, null, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Unsupported target engine",
                    detail: $"目标数据源 '{dstDs.Name}' 为 HttpApi 类型，仅支持作为同步源端。"));
            }

            if (task.SourceKind == SyncSourceKind.HttpApi && srcDs!.Engine != DbEngine.HttpApi)
            {
                return (null, null, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "SourceKind mismatch",
                    detail: $"任务目标表 '{task.TargetTable}' 配置为 HttpApi 模式，但源数据源 '{srcDs.Name}' 引擎为 '{srcDs.Engine}'。"));
            }

            if (srcDs!.Engine == DbEngine.HttpApi && task.SourceKind != SyncSourceKind.HttpApi)
            {
                return (null, null, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "SourceKind mismatch",
                    detail: $"源数据源 '{srcDs.Name}' 为 HttpApi 引擎，对应任务的 SourceKind 必须为 HttpApi。"));
            }
        }

        Dictionary<Guid, JobDataSourceRefResponse> dataSourceRefs = dsById.ToDictionary(
            kv => kv.Key,
            kv => new JobDataSourceRefResponse
            {
                Id = kv.Value.Id,
                Name = kv.Value.Name,
                Engine = kv.Value.Engine,
                OwnerUserId = kv.Value.OwnerUserId,
                ShareScope = kv.Value.ShareScope
            });

        return (env, dataSourceRefs, null);
    }

    /// <summary>
    /// 一次性批量投影任务集合关联的数据源非敏感轻量摘要（仅查 Id/Name/Engine/OwnerUserId/ShareScope，零 N+1 且绝不触碰连接凭据）。
    /// </summary>
    internal static async Task<Dictionary<Guid, JobDataSourceRefResponse>> LoadDataSourceRefsAsync(
        SynchronizerDbContext db,
        IEnumerable<SyncTableTask> tasks,
        CancellationToken ct)
    {
        HashSet<Guid> dsIds = tasks
            .SelectMany(t => new[] { t.SourceDataSourceId, t.TargetDataSourceId })
            .ToHashSet();

        if (dsIds.Count == 0)
        {
            return [];
        }

        List<JobDataSourceRefResponse> rows = await db.DataSourceProfiles
            .AsNoTracking()
            .Where(d => dsIds.Contains(d.Id))
            .Select(d => new JobDataSourceRefResponse
            {
                Id = d.Id,
                Name = d.Name,
                Engine = d.Engine,
                OwnerUserId = d.OwnerUserId,
                ShareScope = d.ShareScope
            })
            .ToListAsync(ct);

        return rows.ToDictionary(r => r.Id);
    }

    private static ResourceAccessLevel ComputeEffectiveJobAccess(
        CurrentUserContext user,
        SyncJob job,
        IReadOnlyDictionary<Guid, SyncJobGrantPermission> grantMap,
        IResourceAccessGuard accessGuard)
    {
        if (user.IsAdmin)
        {
            return ResourceAccessLevel.Admin;
        }

        if (user.IsOperator && job.OwnerUserId.HasValue && job.OwnerUserId.Value == user.UserId)
        {
            return ResourceAccessLevel.Owner;
        }

        if (grantMap.TryGetValue(job.Id, out SyncJobGrantPermission perm))
        {
            SyncJobGrantPermission effective = accessGuard.ComputeEffectiveGrantPermission(user.Role, perm);
            return effective == SyncJobGrantPermission.Operate
                ? ResourceAccessLevel.Operate
                : ResourceAccessLevel.ReadOnly;
        }

        return ResourceAccessLevel.ReadOnly;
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
        for (int taskIndex = 0; taskIndex < requestedTasks.Count; taskIndex++)
        {
            UpsertSyncTableTaskRequest reqTask = requestedTasks[taskIndex];
            SyncTableTask mapped = ApiDtoMapper.ToTaskEntity(reqTask, job.Id, existingById, snapshot, defaultTaskOrder: taskIndex + 1);
            if (existingById.TryGetValue(mapped.Id, out SyncTableTask? tracked) && retainedIds.Add(mapped.Id))
            {
                tracked.Title = mapped.Title;
                tracked.Description = mapped.Description;
                tracked.ExecutionStage = mapped.ExecutionStage;
                tracked.IsEnabled = mapped.IsEnabled;
                tracked.SourceDataSourceId = mapped.SourceDataSourceId;
                tracked.SourceKind = mapped.SourceKind;
                tracked.SourceQuerySql = mapped.SourceQuerySql;
                tracked.SourceApiConfig = mapped.SourceApiConfig;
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
                // EF Core 关系修复（Relationship Fix-up）在 Add 时会自动将同 SyncJobId 的实体并入已追踪的 job.Tasks；
                // 仅在未包含时兜底追加，防止 List<SyncTableTask> 出现重复引用导致保存响应返回双份新建任务卡片。
                if (!job.Tasks.Contains(mapped))
                {
                    job.Tasks.Add(mapped);
                }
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

    internal static async Task<SyncRun?> LoadLatestRunForJobAsync(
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
