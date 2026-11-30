using System.Security.Claims;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Api.Validation;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 源表与目标表结构对比预览及安全 DDL 应用（<c>/api/schema</c>）OpenAPI 端点注册器。
/// </summary>
public static class SchemaEndpoints
{
    /// <summary>
    /// 注册表结构差异对比计划（<c>/api/schema/plan</c>）与目标库建表/演进应用（<c>/api/schema/apply</c>）端点（均收紧为 <c>RequireOperator</c>）。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>表结构同步路由组构建器。</returns>
    public static RouteGroupBuilder MapSchemaEndpoints(this IEndpointRouteBuilder app)
    {
        // Schema 探查与应用直接访问数据源拓扑结构，Viewer 角色一律拒绝（403）。
        RouteGroupBuilder group = app.MapGroup("/api/schema")
            .WithTags("Schema")
            .RequireAuthorization(AuthPolicies.RequireOperator);

        group.MapPost("/plan", PlanSchemaAsync)
            .WithSummary("预览源表到目标表的同构/异构建表 DDL 及增量差异风险评估")
            .Produces<SchemaPlanResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/apply", ApplySchemaAsync)
            .WithSummary("在目标库执行经校验的建表或增量 ALTER TABLE 计划（公共只读目标库返 403）")
            .Produces<SchemaPlanResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return group;
    }

    private static async Task<IResult> PlanSchemaAsync(
        SchemaPlanRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        ISchemaSynchronizer schemaSynchronizer,
        CancellationToken ct)
    {
        string? validationError = ApiInputValidator.ValidateSchemaPlanRequest(request);
        if (validationError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid schema plan request", detail: validationError);
        }

        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        (ResolvedConnectionContext? sourceCtx, IResult? sourceErr) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, request.SourceDataSourceId, request.EnvironmentKey, interpolator, protector, connectionGuard, ct, requireTargetWrite: false);
        if (sourceErr is not null || sourceCtx is null)
        {
            return sourceErr!;
        }

