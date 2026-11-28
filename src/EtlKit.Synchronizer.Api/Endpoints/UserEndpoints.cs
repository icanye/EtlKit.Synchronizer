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
            .WithSummary("更新用户展示名、RBAC 角色或启用状态（禁用时立即吊销全部会话）")
            .Produces<AuthUserResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/reset-password", ResetUserPasswordAsync)
            .WithSummary("管理员重置目标用户密码并立即吊销其全部活跃会话")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/delete", DeleteUserAsync)
            .WithSummary("删除系统用户账号（禁止删除当前登录账号或最后一个启用管理员）")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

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

        DateTime nowUtc = DateTime.UtcNow;
        entity.DisplayName = trimmedDisplayName;
        entity.Role = request.Role;
        entity.IsEnabled = request.IsEnabled;
        entity.UpdatedAtUtc = nowUtc;

        // 禁用用户时必须立即吊销该用户所有活跃会话，防止既有 Token 在重新启用前或窗口期内继续有效。
        if (!request.IsEnabled)
        {
            await db.AuthSessions
                .Where(s => s.UserId == id && s.RevokedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAtUtc, nowUtc), ct);
        }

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

        await db.AuthSessions
            .Where(s => s.UserId == id)
            .ExecuteDeleteAsync(ct);

        db.UserAccounts.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
