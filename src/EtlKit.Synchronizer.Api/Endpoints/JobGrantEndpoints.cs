using System.Security.Claims;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Orchestration;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 同步作业显式共享授权（<c>SyncJobGrants</c>）与管理员所有权移交子端点注册器。
/// </summary>
internal static class JobGrantEndpoints
{
    /// <summary>
    /// 在 <c>/api/jobs</c> 路由组下挂载作业成员授权查询、新增/更新、撤销以及所有权移交端点。
    /// </summary>
    public static void MapJobGrantEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/{id:guid}/grants", GetJobGrantsAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("获取指定同步作业的成员共享授权清单（仅系统管理员或作业所有者可查看）")
            .Produces<IReadOnlyList<SyncJobGrantResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/grants", UpsertJobGrantAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("为指定同步作业新增或更新成员共享授权（禁止授给管理员/所有者，Viewer 仅限 ReadOnly）")
            .Produces<SyncJobGrantResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/grants/{userId:guid}/delete", DeleteJobGrantAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("撤销指定成员对同步作业的共享授权（仅系统管理员或作业所有者可执行）")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/transfer-owner", TransferJobOwnerAsync)
            .RequireAuthorization(AuthPolicies.RequireAdmin)
            .WithSummary("系统管理员将单个同步作业所有权移交给指定启用的 Admin 或 Operator")
            .Produces<SyncJobSummaryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>
    /// 加载指定作业的全部共享授权响应清单，自动按 <c>min(UserRole, Permission)</c> 计算实时生效权限。
    /// </summary>
    internal static async Task<List<SyncJobGrantResponse>> LoadGrantsForJobAsync(
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        Guid jobId,
        CancellationToken ct)
    {
        var rows = await (
            from g in db.SyncJobGrants.AsNoTracking()
            join j in db.SyncJobs.AsNoTracking() on g.SyncJobId equals j.Id
            join u in db.UserAccounts.AsNoTracking() on g.UserId equals u.Id
            join granter in db.UserAccounts.AsNoTracking() on g.GrantedByUserId equals granter.Id into granterGroup
            from granter in granterGroup.DefaultIfEmpty()
            where g.SyncJobId == jobId
            orderby u.Username
            select new
            {
                g.SyncJobId,
                JobName = j.Name,
                g.UserId,
                u.Username,
                u.DisplayName,
                u.Role,
                g.Permission,
                GrantedByUsername = granter != null ? granter.Username : null,
                g.GrantedAtUtc
            })
            .ToListAsync(ct);

        return rows.Select(r => new SyncJobGrantResponse
        {
            SyncJobId = r.SyncJobId,
            JobName = r.JobName,
            UserId = r.UserId,
            Username = r.Username,
            DisplayName = r.DisplayName,
            UserRole = r.Role,
            Permission = r.Permission,
            EffectivePermission = accessGuard.ComputeEffectiveGrantPermission(r.Role, r.Permission),
            GrantedByUsername = r.GrantedByUsername,
            GrantedAtUtc = r.GrantedAtUtc
        }).ToList();
    }

    /// <summary>
    /// 加载指定用户被授予的全部同步作业共享清单，供管理员用户侧授权界面使用。
    /// </summary>
    internal static async Task<List<SyncJobGrantResponse>> LoadGrantsForUserAsync(
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        Guid userId,
        CancellationToken ct)
    {
        var rows = await (
            from g in db.SyncJobGrants.AsNoTracking()
            join j in db.SyncJobs.AsNoTracking() on g.SyncJobId equals j.Id
            join u in db.UserAccounts.AsNoTracking() on g.UserId equals u.Id
            join granter in db.UserAccounts.AsNoTracking() on g.GrantedByUserId equals granter.Id into granterGroup
            from granter in granterGroup.DefaultIfEmpty()
            where g.UserId == userId
            orderby j.Name
            select new
            {
                g.SyncJobId,
                JobName = j.Name,
                g.UserId,
                u.Username,
                u.DisplayName,
                u.Role,
                g.Permission,
                GrantedByUsername = granter != null ? granter.Username : null,
                g.GrantedAtUtc
            })
            .ToListAsync(ct);

        return rows.Select(r => new SyncJobGrantResponse
        {
            SyncJobId = r.SyncJobId,
            JobName = r.JobName,
            UserId = r.UserId,
            Username = r.Username,
            DisplayName = r.DisplayName,
            UserRole = r.Role,
            Permission = r.Permission,
            EffectivePermission = accessGuard.ComputeEffectiveGrantPermission(r.Role, r.Permission),
            GrantedByUsername = r.GrantedByUsername,
            GrantedAtUtc = r.GrantedAtUtc
        }).ToList();
    }

    private static async Task<IResult> GetJobGrantsAsync(
        Guid id,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        ResourceAccessLevel? access = await accessGuard.GetJobAccessAsync(db, user, id, ct);
        IResult? manageError = accessGuard.EnsureCanManageJob(access, id);
        if (manageError is not null)
        {
            return manageError;
        }

        List<SyncJobGrantResponse> grants = await LoadGrantsForJobAsync(db, accessGuard, id, ct);
        return Results.Ok(grants);
    }

    private static async Task<IResult> UpsertJobGrantAsync(
        Guid id,
        UpsertJobGrantRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        CancellationToken ct)
    {
        CurrentUserContext currentUser = accessGuard.ResolveCurrentUser(principal);
        SyncJob? job = await db.SyncJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
        ResourceAccessLevel? access = job is null
            ? null
            : await accessGuard.GetJobAccessAsync(db, currentUser, job, ct);
        IResult? manageError = accessGuard.EnsureCanManageJob(access, id);
        if (manageError is not null || job is null)
        {
            return manageError!;
        }

        if (request.UserId == Guid.Empty)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标用户 ID 无效",
                detail: "必须指定有效的目标用户 ID。");
        }

        if (!Enum.IsDefined(request.Permission))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "无效的作业授权级别",
                detail: $"授权级别 '{request.Permission}' 不是有效的 SyncJobGrantPermission。");
        }

        UserAccount? targetUser = await db.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == request.UserId, ct);
        if (targetUser is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "目标用户不存在",
                detail: $"未找到 ID 为 '{request.UserId}' 的用户账号。");
        }

        if (!targetUser.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标用户已禁用",
                detail: $"用户 '{targetUser.Username}' 处于禁用状态，无法授予作业权限。");
        }

        if (targetUser.Role == UserRole.Admin)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "无需向管理员授作业权限",
                detail: $"用户 '{targetUser.Username}' 为系统管理员，默认拥有全部作业的完全控制权，不允许重复授权。");
        }

        if (job.OwnerUserId.HasValue && job.OwnerUserId.Value == targetUser.Id)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "禁止向作业所有者授权",
                detail: $"用户 '{targetUser.Username}' 已经是该作业的所有者，无需添加共享授权。");
        }

        if (targetUser.Role == UserRole.Viewer && request.Permission == SyncJobGrantPermission.Operate)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Viewer 仅允许授予只读权限",
                detail: $"用户 '{targetUser.Username}' 的角色为只读观察员（Viewer），禁止授予 Operate 运维操作权限。");
        }

        DateTime nowUtc = DateTime.UtcNow;
        SyncJobGrant? existing = await db.SyncJobGrants
            .FirstOrDefaultAsync(g => g.SyncJobId == job.Id && g.UserId == targetUser.Id, ct);

        if (existing is null)
        {
            existing = new SyncJobGrant
            {
                SyncJobId = job.Id,
                UserId = targetUser.Id,
                Permission = request.Permission,
                GrantedByUserId = currentUser.UserId,
                GrantedAtUtc = nowUtc
            };
            db.SyncJobGrants.Add(existing);
        }
        else
        {
            existing.Permission = request.Permission;
            existing.GrantedByUserId = currentUser.UserId;
            existing.GrantedAtUtc = nowUtc;
        }

        await db.SaveChangesAsync(ct);

        return Results.Ok(new SyncJobGrantResponse
        {
            SyncJobId = job.Id,
            JobName = job.Name,
            UserId = targetUser.Id,
            Username = targetUser.Username,
            DisplayName = targetUser.DisplayName,
            UserRole = targetUser.Role,
            Permission = existing.Permission,
            EffectivePermission = accessGuard.ComputeEffectiveGrantPermission(targetUser.Role, existing.Permission),
            GrantedByUsername = currentUser.Username,
            GrantedAtUtc = existing.GrantedAtUtc
        });
    }

    private static async Task<IResult> DeleteJobGrantAsync(
        Guid id,
        Guid userId,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        CancellationToken ct)
    {
        CurrentUserContext currentUser = accessGuard.ResolveCurrentUser(principal);
        ResourceAccessLevel? access = await accessGuard.GetJobAccessAsync(db, currentUser, id, ct);
        IResult? manageError = accessGuard.EnsureCanManageJob(access, id);
        if (manageError is not null)
        {
            return manageError;
        }

        await db.SyncJobGrants
            .Where(g => g.SyncJobId == id && g.UserId == userId)
            .ExecuteDeleteAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> TransferJobOwnerAsync(
        Guid id,
        TransferOwnerRequest request,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        SyncJob? job = await db.SyncJobs
            .Include(j => j.Tasks)
            .FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "SyncJob not found",
                detail: $"SyncJob '{id}' does not exist.");
        }

        if (request.TargetUserId == Guid.Empty)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标所有者 ID 无效",
                detail: "必须指定有效的接收用户 ID。");
        }

        UserAccount? targetUser = await db.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == request.TargetUserId, ct);
        if (targetUser is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "目标用户不存在",
                detail: $"未找到 ID 为 '{request.TargetUserId}' 的用户账号。");
        }

        if (!targetUser.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标用户已禁用",
                detail: $"用户 '{targetUser.Username}' 处于禁用状态，无法接收作业所有权。");
        }

        if (targetUser.Role == UserRole.Viewer)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "禁止将作业过户给只读观察员",
                detail: $"用户 '{targetUser.Username}' 角色为 Viewer，作业所有者必须为已启用的 Admin 或 Operator。");
        }

        job.OwnerUserId = targetUser.Id;
        job.UpdatedAtUtc = DateTime.UtcNow;

        // 过户后目标用户成为新 Owner，自动移除其此前可能持有的同作业共享记录，避免权限冗余。
        await db.SyncJobGrants
            .Where(g => g.SyncJobId == job.Id && g.UserId == targetUser.Id)
            .ExecuteDeleteAsync(ct);

        await db.SaveChangesAsync(ct);

        SyncRun? latestRun = await JobEndpoints.LoadLatestRunForJobAsync(db, job.Id, ct);
        Dictionary<Guid, JobDataSourceRefResponse> dataSourceRefs = await JobEndpoints.LoadDataSourceRefsAsync(db, job.Tasks, ct);
        bool isRunning = (orchestrator is NativeSyncJobOrchestrator native && native.IsJobActive(job.Id)) ||
            (latestRun is not null && orchestrator.GetActiveRunIds().Contains(latestRun.Id));
        var ownerInfo = new OwnerDisplayInfo(targetUser.Username, targetUser.DisplayName);

        return Results.Ok(ApiDtoMapper.ToSummaryResponse(
            job,
            latestRun,
            isRunning,
            DateTime.UtcNow,
            ownerInfo,
            ResourceAccessLevel.Admin,
            dataSourceRefs));
    }
}
