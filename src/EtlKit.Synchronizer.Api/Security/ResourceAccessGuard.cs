using System.Security.Claims;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Security;

/// <summary>
/// 当前已认证用户的最小身份上下文快照，由 <see cref="ClaimsPrincipal"/> 解析生成。
/// </summary>
/// <param name="UserId">当前登录用户主键 ID。</param>
/// <param name="Username">当前登录用户名。</param>
/// <param name="Role">实时核验后的最新 RBAC 角色。</param>
public sealed record CurrentUserContext(Guid UserId, string Username, UserRole Role)
{
    /// <summary>是否为系统管理员。</summary>
    public bool IsAdmin => Role == UserRole.Admin;

    /// <summary>是否为运维操作员。</summary>
    public bool IsOperator => Role == UserRole.Operator;

    /// <summary>是否为只读观察员。</summary>
    public bool IsViewer => Role == UserRole.Viewer;
}

/// <summary>
/// 数据源或同步作业所有者的最小展示摘要（用于响应 DTO 联表回显）。
/// </summary>
/// <param name="Username">所有者登录用户名。</param>
/// <param name="DisplayName">所有者页面展示名。</param>
public sealed record OwnerDisplayInfo(string Username, string DisplayName);

/// <summary>
/// 统一无状态行级数据权限与作业授权裁决器契约，集中执行所有权隔离、公共数据源分级共享与 <c>SyncJobGrants</c> 边界检查。
/// </summary>
public interface IResourceAccessGuard
{
    /// <summary>
    /// 从当前请求的 <see cref="ClaimsPrincipal"/> 解析 <see cref="CurrentUserContext"/>。
    /// </summary>
    CurrentUserContext ResolveCurrentUser(ClaimsPrincipal principal);

    /// <summary>
    /// 按 <c>min(UserRole, Permission)</c> 规则实时计算某条 <see cref="SyncJobGrant"/> 的最终生效权限，
    /// 确保被降级为 <see cref="UserRole.Viewer"/> 的用户原 <c>Operate</c> 授权立即失效。
    /// </summary>
    SyncJobGrantPermission ComputeEffectiveGrantPermission(UserRole userRole, SyncJobGrantPermission grantedPermission);

    /// <summary>
    /// 评估当前用户对指定数据源的实际有效访问级别；无权可见时返回 <see langword="null"/>。
    /// </summary>
    ResourceAccessLevel? EvaluateDataSourceAccess(CurrentUserContext user, DataSourceProfile dataSource);

    /// <summary>
    /// 将数据源查询裁剪至当前用户可见范围（管理员全量，操作员仅见自有与公共共享，观察员空集）。
    /// </summary>
    IQueryable<DataSourceProfile> ScopeVisibleDataSources(IQueryable<DataSourceProfile> query, CurrentUserContext user);

    /// <summary>
    /// 校验当前用户是否可查看或探测指定数据源（他人私有数据源与不存在统一返回 <c>404</c> 防 GUID 枚举）。
    /// </summary>
    IResult? EnsureCanViewDataSource(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId);

    /// <summary>
    /// 校验当前用户是否可将指定数据源用作同步源端（允许管理员、所有者、公共只读与公共读写；他人私有返 <c>404</c>）。
    /// </summary>
    IResult? EnsureCanUseAsSource(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId);

    /// <summary>
    /// 校验当前用户是否可将指定数据源用作同步目标端（公共只读数据源返 <c>403</c>，他人私有返 <c>404</c>）。
    /// </summary>
    IResult? EnsureCanUseAsTarget(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId);

    /// <summary>
    /// 校验当前用户是否可修改或删除指定数据源（他人私有返 <c>404</c>，他人公共共享返 <c>403</c>）。
    /// </summary>
    IResult? EnsureCanModifyDataSource(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId);

    /// <summary>
    /// 校验当前用户在编辑态测试/探库时是否可复用指定 <c>existingDataSourceId</c> 的已加密凭据（仅管理员或所有者可复用）。
    /// </summary>
    IResult? EnsureCanReuseDataSourceCredentials(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId);

    /// <summary>
    /// 拦截非管理员提交高危或公共共享数据源参数（<c>ShareScope != Private</c> 或 <c>TrustedForLocalInfile == true</c> 均返 <c>403</c>）。
    /// </summary>
    IResult? EnsureCanSetPrivilegedDataSourceOptions(
        CurrentUserContext user,
        DataSourceShareScope? requestedShareScope,
        bool requestedTrustedForLocalInfile);