        // /plan 仅做只读预演，校验目标数据源可见性即可（他人私有库返 404）。
        (ResolvedConnectionContext? targetCtx, IResult? targetErr) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, request.TargetDataSourceId, request.EnvironmentKey, interpolator, protector, connectionGuard, ct, requireTargetWrite: false);
        if (targetErr is not null || targetCtx is null)
        {
            return targetErr!;
        }

        if (targetCtx.Engine == DbEngine.HttpApi)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Unsupported target engine",
                detail: "HTTP API 数据源仅支持作为同步源端，不能作为目标数据库。");
        }

        SyncTableTask ephemeralTask = BuildEphemeralTask(request);
        try
        {
            SchemaSyncPlan plan = await schemaSynchronizer.BuildSyncPlanAsync(sourceCtx, targetCtx, ephemeralTask, ct: ct);
            return Results.Ok(ApiDtoMapper.ToResponse(plan));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Source table not found",
                detail: SecretRedactor.Redact(ex.Message, 1024, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Schema planning failed",
                detail: SecretRedactor.Redact(ex.Message, 1024, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(
                ex, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword);
        }
    }

    private static async Task<IResult> ApplySchemaAsync(
        SchemaApplyRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        ISchemaSynchronizer schemaSynchronizer,
        CancellationToken ct)
    {
        string? validationError = ApiInputValidator.ValidateSchemaPlanRequest(request);
        if (validationError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid schema apply request", detail: validationError);
        }

        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        (ResolvedConnectionContext? sourceCtx, IResult? sourceErr) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, request.SourceDataSourceId, request.EnvironmentKey, interpolator, protector, connectionGuard, ct, requireTargetWrite: false);
        if (sourceErr is not null || sourceCtx is null)
        {
            return sourceErr!;
        }

        // /apply 将在目标库执行建表或 ALTER TABLE，必须校验目标端写权限（SharedReadOnly 返 403，他人私有返 404）。
        (ResolvedConnectionContext? targetCtx, IResult? targetErr) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, request.TargetDataSourceId, request.EnvironmentKey, interpolator, protector, connectionGuard, ct, requireTargetWrite: true);
        if (targetErr is not null || targetCtx is null)
        {
            return targetErr!;
        }

        if (targetCtx.Engine == DbEngine.HttpApi)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Unsupported target engine",
                detail: "HTTP API 数据源仅支持作为同步源端，不能作为目标数据库。");
        }

        SyncTableTask ephemeralTask = BuildEphemeralTask(request);
        try
        {
            SchemaSyncPlan preview = await schemaSynchronizer.BuildSyncPlanAsync(sourceCtx, targetCtx, ephemeralTask, ct: ct);
            bool hasDestructive = preview.BlockingDiffs.Any(d => d.IsDestructive) || preview.SafeActions.Any(d => d.IsDestructive);

            if (!preview.CanProceed || (hasDestructive && !request.AllowDestructive))
            {
                string reasons = string.Join("; ", preview.BlockingDiffs.Select(d => d.Description));
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Blocked by destructive or policy-disallowed schema differences",
                    detail: string.IsNullOrWhiteSpace(reasons)
                        ? "Destructive schema differences require manual resolution or confirmation."
                        : SecretRedactor.Redact(reasons, 2048, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword));
            }

            SchemaSyncPlan applied = await schemaSynchronizer.EnsureTargetSchemaAsync(sourceCtx, targetCtx, ephemeralTask, ct: ct);
            return Results.Ok(ApiDtoMapper.ToResponse(applied));
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Source table not found",
                detail: SecretRedactor.Redact(ex.Message, 1024, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Schema apply blocked",
                detail: SecretRedactor.Redact(ex.Message, 1024, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(
                ex, sourceCtx.DecryptedPassword, targetCtx.DecryptedPassword);
        }
    }

    private static SyncTableTask BuildEphemeralTask(SchemaPlanRequest request)
    {
        string targetTable = request.TargetTable.Trim();
        bool isCustomSql = request.SourceKind == SyncSourceKind.CustomSql;
        bool isHttpApi = request.SourceKind == SyncSourceKind.HttpApi;
        string? normalizedSql = isCustomSql && !string.IsNullOrWhiteSpace(request.SourceQuerySql)
            ? CustomQuerySqlGuard.ValidateReadOnlyQuery(request.SourceQuerySql)
            : null;
        string sourceTable = isCustomSql
            ? (string.IsNullOrWhiteSpace(request.SourceTable) ? $"[SQL] {targetTable}" : request.SourceTable.Trim())
            : isHttpApi
                ? (string.IsNullOrWhiteSpace(request.SourceTable) ? $"[API] {targetTable}" : request.SourceTable.Trim())
                : request.SourceTable.Trim();

        return new SyncTableTask
        {
            SourceDataSourceId = request.SourceDataSourceId,
            SourceKind = request.SourceKind,
            SourceQuerySql = normalizedSql,
            SourceApiConfig = isHttpApi ? request.SourceApiConfig : null,
            SourceSchema = (isCustomSql || isHttpApi) || string.IsNullOrWhiteSpace(request.SourceSchema) ? null : request.SourceSchema.Trim(),
            SourceTable = sourceTable,
            TargetDataSourceId = request.TargetDataSourceId,
            TargetSchema = string.IsNullOrWhiteSpace(request.TargetSchema) ? null : request.TargetSchema.Trim(),
            TargetTable = targetTable,
            SyncMode = request.SyncMode,
            SchemaSyncPolicy = request.SchemaSyncPolicy,
            LogicalKeyColumns = request.LogicalKeyColumns?
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList() ?? [],
            ColumnMappings = request.ColumnMappings?
                .Where(m => m is not null)
                .ToList() ?? [],
            OracleEmptyStringPolicy = request.OracleEmptyStringPolicy,
            HighPrecisionNumericPolicy = request.HighPrecisionNumericPolicy
        };
    }
}
