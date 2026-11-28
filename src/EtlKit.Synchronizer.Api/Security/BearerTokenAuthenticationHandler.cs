using System.Security.Claims;
using System.Text.Encodings.Web;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EtlKit.Synchronizer.Api.Security;

/// <summary>
/// 原生 .NET 9 不透明 Bearer Token 认证处理器：按 SHA-256 哈希实时核验服务端会话与账号启用态，
/// 并统一输出 RFC 9457 <c>application/problem+json</c> 格式的 401/403 响应。
/// </summary>
public sealed class BearerTokenAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private const string BearerPrefix = "Bearer ";

    // 活跃时间节流更新窗口：避免前端高频轮询（如运行监控每 2 秒刷新）在每次读请求上都触发 SQLite 写事务。
    private static readonly TimeSpan LastUsedUpdateInterval = TimeSpan.FromMinutes(1);

    // 过期会话后台清理节流窗口（Ticks）：跨请求共享原子时间戳，避免每次校验重复扫描删除。
    private static long _lastExpiredCleanupUtcTicks;
    private static readonly TimeSpan ExpiredCleanupInterval = TimeSpan.FromMinutes(5);

    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;

    /// <summary>
    /// 初始化 <see cref="BearerTokenAuthenticationHandler"/> 实例。
    /// </summary>
    public BearerTokenAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IDbContextFactory<SynchronizerDbContext> dbContextFactory)
        : base(options, logger, encoder)
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        _dbContextFactory = dbContextFactory;
    }

    /// <summary>
    /// 解析 <c>Authorization: Bearer &lt;token&gt;</c> 请求头并实时校验服务端会话与用户最新角色状态。
    /// </summary>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var headerValues) ||
            headerValues.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        string? authorizationHeader = headerValues[0];
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return AuthenticateResult.NoResult();
        }

        if (!authorizationHeader.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return FailWithReason("认证请求头格式无效，请使用 Authorization: Bearer <token>。");
        }

        string rawToken = authorizationHeader[BearerPrefix.Length..].Trim();
        if (string.IsNullOrEmpty(rawToken))
        {
            return FailWithReason("未提供有效的 Bearer 访问令牌，请重新登录。");
        }

        string tokenHash = OpaqueBearerTokenHelper.ComputeTokenHash(rawToken);
        DateTime nowUtc = DateTime.UtcNow;

        // 使用独立 DbContext 隔离鉴权查询，避免污染后续业务端点的 Scoped DbContext 实体追踪状态。
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(Context.RequestAborted);

        var sessionRow = await (
            from s in db.AuthSessions.AsNoTracking()
            join u in db.UserAccounts.AsNoTracking() on s.UserId equals u.Id
            where s.TokenHash == tokenHash
            select new
            {
                Session = s,
                User = u
            })
            .FirstOrDefaultAsync(Context.RequestAborted);

        if (sessionRow is null)
        {
            return FailWithReason("登录会话无效或已退出，请重新登录。");
        }

        if (sessionRow.Session.RevokedAtUtc.HasValue)
        {
            return FailWithReason("登录会话已被吊销，请重新登录。");
        }

        if (sessionRow.Session.ExpiresAtUtc <= nowUtc)
        {
            await CleanupExpiredSessionsAsync(db, nowUtc, force: true, Context.RequestAborted);
            return FailWithReason("登录会话已过期，请重新登录。");
        }

        if (!sessionRow.User.IsEnabled)
        {
            return FailWithReason("当前账号已被禁用，请联系系统管理员。");
        }

        if (!sessionRow.Session.LastUsedAtUtc.HasValue ||
            nowUtc - sessionRow.Session.LastUsedAtUtc.Value >= LastUsedUpdateInterval)
        {
            await db.AuthSessions
                .Where(s => s.Id == sessionRow.Session.Id)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(s => s.LastUsedAtUtc, nowUtc),
                    Context.RequestAborted);
        }

        await CleanupExpiredSessionsAsync(db, nowUtc, force: false, Context.RequestAborted);

        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, sessionRow.User.Id.ToString("D")),
            new(ClaimTypes.Name, sessionRow.User.Username),
            new(ClaimTypes.Role, sessionRow.User.Role.ToString()),
            new(AuthPolicies.SessionIdClaimType, sessionRow.Session.Id.ToString("D")),
            new(AuthPolicies.DisplayNameClaimType, sessionRow.User.DisplayName)
        ];

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }

    /// <summary>
    /// 拦截未认证访问并输出 RFC 9457 <c>401 Unauthorized</c> <c>application/problem+json</c> 响应（绝不返回空体或 302）。
    /// </summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer realm=\"EtlKit.Synchronizer\"";
        string detail = Context.Items.TryGetValue(AuthPolicies.AuthFailureReasonItemKey, out object? reasonObj) &&
            reasonObj is string reason && !string.IsNullOrWhiteSpace(reason)
            ? reason
            : "未提供有效的身份认证凭据，请先登录。";

        await Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: "未认证或会话已失效",
            detail: detail).ExecuteAsync(Context);
    }

    /// <summary>
    /// 拦截越权访问并输出 RFC 9457 <c>403 Forbidden</c> <c>application/problem+json</c> 响应。
    /// </summary>
    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        await Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "权限不足",
            detail: "当前账号角色无权执行此操作，请联系系统管理员。").ExecuteAsync(Context);
    }

    private AuthenticateResult FailWithReason(string chineseReason)
    {
        Context.Items[AuthPolicies.AuthFailureReasonItemKey] = chineseReason;
        return AuthenticateResult.Fail(chineseReason);
    }

    private static async Task CleanupExpiredSessionsAsync(
        SynchronizerDbContext db,
        DateTime nowUtc,
        bool force,
        CancellationToken ct)
    {
        long nowTicks = nowUtc.Ticks;
        long previousTicks = Volatile.Read(ref _lastExpiredCleanupUtcTicks);
        if (!force && nowTicks - previousTicks < ExpiredCleanupInterval.Ticks)
        {
            return;
        }

        if (!force && Interlocked.CompareExchange(ref _lastExpiredCleanupUtcTicks, nowTicks, previousTicks) != previousTicks)
        {
            return;
        }

        if (force)
        {
            Interlocked.Exchange(ref _lastExpiredCleanupUtcTicks, nowTicks);
        }

        await db.AuthSessions
            .Where(s => s.ExpiresAtUtc <= nowUtc)
            .ExecuteDeleteAsync(ct);
    }
}
