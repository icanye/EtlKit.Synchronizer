using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Api.Validation;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 运行环境参数管理（<c>/api/environments</c>）OpenAPI 端点注册器。
/// </summary>
public static class EnvironmentEndpoints
{
    /// <summary>
    /// 注册环境参数列表查询、详情获取、创建、幂等更新与受保护删除路由。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>环境管理路由组构建器。</returns>
    public static RouteGroupBuilder MapEnvironmentEndpoints(this IEndpointRouteBuilder app)
    {
        // 全局环境变量包含内网拓扑与 ${VAR} 凭据模板：仅运维与管理员可读（Viewer 一律 403），写操作收紧为仅 Admin。
        RouteGroupBuilder group = app.MapGroup("/api/environments")
            .WithTags("Environments")
            .RequireAuthorization(AuthPolicies.RequireOperator);

        group.MapGet("/", GetEnvironmentsAsync)
            .WithSummary("获取所有运行环境配置列表（仅管理员与运维操作员可见）")
            .Produces<IReadOnlyList<EnvironmentResponse>>(StatusCodes.Status200OK);

        group.MapGet("/{key}", GetEnvironmentByKeyAsync)
            .WithSummary("按唯一 Key 获取单个运行环境详情（仅管理员与运维操作员可见）")
            .Produces<EnvironmentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", CreateEnvironmentAsync)
            .RequireAuthorization(AuthPolicies.RequireAdmin)
            .WithSummary("创建新的运行环境配置（仅系统管理员可执行）")
            .Produces<EnvironmentResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{key}/update", UpsertEnvironmentAsync)
            .RequireAuthorization(AuthPolicies.RequireAdmin)
            .WithSummary("按 Key 创建或更新运行环境变量与默认并发/批次参数（仅系统管理员可执行）")
            .Produces<EnvironmentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPost("/{key}/delete", DeleteEnvironmentAsync)
            .RequireAuthorization(AuthPolicies.RequireAdmin)
            .WithSummary("删除未被数据源或同步作业引用的环境配置（仅系统管理员可执行）")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return group;
    }

    private static async Task<IResult> GetEnvironmentsAsync(
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        List<EnvironmentProfile> profiles = await db.EnvironmentProfiles
            .AsNoTracking()
            .OrderBy(e => e.Key)
            .ToListAsync(ct);

        return Results.Ok(profiles.Select(ApiDtoMapper.ToResponse).ToList());
    }

    private static async Task<IResult> GetEnvironmentByKeyAsync(
        string key,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        string normalized = key.Trim();
        EnvironmentProfile? entity = await FindByKeyCaseInsensitiveAsync(db, normalized, asNoTracking: true, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Environment not found",
                detail: $"Environment '{normalized}' does not exist.");
        }

        return Results.Ok(ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> CreateEnvironmentAsync(
        UpsertEnvironmentRequest request,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        string? validationError = ApiInputValidator.ValidateEnvironment(request.Key, request);
        if (validationError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid environment configuration",
                detail: validationError);
        }

        string trimmedKey = request.Key!.Trim();
        EnvironmentProfile? existing = await FindByKeyCaseInsensitiveAsync(db, trimmedKey, asNoTracking: true, ct);
        if (existing is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Environment key conflict",
                detail: $"Environment '{trimmedKey}' already exists.");
        }

        DateTime nowUtc = DateTime.UtcNow;
        var entity = new EnvironmentProfile
        {
            Key = trimmedKey,
            Name = request.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            Variables = request.Variables is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(request.Variables, StringComparer.OrdinalIgnoreCase),
            DefaultBatchSize = request.DefaultBatchSize,
            MaxParallelTables = request.MaxParallelTables,
            DefaultCommandTimeoutSeconds = request.DefaultCommandTimeoutSeconds,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };

        db.EnvironmentProfiles.Add(entity);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/environments/{entity.Key}", ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> UpsertEnvironmentAsync(
        string key,
        UpsertEnvironmentRequest request,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        string trimmedKey = key.Trim();
        string? validationError = ApiInputValidator.ValidateEnvironment(trimmedKey, request);
        if (validationError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid environment configuration",
                detail: validationError);
        }

        DateTime nowUtc = DateTime.UtcNow;
        EnvironmentProfile? entity = await FindByKeyCaseInsensitiveAsync(db, trimmedKey, asNoTracking: false, ct);
        if (entity is null)
        {
            entity = new EnvironmentProfile
            {
                Key = trimmedKey,
                CreatedAtUtc = nowUtc
            };
            db.EnvironmentProfiles.Add(entity);
        }

        entity.Name = request.Name.Trim();
        entity.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        entity.Variables = request.Variables is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(request.Variables, StringComparer.OrdinalIgnoreCase);
        entity.DefaultBatchSize = request.DefaultBatchSize;
        entity.MaxParallelTables = request.MaxParallelTables;
        entity.DefaultCommandTimeoutSeconds = request.DefaultCommandTimeoutSeconds;
        entity.UpdatedAtUtc = nowUtc;

        await db.SaveChangesAsync(ct);
        return Results.Ok(ApiDtoMapper.ToResponse(entity));
    }

    private static async Task<IResult> DeleteEnvironmentAsync(
        string key,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        string trimmedKey = key.Trim();
        EnvironmentProfile? entity = await FindByKeyCaseInsensitiveAsync(db, trimmedKey, asNoTracking: false, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Environment not found",
                detail: $"Environment '{trimmedKey}' does not exist.");
        }

        string lowerKey = entity.Key.ToLowerInvariant();
        bool referencedByDataSource = await db.DataSourceProfiles
            .AnyAsync(d => d.EnvironmentKey != null && d.EnvironmentKey.ToLower() == lowerKey, ct);
        bool referencedByJob = await db.SyncJobs
            .AnyAsync(j => j.EnvironmentKey.ToLower() == lowerKey, ct);

        if (referencedByDataSource || referencedByJob)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Environment is in use",
                detail: $"Environment '{entity.Key}' is referenced by existing data sources or sync jobs and cannot be deleted.");
        }

        db.EnvironmentProfiles.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static Task<EnvironmentProfile?> FindByKeyCaseInsensitiveAsync(
        SynchronizerDbContext db,
        string key,
        bool asNoTracking,
        CancellationToken ct)
    {
        string lower = key.ToLowerInvariant();
        IQueryable<EnvironmentProfile> query = asNoTracking
            ? db.EnvironmentProfiles.AsNoTracking()
            : db.EnvironmentProfiles;

        return query.FirstOrDefaultAsync(e => e.Key.ToLower() == lower, ct);
    }
}
