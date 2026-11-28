using System.Security.Claims;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 系统用户账号与 RBAC 角色管理（<c>/api/users</c>，仅限 <c>Admin</c> 访问）OpenAPI 端点注册器。
/// </summary>
public static class UserEndpoints
{
    /// <summary>
    /// 注册用户列表查询、创建、角色与状态更新、管理员重置密码及受保护删除端点。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>用户管理路由组构建器。</returns>
    public static RouteGroupBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/users")
            .WithTags("Users")
            .RequireAuthorization(AuthPolicies.RequireAdmin);

        group.MapGet("/", GetUsersAsync)
            .WithSummary("获取所有系统用户账号列表（仅系统管理员可见）")
            .Produces<IReadOnlyList<AuthUserResponse>>(StatusCodes.Status200OK);

        group.MapPost("/", CreateUserAsync)
            .WithSummary("创建新的系统用户账号并分配 RBAC 角色")
            .Produces<AuthUserResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/update", UpdateUserAsync)
            .WithSummary("更新用户展示名、RBAC 角色或启用状态（禁止自停/自降级与停用末管理员；禁用时立即清除全部会话）")
            .Produces<AuthUserResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/status", SetUserEnabledAsync)
            .WithSummary("快捷切换用户启用或停用状态（禁止自停与停用末管理员；停用立即删除全部活跃会话，启用同步清理锁定态）")
            .Produces<AuthUserResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/unlock", UnlockUserAsync)
            .WithSummary("管理员一键解除目标用户因连续登录失败触发的防爆破锁定并清零失败计数")
            .Produces<AuthUserResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/reset-password", ResetUserPasswordAsync)
            .WithSummary("管理员重置目标用户密码并立即吊销其全部活跃会话")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/delete", DeleteUserAsync)
            .WithSummary("删除系统用户账号（禁止删除当前登录账号、最后一个启用管理员或仍持有数据源/作业资产的账号）")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}/grants", GetUserGrantsAsync)
            .WithSummary("查询指定用户当前被授予的全部同步作业共享授权清单（仅系统管理员可见）")
            .Produces<IReadOnlyList<SyncJobGrantResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/grants/sync", SyncUserGrantsAsync)
            .WithSummary("原子同步指定用户被授权的同步作业清单（对 Viewer 自动拒绝 Operate 级别）")
            .Produces<IReadOnlyList<SyncJobGrantResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/transfer-assets", TransferUserAssetsAsync)
            .WithSummary("单事务将指定用户名下全部数据源与同步作业一键过户给目标启用 Admin 或 Operator")
            .Produces<TransferUserAssetsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> GetUsersAsync(
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        List<UserAccount> users = await db.UserAccounts
            .AsNoTracking()
            .OrderBy(u => u.Username)
            .ToListAsync(ct);

        return Results.Ok(users.Select(ApiDtoMapper.ToResponse).ToList());
    }

    private static async Task<IResult> CreateUserAsync(
        CreateUserRequest request,
        SynchronizerDbContext db,
        IPasswordHasher passwordHasher,
        CancellationToken ct)
    {
        if (!OpaqueBearerTokenHelper.IsValidUsername(request.Username))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "用户名格式无效",
                detail: "用户名长度须为 3..64 位，且仅允许字母、数字及 . _ - 字符。");
        }

        if (!OpaqueBearerTokenHelper.IsValidPassword(request.Password))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "密码不符合长度要求",
                detail: $"密码长度必须介于 {OpaqueBearerTokenHelper.MinPasswordLength} 到 {OpaqueBearerTokenHelper.MaxPasswordLength} 个字符之间。");
        }

        if (!Enum.IsDefined(request.Role))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "无效的用户角色",
                detail: $"角色值 '{request.Role}' 不是有效的 UserRole。");
        }

        string trimmedUsername = request.Username.Trim();
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? trimmedUsername
            : request.DisplayName.Trim();
        if (displayName.Length > OpaqueBearerTokenHelper.MaxDisplayNameLength)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "展示名称过长",
                detail: $"展示名称长度不得超过 {OpaqueBearerTokenHelper.MaxDisplayNameLength} 个字符。");
        }

        string normalizedUsername = OpaqueBearerTokenHelper.NormalizeUsername(trimmedUsername);
        bool exists = await db.UserAccounts
            .AsNoTracking()
            .AnyAsync(u => u.NormalizedUsername == normalizedUsername, ct);
        if (exists)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "用户名已存在",
                detail: $"用户名 '{trimmedUsername}' 已被占用（忽略大小写）。");
        }

        DateTime nowUtc = DateTime.UtcNow;
        var entity = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = trimmedUsername,
            NormalizedUsername = normalizedUsername,
            DisplayName = displayName,
            PasswordHash = passwordHasher.HashPassword(request.Password),
            Role = request.Role,
            IsEnabled = true,
            MustChangePassword = request.MustChangePassword ?? false,
            FailedLoginAttempts = 0,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };

        db.UserAccounts.Add(entity);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/api/users/{entity.Id}", ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> UpdateUserAsync(
        Guid id,
        UpdateUserRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "展示名称不能为空",
                detail: "用户展示名称不能为空。");
        }

        string trimmedDisplayName = request.DisplayName.Trim();
        if (trimmedDisplayName.Length > OpaqueBearerTokenHelper.MaxDisplayNameLength)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "展示名称过长",
                detail: $"展示名称长度不得超过 {OpaqueBearerTokenHelper.MaxDisplayNameLength} 个字符。");
        }

        if (!Enum.IsDefined(request.Role))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "无效的用户角色",
                detail: $"角色值 '{request.Role}' 不是有效的 UserRole。");
        }

        UserAccount? entity = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        // 防自停/自降级保护：即使系统中存在多名管理员，也禁止当前登录管理员停用自己或将自身角色降级，避免误操作瞬间失去管理会话。
        if (AuthEndpoints.TryGetUserId(principal, out Guid currentUserId) && currentUserId == id)
        {
            if (!request.IsEnabled)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "禁止停用当前账号",
                    detail: "无法停用当前正在登录的管理员账号。");
            }

            if (request.Role != UserRole.Admin)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "禁止降级当前账号角色",
                    detail: "无法将当前正在登录的管理员账号降级为非管理员角色。");
            }
        }

        // 末管理员熔断保护：禁止禁用或降级系统中最后一个处于启用状态的 Admin，防止系统永久失去管理入口。
        bool losingActiveAdmin = entity.Role == UserRole.Admin && entity.IsEnabled &&
            (request.Role != UserRole.Admin || !request.IsEnabled);
        if (losingActiveAdmin)
        {
            int otherEnabledAdmins = await db.UserAccounts
                .AsNoTracking()
                .CountAsync(u => u.Id != id && u.Role == UserRole.Admin && u.IsEnabled, ct);
            if (otherEnabledAdmins == 0)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "禁止操作最后一个管理员",
                    detail: "系统至少需要保留一个启用的管理员账号，无法禁用或降级最后一个管理员。");
            }
        }

        bool wasEnabled = entity.IsEnabled;
        DateTime nowUtc = DateTime.UtcNow;
        entity.DisplayName = trimmedDisplayName;
        entity.Role = request.Role;
        entity.IsEnabled = request.IsEnabled;
        entity.UpdatedAtUtc = nowUtc;

        // 禁用用户时必须立即删除该用户全部活跃会话实现在线即踢；从停用恢复启用时同步清理旧锁定计数避免误拦。
        if (!request.IsEnabled)
        {
            await db.AuthSessions
                .Where(s => s.UserId == id)
                .ExecuteDeleteAsync(ct);
        }
        else if (!wasEnabled)
        {
            entity.FailedLoginAttempts = 0;
            entity.LockoutEndUtc = null;
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> SetUserEnabledAsync(
        Guid id,
        SetUserEnabledRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        UserAccount? entity = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        if (!request.IsEnabled)
        {
            // 防自停保护：禁止管理员停用当前正在操作的自身账号。
            if (AuthEndpoints.TryGetUserId(principal, out Guid currentUserId) && currentUserId == id)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "禁止停用当前账号",
                    detail: "无法停用当前正在登录的管理员账号。");
            }

            // 末管理员熔断保护：禁止停用系统中最后一个启用状态的管理员。
            if (entity.Role == UserRole.Admin && entity.IsEnabled)
            {
                int otherEnabledAdmins = await db.UserAccounts
                    .AsNoTracking()
                    .CountAsync(u => u.Id != id && u.Role == UserRole.Admin && u.IsEnabled, ct);
                if (otherEnabledAdmins == 0)
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status409Conflict,
                        title: "禁止停用最后一个管理员",
                        detail: "系统至少需要保留一个启用的管理员账号，无法停用最后一个管理员。");
                }
            }
        }

        DateTime nowUtc = DateTime.UtcNow;
        entity.IsEnabled = request.IsEnabled;
        entity.UpdatedAtUtc = nowUtc;

        if (!request.IsEnabled)
        {
            // 停用账号时直接清除 AuthSessions 中该用户全部活跃会话，确保既有 Bearer Token 立即返回 401。
            await db.AuthSessions
                .Where(s => s.UserId == id)
                .ExecuteDeleteAsync(ct);
        }
        else
        {
            // 重新启用时同步清零历史登录失败计数与锁定截止时间，确保恢复后可立即正常登录。
            entity.FailedLoginAttempts = 0;
            entity.LockoutEndUtc = null;
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> UnlockUserAsync(
        Guid id,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        UserAccount? entity = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        entity.FailedLoginAttempts = 0;
        entity.LockoutEndUtc = null;
        entity.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Results.Ok(ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> ResetUserPasswordAsync(
        Guid id,
        ResetUserPasswordRequest request,
        SynchronizerDbContext db,
        IPasswordHasher passwordHasher,
        CancellationToken ct)
    {
        if (!OpaqueBearerTokenHelper.IsValidPassword(request.NewPassword))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "密码不符合长度要求",
                detail: $"密码长度必须介于 {OpaqueBearerTokenHelper.MinPasswordLength} 到 {OpaqueBearerTokenHelper.MaxPasswordLength} 个字符之间。");
        }

        UserAccount? entity = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        DateTime nowUtc = DateTime.UtcNow;
        entity.PasswordHash = passwordHasher.HashPassword(request.NewPassword);
        entity.MustChangePassword = request.MustChangePassword ?? true;
        entity.FailedLoginAttempts = 0;
        entity.LockoutEndUtc = null;
        entity.UpdatedAtUtc = nowUtc;

        // 管理员重置密码后立即吊销目标用户全部既有会话，强制其凭新密码重新认证。
        await db.AuthSessions
            .Where(s => s.UserId == id && s.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAtUtc, nowUtc), ct);

        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteUserAsync(
        Guid id,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        if (AuthEndpoints.TryGetUserId(principal, out Guid currentUserId) && currentUserId == id)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "禁止删除当前账号",
                detail: "无法删除当前正在登录的管理员账号。");
        }

        UserAccount? entity = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        if (entity.Role == UserRole.Admin && entity.IsEnabled)
        {
            int otherEnabledAdmins = await db.UserAccounts
                .AsNoTracking()
                .CountAsync(u => u.Id != id && u.Role == UserRole.Admin && u.IsEnabled, ct);
            if (otherEnabledAdmins == 0)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "禁止删除最后一个管理员",
                    detail: "系统至少需要保留一个启用的管理员账号，无法删除最后一个管理员。");
            }
        }

        // 离职资产保护：若目标用户仍持有数据源或同步作业，必须先执行一键资产过户，避免产生无主资产或外键删除失败。
        int ownedDataSources = await db.DataSourceProfiles
            .AsNoTracking()
            .CountAsync(d => d.OwnerUserId == id, ct);
        int ownedJobs = await db.SyncJobs
            .AsNoTracking()
            .CountAsync(j => j.OwnerUserId == id, ct);
        if (ownedDataSources > 0 || ownedJobs > 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "用户仍持有数据源或作业资产",
                detail: $"用户 '{entity.Username}' 名下仍持有 {ownedDataSources} 个数据源与 {ownedJobs} 个同步作业，请先执行资产过户（POST /api/users/{id}/transfer-assets）后再删除账号。");
        }

        await db.AuthSessions
            .Where(s => s.UserId == id)
            .ExecuteDeleteAsync(ct);

        db.UserAccounts.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GetUserGrantsAsync(
        Guid id,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        CancellationToken ct)
    {
        bool userExists = await db.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == id, ct);
        if (!userExists)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        List<SyncJobGrantResponse> grants = await JobGrantEndpoints.LoadGrantsForUserAsync(db, accessGuard, id, ct);
        return Results.Ok(grants);
    }

    private static async Task<IResult> SyncUserGrantsAsync(
        Guid id,
        SyncUserJobGrantsRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        CancellationToken ct)
    {
        CurrentUserContext adminUser = accessGuard.ResolveCurrentUser(principal);
        UserAccount? targetUser = await db.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id, ct);
        if (targetUser is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        if (!targetUser.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标用户已禁用",
                detail: $"用户 '{targetUser.Username}' 处于禁用状态，无法分配作业授权。");
        }

        List<UserJobGrantItemRequest> requestedItems = request.Grants ?? [];
        if (targetUser.Role == UserRole.Admin && requestedItems.Count > 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "无需向管理员授作业权限",
                detail: $"用户 '{targetUser.Username}' 为系统管理员，默认拥有全量作业控制权，不允许配置显式授权项。");
        }

        var seenJobIds = new HashSet<Guid>();
        foreach (UserJobGrantItemRequest? item in requestedItems)
        {
            if (item is null || item.SyncJobId == Guid.Empty)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "授权项参数无效",
                    detail: "每条作业授权项都必须包含有效的 syncJobId。");
            }

            if (!Enum.IsDefined(item.Permission))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "无效的作业授权级别",
                    detail: $"授权级别 '{item.Permission}' 不是有效的 SyncJobGrantPermission。");
            }

            if (!seenJobIds.Add(item.SyncJobId))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "重复的作业授权项",
                    detail: $"请求列表中包含重复的作业 ID '{item.SyncJobId}'。");
            }

            if (targetUser.Role == UserRole.Viewer && item.Permission == SyncJobGrantPermission.Operate)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Viewer 仅允许授予只读权限",
                    detail: $"用户 '{targetUser.Username}' 角色为只读观察员（Viewer），禁止授予 Operate 运维替班权限。");
            }
        }

        if (seenJobIds.Count > 0)
        {
            var matchedJobs = await db.SyncJobs
                .AsNoTracking()
                .Where(j => seenJobIds.Contains(j.Id))
                .Select(j => new { j.Id, j.Name, j.OwnerUserId })
                .ToListAsync(ct);

            if (matchedJobs.Count != seenJobIds.Count)
            {
                Guid missingJobId = seenJobIds.Except(matchedJobs.Select(j => j.Id)).First();
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "同步作业不存在",
                    detail: $"未找到 ID 为 '{missingJobId}' 的同步作业。");
            }

            var ownedJob = matchedJobs.FirstOrDefault(j => j.OwnerUserId == targetUser.Id);
            if (ownedJob is not null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "禁止向作业所有者授权",
                    detail: $"用户 '{targetUser.Username}' 已经是作业 '{ownedJob.Name}' 的所有者，无需添加共享授权。");
            }
        }

        DateTime nowUtc = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        List<SyncJobGrant> existingGrants = await db.SyncJobGrants
            .Where(g => g.UserId == id)
            .ToListAsync(ct);

        Dictionary<Guid, SyncJobGrant> existingByJobId = existingGrants.ToDictionary(g => g.SyncJobId);
        Dictionary<Guid, SyncJobGrantPermission> desiredByJobId = requestedItems.ToDictionary(i => i.SyncJobId, i => i.Permission);

        foreach (SyncJobGrant obsolete in existingGrants.Where(g => !desiredByJobId.ContainsKey(g.SyncJobId)))
        {
            db.SyncJobGrants.Remove(obsolete);
        }

        foreach (var (jobId, permission) in desiredByJobId)
        {
            if (existingByJobId.TryGetValue(jobId, out SyncJobGrant? current))
            {
                if (current.Permission != permission)
                {
                    current.Permission = permission;
                    current.GrantedByUserId = adminUser.UserId;
                    current.GrantedAtUtc = nowUtc;
                }
            }
            else
            {
                db.SyncJobGrants.Add(new SyncJobGrant
                {
                    SyncJobId = jobId,
                    UserId = id,
                    Permission = permission,
                    GrantedByUserId = adminUser.UserId,
                    GrantedAtUtc = nowUtc
                });
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        List<SyncJobGrantResponse> synced = await JobGrantEndpoints.LoadGrantsForUserAsync(db, accessGuard, id, ct);
        return Results.Ok(synced);
    }

    private static async Task<IResult> TransferUserAssetsAsync(
        Guid id,
        TransferUserAssetsRequest request,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        bool sourceExists = await db.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == id, ct);
        if (!sourceExists)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "源用户不存在",
                detail: $"未找到 ID 为 '{id}' 的用户账号。");
        }

        if (request.TargetUserId == Guid.Empty)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标接收用户 ID 无效",
                detail: "必须指定有效的资产接收用户 ID。");
        }

        if (request.TargetUserId == id)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标用户不能与原用户相同",
                detail: "资产过户的目标用户必须与原所有者不同。");
        }

        UserAccount? targetUser = await db.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == request.TargetUserId, ct);
        if (targetUser is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "目标用户不存在",
                detail: $"未找到 ID 为 '{request.TargetUserId}' 的目标用户账号。");
        }

        if (!targetUser.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "目标用户已禁用",
                detail: $"用户 '{targetUser.Username}' 处于禁用状态，无法接收资产过户。");
        }

        if (targetUser.Role == UserRole.Viewer)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "禁止将资产过户给只读观察员",
                detail: $"用户 '{targetUser.Username}' 角色为 Viewer，资产接收方必须为已启用的 Admin 或 Operator。");
        }

        DateTime nowUtc = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        List<DataSourceProfile> ownedDataSources = await db.DataSourceProfiles
            .Where(d => d.OwnerUserId == id)
            .ToListAsync(ct);
        foreach (DataSourceProfile ds in ownedDataSources)
        {
            ds.OwnerUserId = targetUser.Id;
            ds.UpdatedAtUtc = nowUtc;
        }

        List<SyncJob> ownedJobs = await db.SyncJobs
            .Where(j => j.OwnerUserId == id)
            .ToListAsync(ct);
        List<Guid> transferredJobIds = new(ownedJobs.Count);
        foreach (SyncJob job in ownedJobs)
        {
            job.OwnerUserId = targetUser.Id;
            job.UpdatedAtUtc = nowUtc;
            transferredJobIds.Add(job.Id);
        }

        // 清理接收方在被过户作业上可能已持有的旧共享授权，因为接收方现已晋升为这些作业的所有者。
        if (transferredJobIds.Count > 0)
        {
            await db.SyncJobGrants
                .Where(g => g.UserId == targetUser.Id && transferredJobIds.Contains(g.SyncJobId))
                .ExecuteDeleteAsync(ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return Results.Ok(new TransferUserAssetsResponse
        {
            TransferredDataSources = ownedDataSources.Count,
            TransferredJobs = ownedJobs.Count
        });
    }
}
