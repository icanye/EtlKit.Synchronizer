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
/// 身份认证、首次管理员引导与自助会话管理（<c>/api/auth</c>）OpenAPI 端点注册器。
/// </summary>
public static class AuthEndpoints
{
    /// <summary>
    /// 注册引导状态查询、目标元数据库测试、首次管理员初始化与热切换、登录、登出、当前用户信息查询与修改密码端点。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>认证路由组构建器。</returns>
    public static RouteGroupBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/auth")
            .WithTags("Auth");

        group.MapGet("/bootstrap-status", AuthBootstrapHandler.GetBootstrapStatusAsync)
            .AllowAnonymous()
            .WithSummary("查询系统初始化引导状态、当前元数据库引擎及支持的多引擎列表")
            .Produces<AuthBootstrapStatusResponse>(StatusCodes.Status200OK);

        group.MapPost("/setup/test-database", AuthBootstrapHandler.TestMetadataDatabaseAsync)
            .AllowAnonymous()
            .WithSummary("首次初始化前测试候选元数据库连通性并探测是否已有用户（初始化后返回 409）")
            .Produces<MetadataDatabaseTestResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/setup", AuthBootstrapHandler.SetupInitialAdminAsync)
            .AllowAnonymous()
            .WithSummary("首次部署初始化系统管理员账号，支持可选多引擎元数据库自动建表与免重启热切换")
            .Produces<AuthLoginResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .WithSummary("使用用户名与密码登录并获取可即时吊销的不透明 Bearer 令牌")
            .Produces<AuthLoginResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/logout", LogoutAsync)
            .WithSummary("退出当前登录并立即吊销当前 Bearer 会话令牌")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/me", GetCurrentUserAsync)
            .WithSummary("获取当前已认证用户的脱敏资料与角色信息")
            .Produces<AuthUserResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapPost("/change-password", ChangePasswordAsync)
            .WithSummary("修改当前登录用户密码、吊销全部旧会话并签发全新 Bearer 令牌")
            .Produces<AuthLoginResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/shareable-users", GetShareableUsersAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("获取可用于作业共享授权的已启用成员最小列表（仅含 ID、用户名、展示名与角色）")
            .Produces<IReadOnlyList<ShareableUserResponse>>(StatusCodes.Status200OK);