    /// <summary>
    /// 将同步作业查询裁剪至当前用户可见范围（管理员全量，操作员见自有及被授权作业，观察员仅见被显式授权作业）。
    /// </summary>
    IQueryable<SyncJob> ScopeVisibleJobs(SynchronizerDbContext db, CurrentUserContext user);

    /// <summary>
    /// 将运行历史查询严格继承父作业可见范围进行裁剪。
    /// </summary>
    IQueryable<SyncRun> ScopeVisibleRuns(SynchronizerDbContext db, CurrentUserContext user);

    /// <summary>
    /// 查询当前用户对指定作业 ID 的实时有效访问级别；作业不存在或无权可见时返回 <see langword="null"/>。
    /// </summary>
    Task<ResourceAccessLevel?> GetJobAccessAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        Guid jobId,
        CancellationToken ct);

    /// <summary>
    /// 基于已加载的 <see cref="SyncJob"/> 实体评估当前用户的实时有效访问级别；无权可见时返回 <see langword="null"/>。
    /// </summary>
    Task<ResourceAccessLevel?> GetJobAccessAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        SyncJob job,
        CancellationToken ct);

    /// <summary>
    /// 校验当前用户是否可执行作业运维操作（触发、启停、取消运行）：不可见返 <c>404</c>，仅只读返 <c>403</c>。
    /// </summary>
    IResult? EnsureCanOperateJob(ResourceAccessLevel? access, Guid jobId);

    /// <summary>
    /// 校验当前用户是否可执行作业管理操作（更新配置、删除、管理授权成员）：不可见返 <c>404</c>，替班或只读成员返 <c>403</c>。
    /// </summary>
    IResult? EnsureCanManageJob(ResourceAccessLevel? access, Guid jobId);

    /// <summary>
    /// 批量加载一组所有者用户 ID 对应的用户名与展示名映射，避免列表查询 N+1。
    /// </summary>
    Task<Dictionary<Guid, OwnerDisplayInfo>> LoadOwnerInfoMapAsync(
        SynchronizerDbContext db,
        IEnumerable<Guid?> ownerIds,
        CancellationToken ct);
}

/// <summary>
/// <see cref="IResourceAccessGuard"/> 的无状态默认实现（注册为 <c>Singleton</c>）。
/// </summary>
public sealed class ResourceAccessGuard : IResourceAccessGuard
{
    /// <inheritdoc />
    public CurrentUserContext ResolveCurrentUser(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        string? rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        string? username = principal.FindFirstValue(ClaimTypes.Name);
        string? rawRole = principal.FindFirstValue(ClaimTypes.Role);

        if (!Guid.TryParse(rawId, out Guid userId) ||
            string.IsNullOrWhiteSpace(username) ||
            !Enum.TryParse<UserRole>(rawRole, ignoreCase: false, out UserRole role) ||
            !Enum.IsDefined(role))
        {
            throw new UnauthorizedAccessException("无法从当前认证上下文解析有效的用户身份与角色声明。");
        }

        return new CurrentUserContext(userId, username, role);
    }

    /// <inheritdoc />
    public SyncJobGrantPermission ComputeEffectiveGrantPermission(UserRole userRole, SyncJobGrantPermission grantedPermission) =>
        // 角色降级实时封顶原因：若某 Operator 被管理员降级为 Viewer，数据库中可能残留历史 Operate 授权记录；
        // 运行期强制按 min(Role, Permission) 封顶为 ReadOnly，杜绝降级后残留越权执行窗口。
        userRole == UserRole.Viewer ? SyncJobGrantPermission.ReadOnly : grantedPermission;

    /// <inheritdoc />
    public ResourceAccessLevel? EvaluateDataSourceAccess(CurrentUserContext user, DataSourceProfile dataSource)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(dataSource);

        if (user.IsViewer)
        {
            return null;
        }

        if (user.IsAdmin)
        {
            return ResourceAccessLevel.Admin;
        }

        if (dataSource.OwnerUserId.HasValue && dataSource.OwnerUserId.Value == user.UserId)
        {
            return ResourceAccessLevel.Owner;
        }

