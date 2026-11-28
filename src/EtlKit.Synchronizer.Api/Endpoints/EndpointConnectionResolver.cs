using System.Data.Common;
using System.Security.Cryptography;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// API 端点层连接解析与错误响应辅助器：统一完成数据源加载、所有权与凭据复用安全门控、环境变量插值、连接串白名单核验及数据库异常脱敏转换。
/// </summary>
internal static class EndpointConnectionResolver
{
    /// <summary>
    /// 统一为 <c>POST /api/datasources/test</c> 与 <c>POST /api/datasources/databases</c> 实施所有权核验与编辑态凭据复用安全门控：
    /// 若携带 <paramref name="existingDataSourceId"/>，仅系统管理员或该数据源所有者允许复用已保存密文（他人私有返 <c>404</c>，他人公共库返 <c>403</c>）；
    /// 且当密码留空时，仅当引擎、主机、有效端口、用户名、环境一致且未将 SSL 从开启降级为关闭时才允许复用密文，
    /// 防止攻击者借已保存凭据向恶意监听端口外泄明文密码。
    /// </summary>
    public static async Task<IResult?> ApplyAdHocProfileWithCredentialGateAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        IResourceAccessGuard accessGuard,
        UpsertDataSourceRequest request,
        Guid? existingDataSourceId,
        DataSourceProfile targetProfile,
        ICredentialProtector protector,
        CancellationToken ct)
    {
        if (existingDataSourceId is { } existingId)
        {
            DataSourceProfile? saved = await db.DataSourceProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == existingId, ct);

            // 所有权门控优先于密码是否留空判定，确保非管理员且非所有者永远无法借他人数据源 ID 探测或复用凭据。
            IResult? reuseError = accessGuard.EnsureCanReuseDataSourceCredentials(user, saved, existingId);
            if (reuseError is not null)
            {
                return reuseError;
            }

            if (string.IsNullOrEmpty(request.Password))
            {
                int requestedEffectivePort = request.Port > 0
                    ? request.Port
                    : DataSourceProfile.GetDefaultPort(request.Engine);
                string requestedHost = (request.Host ?? string.Empty).Trim();
                string requestedUsername = (request.Username ?? string.Empty).Trim();
                string? requestedEnvKey = string.IsNullOrWhiteSpace(request.EnvironmentKey) ? null : request.EnvironmentKey.Trim();
                string? savedEnvKey = string.IsNullOrWhiteSpace(saved!.EnvironmentKey) ? null : saved.EnvironmentKey.Trim();
                bool requestedUseSsl = request.Options?.UseSsl ?? false;

                // 只写凭据防外泄门控：任一寻址/认证参数变动或 SSL 降级均禁止复用历史密文，强制重新输入密码。
                bool endpointUnchanged =
                    saved.Engine == request.Engine &&
                    string.Equals(saved.Host.Trim(), requestedHost, StringComparison.OrdinalIgnoreCase) &&
                    saved.EffectivePort == requestedEffectivePort &&
                    string.Equals(saved.Username.Trim(), requestedUsername, StringComparison.Ordinal) &&
                    string.Equals(savedEnvKey, requestedEnvKey, StringComparison.OrdinalIgnoreCase);

                bool sslDowngraded = saved.Options.UseSsl && !requestedUseSsl;

                if (!endpointUnchanged || sslDowngraded)
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "Password re-entry required",
                        detail: "修改数据库引擎、主机、端口、用户名、运行环境或关闭 SSL 时禁止复用已保存的加密凭据，请重新输入密码。");
                }

                targetProfile.EncryptedPassword = saved.EncryptedPassword;
                ApiDtoMapper.ApplyToEntity(request, targetProfile, protector, isUpdate: true);
                return null;
            }
        }

        ApiDtoMapper.ApplyToEntity(request, targetProfile, protector, isUpdate: false);
        return null;
    }

    /// <summary>
    /// 加载已保存的数据源、校验当前用户的行级访问/目标写入权限，并结合运行环境解析出经过白名单校验的 <see cref="ResolvedConnectionContext"/>。
    /// </summary>
    public static async Task<(ResolvedConnectionContext? Context, IResult? ErrorResult)> ResolveSavedAsync(
        SynchronizerDbContext db,
        CurrentUserContext user,
        IResourceAccessGuard accessGuard,
        Guid dataSourceId,
        string? environmentKeyOverride,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct,
        bool requireTargetWrite = false)
    {
        DataSourceProfile? profile = await db.DataSourceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == dataSourceId, ct);

        IResult? accessError = requireTargetWrite
            ? accessGuard.EnsureCanUseAsTarget(user, profile, dataSourceId)
            : accessGuard.EnsureCanViewDataSource(user, profile, dataSourceId);
        if (accessError is not null || profile is null)
        {
            return (null, accessError!);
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
            string lowerEnvKey = effectiveEnvKey.ToLowerInvariant();
            environment = await db.EnvironmentProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Key.ToLower() == lowerEnvKey, ct);

            if (environment is null && !string.IsNullOrWhiteSpace(environmentKeyOverride))
            {
                return (null, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Unknown environment key",
                    detail: $"Environment '{effectiveEnvKey}' was not found."));
            }
        }

        string? decryptedSecret = null;
        try
        {
            ResolvedConnectionContext ctx = ResolvedConnectionContext.From(
                profile, environment, interpolator, protector);
            decryptedSecret = ctx.DecryptedPassword;

            // 在向任何下游数据库适配器传递上下文之前，强制执行一次白名单连接串构造预检，阻断非法选项或脏占位符。
            _ = connectionGuard.BuildSafeConnectionString(ctx);
            return (ctx, null);
        }
        catch (Exception ex) when (ex is CredentialDecryptionException or CryptographicException)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Credential Decryption Failed",
                detail: CredentialDecryptionException.DefaultGuidanceMessage));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Connection resolution failed",
                detail: SecretRedactor.Redact(ex.Message, 1024, decryptedSecret)));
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