        return group;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext httpContext,
        SynchronizerDbContext db,
        Pbkdf2PasswordHasher passwordHasher,
        AuthOptions authOptions,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "登录参数不完整",
                detail: "用户名与密码均不能为空。");
        }

        string normalizedUsername = OpaqueBearerTokenHelper.NormalizeUsername(request.Username);
        UserAccount? user = await db.UserAccounts
            .FirstOrDefaultAsync(u => u.NormalizedUsername == normalizedUsername, ct);

        DateTime nowUtc = DateTime.UtcNow;

        if (user is null)
        {
            // 对不存在的用户名执行等计算量 PBKDF2 占位校验，降低响应耗时差异暴露有效用户名的风险。
            passwordHasher.PerformDummyVerification(request.Password);
            return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "登录失败",
                detail: "用户名或密码错误。");
        }

        if (!user.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "账号已禁用",
                detail: "该账号已被系统管理员禁用，无法登录。");
        }

        if (user.LockoutEndUtc is { } lockoutEnd && lockoutEnd > nowUtc)
        {
            int retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((lockoutEnd - nowUtc).TotalSeconds));
            httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
            int remainingMinutes = Math.Max(1, (int)Math.Ceiling((lockoutEnd - nowUtc).TotalMinutes));
            return Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "账号已临时锁定",
                detail: $"连续登录失败次数过多，该账号已锁定，请约 {remainingMinutes} 分钟后再试。");
        }

        // 若历史锁定窗口已过，先重置旧失败计数再进行新一轮校验。
        if (user.LockoutEndUtc is { } expiredLockout && expiredLockout <= nowUtc)
        {
            user.LockoutEndUtc = null;
            user.FailedLoginAttempts = 0;
        }

        if (!passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            user.FailedLoginAttempts++;
            user.UpdatedAtUtc = nowUtc;

            if (user.FailedLoginAttempts >= authOptions.EffectiveMaxFailedLoginAttempts)
            {
                int lockoutMinutes = authOptions.EffectiveLockoutMinutes;
                user.LockoutEndUtc = nowUtc.AddMinutes(lockoutMinutes);
                await db.SaveChangesAsync(ct);

                httpContext.Response.Headers.RetryAfter = (lockoutMinutes * 60).ToString();
                return Results.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    title: "账号已临时锁定",
                    detail: $"连续登录失败已达 {authOptions.EffectiveMaxFailedLoginAttempts} 次，账号已锁定 {lockoutMinutes} 分钟，请稍后重试。");
            }

            await db.SaveChangesAsync(ct);
            return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "登录失败",
                detail: "用户名或密码错误。");
        }

        user.FailedLoginAttempts = 0;
        user.LockoutEndUtc = null;
        user.LastLoginAtUtc = nowUtc;
        user.UpdatedAtUtc = nowUtc;

        // 登录成功时顺带清理全表已过期的历史会话，控制 AuthSessions 表体积。
        await db.AuthSessions
            .Where(s => s.ExpiresAtUtc <= nowUtc)
            .ExecuteDeleteAsync(ct);

        (AuthSession session, string rawToken) = IssueSession(user.Id, nowUtc, authOptions);
        db.AuthSessions.Add(session);
        await db.SaveChangesAsync(ct);

        return Results.Ok(new AuthLoginResponse
        {
            AccessToken = rawToken,
            TokenType = AuthPolicies.SchemeName,
            ExpiresAtUtc = session.ExpiresAtUtc,
            User = ApiDtoMapper.ToResponse(user)
        });
    }

    private static async Task<IResult> LogoutAsync(
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        if (TryGetSessionId(principal, out Guid sessionId))
        {
            DateTime nowUtc = DateTime.UtcNow;
            await db.AuthSessions
                .Where(s => s.Id == sessionId && s.RevokedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAtUtc, nowUtc), ct);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> GetCurrentUserAsync(
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        if (!TryGetUserId(principal, out Guid userId))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "未认证或会话已失效",
                detail: "无法识别当前登录身份，请重新登录。");
        }

        UserAccount? user = await db.UserAccounts
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        if (user is null || !user.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "未认证或会话已失效",
                detail: "当前用户不存在或已被禁用，请重新登录。");
        }

        return Results.Ok(ApiDtoMapper.ToResponse(user));
    }

    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IPasswordHasher passwordHasher,
        AuthOptions authOptions,
        CancellationToken ct)
    {
        if (!TryGetUserId(principal, out Guid userId))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "未认证或会话已失效",
                detail: "无法识别当前登录身份，请重新登录。");
        }

        if (string.IsNullOrEmpty(request.CurrentPassword))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "当前密码不能为空",
                detail: "请输入当前正在使用的旧密码。");
        }

        if (!OpaqueBearerTokenHelper.IsValidPassword(request.NewPassword))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "新密码不符合长度要求",
                detail: $"新密码长度必须介于 {OpaqueBearerTokenHelper.MinPasswordLength} 到 {OpaqueBearerTokenHelper.MaxPasswordLength} 个字符之间。");
        }

        UserAccount? user = await db.UserAccounts.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || !user.IsEnabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "未认证或会话已失效",
                detail: "当前用户不存在或已被禁用，请重新登录。");
        }

        if (!passwordHasher.VerifyPassword(request.CurrentPassword, user.PasswordHash))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "当前密码错误",
                detail: "当前密码校验失败，请确认后重试。");
        }

        DateTime nowUtc = DateTime.UtcNow;
        user.PasswordHash = passwordHasher.HashPassword(request.NewPassword);
        user.MustChangePassword = false;
        user.FailedLoginAttempts = 0;
        user.LockoutEndUtc = null;
        user.UpdatedAtUtc = nowUtc;

        // 改密后必须立即吊销该用户在所有终端上的历史会话，并仅签发一个全新令牌返回给当前调用方。
        await db.AuthSessions
            .Where(s => s.UserId == userId && s.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RevokedAtUtc, nowUtc), ct);

        (AuthSession newSession, string newRawToken) = IssueSession(user.Id, nowUtc, authOptions);
        db.AuthSessions.Add(newSession);
        await db.SaveChangesAsync(ct);

        return Results.Ok(new AuthLoginResponse
        {
            AccessToken = newRawToken,
            TokenType = AuthPolicies.SchemeName,
            ExpiresAtUtc = newSession.ExpiresAtUtc,
            User = ApiDtoMapper.ToResponse(user)
        });
    }

    private static async Task<IResult> GetShareableUsersAsync(
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        // 仅返回已启用账号的最小选人字段，既支撑作业所有者自助共享作业，又不暴露 /api/users 全量管理视图。
        List<ShareableUserResponse> users = await db.UserAccounts
            .AsNoTracking()
            .Where(u => u.IsEnabled)
            .OrderBy(u => u.Username)
            .Select(u => new ShareableUserResponse
            {
                Id = u.Id,
                Username = u.Username,
                DisplayName = u.DisplayName,
                Role = u.Role
            })
            .ToListAsync(ct);

        return Results.Ok(users);
    }

    internal static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        string? rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(rawId, out userId);
    }

    private static bool TryGetSessionId(ClaimsPrincipal principal, out Guid sessionId)
    {
        string? rawId = principal.FindFirstValue(AuthPolicies.SessionIdClaimType);
        return Guid.TryParse(rawId, out sessionId);
    }

    internal static (AuthSession Session, string RawToken) IssueSession(
        Guid userId,
        DateTime nowUtc,
        AuthOptions authOptions)
    {
        string rawToken = OpaqueBearerTokenHelper.GenerateRawToken();
        var session = new AuthSession
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = OpaqueBearerTokenHelper.ComputeTokenHash(rawToken),
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddHours(authOptions.EffectiveSessionHours),
            LastUsedAtUtc = nowUtc
        };
        return (session, rawToken);
    }
}
