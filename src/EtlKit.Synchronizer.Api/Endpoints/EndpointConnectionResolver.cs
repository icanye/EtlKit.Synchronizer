using System.Data.Common;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// API 端点层连接解析与错误响应辅助器：统一完成数据源加载、环境变量插值、连接串白名单核验及数据库异常脱敏转换。
/// </summary>
internal static class EndpointConnectionResolver
{
    /// <summary>
    /// 加载已保存的数据源并结合运行环境解析出经过白名单校验的 <see cref="ResolvedConnectionContext"/>。
    /// </summary>
    public static async Task<(ResolvedConnectionContext? Context, IResult? ErrorResult)> ResolveSavedAsync(
        SynchronizerDbContext db,
        Guid dataSourceId,
        string? environmentKeyOverride,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct)
    {
        DataSourceProfile? profile = await db.DataSourceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == dataSourceId, ct);

        if (profile is null)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "DataSource not found",
                detail: $"DataSource '{dataSourceId}' does not exist."));
        }

        return await ResolveFromProfileAsync(
            db, profile, environmentKeyOverride, interpolator, protector, connectionGuard, ct);
    }

    /// <summary>
    /// 基于内存态或持久化 <see cref="DataSourceProfile"/> 完成环境变量替换与连接串白名单门控校验。
    /// </summary>
    public static async Task<(ResolvedConnectionContext? Context, IResult? ErrorResult)> ResolveFromProfileAsync(
        SynchronizerDbContext db,
        DataSourceProfile profile,
        string? environmentKeyOverride,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct)
    {
        string? effectiveEnvKey = !string.IsNullOrWhiteSpace(environmentKeyOverride)
            ? environmentKeyOverride.Trim()
            : profile.EnvironmentKey;

        EnvironmentProfile? environment = null;
        if (!string.IsNullOrWhiteSpace(effectiveEnvKey))
        {
            environment = await db.EnvironmentProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Key == effectiveEnvKey, ct);

            if (environment is null && !string.IsNullOrWhiteSpace(environmentKeyOverride))
            {
                return (null, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Unknown environment key",
                    detail: $"Environment '{effectiveEnvKey}' was not found."));
            }
        }

        try
        {
            ResolvedConnectionContext ctx = ResolvedConnectionContext.From(
                profile, environment, interpolator, protector);

            // 在向任何下游数据库适配器传递上下文之前，强制执行一次白名单连接串构造预检，阻断非法选项或脏占位符。
            _ = connectionGuard.BuildSafeConnectionString(ctx);
            return (ctx, null);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Connection resolution failed",
                detail: ex.Message));
        }
    }

    /// <summary>
    /// 将远端数据库探查或 DDL 执行失败异常统一包装为已脱敏的 502/504 <c>ProblemDetails</c> 响应。
    /// </summary>
    public static IResult MapDatabaseFailure(Exception ex, params ReadOnlySpan<string?> secrets)
    {
        int statusCode = ex is TimeoutException
            ? StatusCodes.Status504GatewayTimeout
            : ex is DbException or HttpRequestException or IOException
                ? StatusCodes.Status502BadGateway
                : StatusCodes.Status400BadRequest;

        string? safeDetail = SecretRedactor.Redact(ex.Message, 2048, secrets);
        return Results.Problem(
            statusCode: statusCode,
            title: statusCode == StatusCodes.Status504GatewayTimeout
                ? "Database operation timed out"
                : "Database operation failed",
            detail: safeDetail);
    }
}