        return dataSource.ShareScope switch
        {
            DataSourceShareScope.SharedReadWrite => ResourceAccessLevel.Operate,
            DataSourceShareScope.SharedReadOnly => ResourceAccessLevel.ReadOnly,
            _ => null
        };
    }

    /// <inheritdoc />
    public IQueryable<DataSourceProfile> ScopeVisibleDataSources(IQueryable<DataSourceProfile> query, CurrentUserContext user)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(user);

        if (user.IsAdmin)
        {
            return query;
        }

        if (user.IsOperator)
        {
            Guid userId = user.UserId;
            return query.Where(d => d.OwnerUserId == userId || d.ShareScope != DataSourceShareScope.Private);
        }

        return query.Where(_ => false);
    }

    /// <inheritdoc />
    public IResult? EnsureCanViewDataSource(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId)
    {
        if (dataSource is null || EvaluateDataSourceAccess(user, dataSource) is null)
        {
            return BuildDataSourceNotFound(dataSourceId);
        }

        return null;
    }

    /// <inheritdoc />
    public IResult? EnsureCanUseAsSource(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId) =>
        EnsureCanViewDataSource(user, dataSource, dataSourceId);

    /// <inheritdoc />
    public IResult? EnsureCanUseAsTarget(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId)
    {
        if (dataSource is null)
        {
            return BuildDataSourceNotFound(dataSourceId);
        }

        ResourceAccessLevel? access = EvaluateDataSourceAccess(user, dataSource);
        if (access is null)
        {
            // 对无权可见的他人私有数据源统一返回 404，防止通过目标端校验接口枚举私有库 GUID。
            return BuildDataSourceNotFound(dataSourceId);
        }

        if (access == ResourceAccessLevel.ReadOnly)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "数据源仅允许作为只读源端",
                detail: $"数据源 '{dataSource.Name}' 为公共只读数据源（SharedReadOnly），不允许作为同步目标端或执行 DDL 写入。");
        }

        return null;
    }

    /// <inheritdoc />
    public IResult? EnsureCanModifyDataSource(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId)
    {
        if (dataSource is null)
        {
            return BuildDataSourceNotFound(dataSourceId);
        }

        if (user.IsAdmin || (user.IsOperator && dataSource.OwnerUserId == user.UserId))
        {
            return null;
        }

        // 区分他人私有（404 防枚举）与公共共享库（403 明确告知仅管理员或所有者可编辑/删除）。
        if (dataSource.ShareScope == DataSourceShareScope.Private)
        {
            return BuildDataSourceNotFound(dataSourceId);
        }

        return Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "无权修改或删除共享数据源",
            detail: $"数据源 '{dataSource.Name}' 归属其他用户或为公共共享数据源，仅系统管理员或所有者可修改或删除。");
    }

    /// <inheritdoc />
    public IResult? EnsureCanReuseDataSourceCredentials(CurrentUserContext user, DataSourceProfile? dataSource, Guid dataSourceId)
    {
        if (dataSource is null)
        {
            return BuildDataSourceNotFound(dataSourceId);
        }

        if (user.IsAdmin || (user.IsOperator && dataSource.OwnerUserId == user.UserId))
        {
            return null;
        }

        if (dataSource.ShareScope == DataSourceShareScope.Private)
        {
            return BuildDataSourceNotFound(dataSourceId);
        }

        return Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "无权复用他人数据源凭据",
            detail: $"仅系统管理员或数据源 '{dataSource.Name}' 的所有者可在编辑态复用已保存的加密凭据。");
    }

    /// <inheritdoc />
    public IResult? EnsureCanSetPrivilegedDataSourceOptions(
        CurrentUserContext user,
        DataSourceShareScope? requestedShareScope,
        bool requestedTrustedForLocalInfile)
    {
        if (user.IsAdmin)
        {
            return null;
        }

        if (requestedShareScope.HasValue && requestedShareScope.Value != DataSourceShareScope.Private)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "无权发布公共共享数据源",
                detail: "仅系统管理员可将数据源共享范围设置为 SharedReadOnly 或 SharedReadWrite。");
        }

        if (requestedTrustedForLocalInfile)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "无权开启 MySQL LocalInfile 门控",
                detail: "为防范本地文件读取风险，仅系统管理员可开启 TrustedForLocalInfile 选项。");
        }

        return null;
    }

    /// <inheritdoc />
    public IQueryable<SyncJob> ScopeVisibleJobs(SynchronizerDbContext db, CurrentUserContext user)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(user);

        if (user.IsAdmin)
        {
            return db.SyncJobs;
        }

        Guid userId = user.UserId;
        if (user.IsOperator)
        {
            return db.SyncJobs.Where(j =>
                j.OwnerUserId == userId ||
                db.SyncJobGrants.Any(g => g.SyncJobId == j.Id && g.UserId == userId));
        }

        // Viewer 纯净定向授权：默认空视野，仅可见 SyncJobGrants 显式分配给本人的作业。
        return db.SyncJobs.Where(j =>
            db.SyncJobGrants.Any(g => g.SyncJobId == j.Id && g.UserId == userId));
    }

    /// <inheritdoc />
    public IQueryable<SyncRun> ScopeVisibleRuns(SynchronizerDbContext db, CurrentUserContext user)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(user);

        if (user.IsAdmin)
        {
            return db.SyncRuns;
        }

        Guid userId = user.UserId;
        if (user.IsOperator)
        {
            return db.SyncRuns.Where(r => db.SyncJobs.Any(j =>
                j.Id == r.SyncJobId &&
                (j.OwnerUserId == userId || db.SyncJobGrants.Any(g => g.SyncJobId == j.Id && g.UserId == userId))));
        }

        return db.SyncRuns.Where(r =>
            db.SyncJobGrants.Any(g => g.SyncJobId == r.SyncJobId && g.UserId == userId));
    }

    /// <inheritdoc />
    public async Task<ResourceAccessLevel?> GetJobAccessAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        Guid jobId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(user);

        var jobRow = await db.SyncJobs
            .AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => new { j.Id, j.OwnerUserId })
            .FirstOrDefaultAsync(ct);

        if (jobRow is null)
        {
            return null;
        }

        return await EvaluateLoadedJobAccessAsync(db, user, jobRow.Id, jobRow.OwnerUserId, ct);
    }

    /// <inheritdoc />
    public Task<ResourceAccessLevel?> GetJobAccessAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        SyncJob job,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(job);

        return EvaluateLoadedJobAccessAsync(db, user, job.Id, job.OwnerUserId, ct);
    }

    /// <inheritdoc />
    public IResult? EnsureCanOperateJob(ResourceAccessLevel? access, Guid jobId)
    {
        if (access is null)
        {
            return BuildJobNotFound(jobId);
        }

        if (access == ResourceAccessLevel.ReadOnly)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "当前仅拥有作业只读权限",
                detail: "仅系统管理员、作业所有者或持有 Operate 替班授权的运维操作员可执行触发、启停或取消运行操作。");
        }

        return null;
    }

    /// <inheritdoc />
    public IResult? EnsureCanManageJob(ResourceAccessLevel? access, Guid jobId)
    {
        if (access is null)
        {
            return BuildJobNotFound(jobId);
        }

        if (access is ResourceAccessLevel.ReadOnly or ResourceAccessLevel.Operate)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "无权管理该同步作业",
                detail: "仅系统管理员或作业所有者可修改作业配置、删除作业或管理作业共享授权成员。");
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, OwnerDisplayInfo>> LoadOwnerInfoMapAsync(
        SynchronizerDbContext db,
        IEnumerable<Guid?> ownerIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ownerIds);

        List<Guid> distinctIds = ownerIds
            .Where(id => id.HasValue && id.Value != Guid.Empty)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (distinctIds.Count == 0)
        {
            return [];
        }

        var rows = await db.UserAccounts
            .AsNoTracking()
            .Where(u => distinctIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Username, u.DisplayName })
            .ToListAsync(ct);

        return rows.ToDictionary(r => r.Id, r => new OwnerDisplayInfo(r.Username, r.DisplayName));
    }

    private async Task<ResourceAccessLevel?> EvaluateLoadedJobAccessAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        Guid jobId,
        Guid? ownerUserId,
        CancellationToken ct)
    {
        if (user.IsAdmin)
        {
            return ResourceAccessLevel.Admin;
        }

        if (user.IsOperator && ownerUserId.HasValue && ownerUserId.Value == user.UserId)
        {
            return ResourceAccessLevel.Owner;
        }

        SyncJobGrantPermission? grantedPermission = await db.SyncJobGrants
            .AsNoTracking()
            .Where(g => g.SyncJobId == jobId && g.UserId == user.UserId)
            .Select(g => (SyncJobGrantPermission?)g.Permission)
            .FirstOrDefaultAsync(ct);

        if (!grantedPermission.HasValue)
        {
            return null;
        }

        SyncJobGrantPermission effective = ComputeEffectiveGrantPermission(user.Role, grantedPermission.Value);
        return effective == SyncJobGrantPermission.Operate
            ? ResourceAccessLevel.Operate
            : ResourceAccessLevel.ReadOnly;
    }

    private static IResult BuildDataSourceNotFound(Guid dataSourceId) =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "DataSource not found",
            detail: $"DataSource '{dataSourceId}' does not exist.");

    private static IResult BuildJobNotFound(Guid jobId) =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "SyncJob not found",
            detail: $"SyncJob '{jobId}' does not exist.");
}
