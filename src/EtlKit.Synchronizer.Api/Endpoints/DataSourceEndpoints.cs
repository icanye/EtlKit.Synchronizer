using System.Security.Claims;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Api.Validation;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.HttpApi;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 数据源与驱动参数管理、连通性测试及表元数据探查（<c>/api/datasources</c>）OpenAPI 端点注册器。
/// </summary>
public static class DataSourceEndpoints
{
    /// <summary>
    /// 注册数据源 CRUD、保存前/后连通性探测以及表清单与单表 Schema 探查端点（全部收紧为 <c>RequireOperator</c>，<c>Viewer</c> 不可见）。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>数据源管理路由组构建器。</returns>
    public static RouteGroupBuilder MapDataSourceEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/datasources")
            .WithTags("DataSources")
            .RequireAuthorization(AuthPolicies.RequireOperator);

        group.MapGet("/", GetDataSourcesAsync)
            .WithSummary("获取当前用户可见的数据源列表（管理员全量，运维仅见自有及公共共享，密码已脱敏）")
            .Produces<IReadOnlyList<DataSourceResponse>>(StatusCodes.Status200OK);

        group.MapGet("/{id:guid}", GetDataSourceByIdAsync)
            .WithSummary("按 ID 获取单个可见数据源及强类型驱动参数详情")
            .Produces<DataSourceResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", CreateDataSourceAsync)
            .WithSummary("创建数据源（绑定当前用户为所有者，仅管理员可设置公共共享范围或 LocalInfile 门控）")
            .Produces<DataSourceResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/update", UpdateDataSourceAsync)
            .WithSummary("更新数据源配置（仅管理员或所有者可编辑，密码留空时保留原有加密凭据不变）")
            .Produces<DataSourceResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/delete", DeleteDataSourceAsync)
            .WithSummary("删除未被同步作业引用的数据源（仅管理员或所有者可删除）")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/test", TestAdHocDataSourceAsync)
            .WithSummary("保存前临时测试数据源连接可用性与服务端能力")
            .Produces<ConnectionTestResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/databases", DiscoverDatabasesAsync)
            .WithSummary("根据主机与账号凭据检索服务端可见数据库名列表（供新增/编辑数据源下拉选择）")
            .Produces<DiscoverDatabasesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/test", TestSavedDataSourceAsync)
            .WithSummary("测试已保存可见数据源在指定运行环境下的连通性")
            .Produces<ConnectionTestResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/tables", ListTablesAsync)
            .WithSummary("列出指定可见数据源下的用户表清单")
            .Produces<IReadOnlyList<TableSummary>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/tables/{tableName}/schema", InspectTableSchemaAsync)
            .WithSummary("探查可见数据源单表完整字段定义、主键序号、自增属性与当前最大自增值")
            .Produces<TableSchemaResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/query/schema", InspectQuerySchemaAsync)
            .WithSummary("探查可见数据源上自定义只读 SQL 查询的结果集列定义与标准中间类型（零行扫描，他人私有库返 404）")
            .Produces<TableSchemaResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        group.MapPost("/{id:guid}/api/schema", InspectApiSchemaAsync)
            .WithSummary("探查 HTTP/REST API 数据源接口第一页样本，执行同步前认证、深度节点与数组一维化展平并推断表结构")
            .Produces<InspectApiSchemaResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        return group;
    }

    private static async Task<IResult> GetDataSourcesAsync(
        DbEngine? engine,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ICredentialProtector protector,
        CancellationToken ct)
    {
        if (engine.HasValue && !Enum.IsDefined(engine.Value))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid engine filter",
                detail: $"Engine value '{engine.Value}' is not a valid DbEngine.");
        }

        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        IQueryable<DataSourceProfile> query = accessGuard.ScopeVisibleDataSources(
            db.DataSourceProfiles.AsNoTracking(), user);

        if (engine.HasValue)
        {
            query = query.Where(d => d.Engine == engine.Value);
        }

        List<DataSourceProfile> list = await query.OrderBy(d => d.Name).ToListAsync(ct);
        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(
            db, list.Select(d => d.OwnerUserId), ct);

        var responses = list.Select(d =>
        {
            OwnerDisplayInfo? ownerInfo = d.OwnerUserId.HasValue && ownerMap.TryGetValue(d.OwnerUserId.Value, out OwnerDisplayInfo? info)
                ? info
                : null;
            ResourceAccessLevel effectiveAccess = accessGuard.EvaluateDataSourceAccess(user, d) ?? ResourceAccessLevel.ReadOnly;
            return ApiDtoMapper.ToResponse(d, protector, ownerInfo, effectiveAccess);
        }).ToList();

        return Results.Ok(responses);
    }

    private static async Task<IResult> GetDataSourceByIdAsync(
        Guid id,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ICredentialProtector protector,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        DataSourceProfile? entity = await db.DataSourceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id, ct);

        IResult? accessError = accessGuard.EnsureCanViewDataSource(user, entity, id);
        if (accessError is not null || entity is null)
        {
            return accessError!;
        }

        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(
            db, [entity.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = entity.OwnerUserId.HasValue && ownerMap.TryGetValue(entity.OwnerUserId.Value, out OwnerDisplayInfo? info)
            ? info
            : null;
        ResourceAccessLevel effectiveAccess = accessGuard.EvaluateDataSourceAccess(user, entity)!.Value;

        return Results.Ok(ApiDtoMapper.ToResponse(entity, protector, ownerInfo, effectiveAccess));
    }

    private static async Task<IResult> CreateDataSourceAsync(
        UpsertDataSourceRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        string? requestError = ApiInputValidator.ValidateDataSourceRequest(request, requireName: true);
        if (requestError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid DataSource request",
                detail: requestError);
        }

        IResult? privilegeError = accessGuard.EnsureCanSetPrivilegedDataSourceOptions(
            user,
            request.ShareScope,
            request.Options?.TrustedForLocalInfile == true);
        if (privilegeError is not null)
        {
            return privilegeError;
        }

        string normalizedName = request.Name.Trim();
        bool duplicateName = await db.DataSourceProfiles
            .AnyAsync(d => d.Name.ToLower() == normalizedName.ToLower(), ct);
        if (duplicateName)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Duplicate DataSource name",
                detail: $"A DataSource named '{normalizedName}' already exists.");
        }

        (string? canonicalEnvKey, IResult? envError) = await ValidateOptionalEnvironmentKeyAsync(db, request.EnvironmentKey, ct);
        if (envError is not null)
        {
            return envError;
        }

        var entity = new DataSourceProfile
        {
            CreatedAtUtc = DateTime.UtcNow,
            OwnerUserId = user.UserId,
            ShareScope = user.IsAdmin
                ? (request.ShareScope ?? DataSourceShareScope.Private)
                : DataSourceShareScope.Private
        };
        ApiDtoMapper.ApplyToEntity(request, entity, protector, isUpdate: false);
        entity.EnvironmentKey = canonicalEnvKey;

        string? validationError = ApiInputValidator.ValidateDataSourceProfile(entity, connectionGuard);
        if (validationError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid DataSource options",
                detail: validationError);
        }

        db.DataSourceProfiles.Add(entity);
        await db.SaveChangesAsync(ct);

        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(db, [entity.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = ownerMap.GetValueOrDefault(user.UserId);
        ResourceAccessLevel effectiveAccess = accessGuard.EvaluateDataSourceAccess(user, entity)!.Value;
        return Results.Created(
            $"/api/datasources/{entity.Id}",
            ApiDtoMapper.ToResponse(entity, protector, ownerInfo, effectiveAccess));
    }

    private static async Task<IResult> UpdateDataSourceAsync(
        Guid id,
        UpsertDataSourceRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        DataSourceProfile? entity = await db.DataSourceProfiles.FirstOrDefaultAsync(d => d.Id == id, ct);

        IResult? modifyError = accessGuard.EnsureCanModifyDataSource(user, entity, id);
        if (modifyError is not null || entity is null)
        {
            return modifyError!;
        }

        string? requestError = ApiInputValidator.ValidateDataSourceRequest(request, requireName: true);
        if (requestError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid DataSource request",
                detail: requestError);
        }

        IResult? privilegeError = accessGuard.EnsureCanSetPrivilegedDataSourceOptions(
            user,
            request.ShareScope,
            request.Options?.TrustedForLocalInfile == true);
        if (privilegeError is not null)
        {
            return privilegeError;
        }

        if (entity.Engine != request.Engine)
        {
            bool usedByTask = await db.SyncTableTasks
                .AnyAsync(t => t.SourceDataSourceId == id || t.TargetDataSourceId == id, ct);
            if (usedByTask)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "DataSource engine cannot be changed while referenced",
                    detail: $"DataSource '{entity.Name}' is referenced by one or more SyncTableTasks; changing Engine from '{entity.Engine}' to '{request.Engine}' is not allowed.");
            }
        }

        string normalizedName = request.Name.Trim();
        bool duplicateName = await db.DataSourceProfiles
            .AnyAsync(d => d.Id != id && d.Name.ToLower() == normalizedName.ToLower(), ct);
        if (duplicateName)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Duplicate DataSource name",
                detail: $"Another DataSource named '{normalizedName}' already exists.");
        }

        (string? canonicalEnvKey, IResult? envError) = await ValidateOptionalEnvironmentKeyAsync(db, request.EnvironmentKey, ct);
        if (envError is not null)
        {
            return envError;
        }

        ApiDtoMapper.ApplyToEntity(request, entity, protector, isUpdate: true);
        entity.EnvironmentKey = canonicalEnvKey;
        if (request.ShareScope.HasValue)
        {
            entity.ShareScope = user.IsAdmin ? request.ShareScope.Value : DataSourceShareScope.Private;
        }

        string? validationError = ApiInputValidator.ValidateDataSourceProfile(entity, connectionGuard);
        if (validationError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid DataSource options",
                detail: validationError);
        }

        await db.SaveChangesAsync(ct);

        Dictionary<Guid, OwnerDisplayInfo> ownerMap = await accessGuard.LoadOwnerInfoMapAsync(db, [entity.OwnerUserId], ct);
        OwnerDisplayInfo? ownerInfo = entity.OwnerUserId.HasValue ? ownerMap.GetValueOrDefault(entity.OwnerUserId.Value) : null;
        ResourceAccessLevel effectiveAccess = accessGuard.EvaluateDataSourceAccess(user, entity)!.Value;
        return Results.Ok(ApiDtoMapper.ToResponse(entity, protector, ownerInfo, effectiveAccess));
    }

    private static async Task<IResult> DeleteDataSourceAsync(
        Guid id,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        DataSourceProfile? entity = await db.DataSourceProfiles.FirstOrDefaultAsync(d => d.Id == id, ct);

        IResult? modifyError = accessGuard.EnsureCanModifyDataSource(user, entity, id);
        if (modifyError is not null || entity is null)
        {
            return modifyError!;
        }

        bool usedByTask = await db.SyncTableTasks
            .AnyAsync(t => t.SourceDataSourceId == id || t.TargetDataSourceId == id, ct);
        if (usedByTask)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "DataSource is referenced by sync jobs",
                detail: $"DataSource '{entity.Name}' is used by one or more SyncTableTasks and cannot be deleted.");
        }

        db.DataSourceProfiles.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> TestAdHocDataSourceAsync(
        TestAdHocDataSourceRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        string? requestError = ApiInputValidator.ValidateDataSourceRequest(request, requireName: false);
        if (requestError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid DataSource test request",
                detail: requestError);
        }

        IResult? privilegeError = accessGuard.EnsureCanSetPrivilegedDataSourceOptions(
            user,
            requestedShareScope: null,
            request.Options?.TrustedForLocalInfile == true);
        if (privilegeError is not null)
        {
            return privilegeError;
        }

        var tempProfile = new DataSourceProfile();
        IResult? credentialGateError = await EndpointConnectionResolver.ApplyAdHocProfileWithCredentialGateAsync(
            db, user, accessGuard, request, request.ExistingDataSourceId, tempProfile, protector, ct);
        if (credentialGateError is not null)
        {
            return credentialGateError;
        }

        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveFromProfileAsync(
            db, tempProfile, request.EnvironmentKey, interpolator, protector, connectionGuard, ct);
        if (error is not null || ctx is null)
        {
            return error!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(ctx.Engine);
        try
        {
            ConnectionTestResult result = await provider.TestConnectionAsync(ctx, ct);
            return Results.Ok(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }

    private static async Task<IResult> DiscoverDatabasesAsync(
        DiscoverDatabasesRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        string? requestError = ApiInputValidator.ValidateDataSourceRequest(request, requireName: false);
        if (requestError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid database discovery request",
                detail: requestError);
        }

        IResult? privilegeError = accessGuard.EnsureCanSetPrivilegedDataSourceOptions(
            user,
            requestedShareScope: null,
            request.Options?.TrustedForLocalInfile == true);
        if (privilegeError is not null)
        {
            return privilegeError;
        }

        string? effectiveDatabaseName = string.IsNullOrWhiteSpace(request.DatabaseName)
            ? ResolveBootstrapDatabase(request.Engine)
            : request.DatabaseName.Trim();

        if (string.IsNullOrWhiteSpace(effectiveDatabaseName))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Database name required",
                detail: "Oracle 需先填写服务名 (Service Name) 后才能建立连接，请先手动输入服务名。");
        }

        var tempProfile = new DataSourceProfile();
        IResult? credentialGateError = await EndpointConnectionResolver.ApplyAdHocProfileWithCredentialGateAsync(
            db, user, accessGuard, request, request.ExistingDataSourceId, tempProfile, protector, ct);
        if (credentialGateError is not null)
        {
            return credentialGateError;
        }

        tempProfile.DatabaseName = effectiveDatabaseName;

        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveFromProfileAsync(
            db, tempProfile, request.EnvironmentKey, interpolator, protector, connectionGuard, ct);
        if (error is not null || ctx is null)
        {
            return error!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(ctx.Engine);
        try
        {
            IReadOnlyList<string> databases = await provider.GetDatabasesAsync(ctx, ct);
            return Results.Ok(new DiscoverDatabasesResponse { Databases = databases });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }

    private static async Task<(string? CanonicalKey, IResult? Error)> ValidateOptionalEnvironmentKeyAsync(
        SynchronizerDbContext db,
        string? environmentKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(environmentKey))
        {
            return (null, null);
        }

        string lowerKey = environmentKey.Trim().ToLowerInvariant();
        string? existingKey = await db.EnvironmentProfiles
            .AsNoTracking()
            .Where(e => e.Key.ToLower() == lowerKey)
            .Select(e => e.Key)
            .FirstOrDefaultAsync(ct);

        if (existingKey is null)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Unknown environment key",
                detail: $"Environment '{environmentKey.Trim()}' does not exist."));
        }

        return (existingKey, null);
    }

    /// <summary>
    /// 在用户尚未填写数据库名时，为各引擎提供只读引导库用于建立初始握手连接（不放松 ConnectionStringGuard 校验）。
    /// </summary>
    private static string? ResolveBootstrapDatabase(DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => "master",
        DbEngine.Postgres => "postgres",
        DbEngine.MySql or DbEngine.Doris => "information_schema",
        DbEngine.Oracle => null,
        _ => null
    };

    private static async Task<IResult> TestSavedDataSourceAsync(
        Guid id,
        string? environmentKey,
        TestSavedDataSourceRequest? body,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        string? envOverride = !string.IsNullOrWhiteSpace(environmentKey)
            ? environmentKey
            : body?.EnvironmentKey;

        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, id, envOverride, interpolator, protector, connectionGuard, ct);
        if (error is not null || ctx is null)
        {
            return error!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(ctx.Engine);
        try
        {
            ConnectionTestResult result = await provider.TestConnectionAsync(ctx, ct);
            return Results.Ok(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }

    private static async Task<IResult> ListTablesAsync(
        Guid id,
        string? schema,
        string? environmentKey,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, id, environmentKey, interpolator, protector, connectionGuard, ct);
        if (error is not null || ctx is null)
        {
            return error!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(ctx.Engine);
        try
        {
            string? targetSchema = string.IsNullOrWhiteSpace(schema) ? ctx.DefaultSchema : schema.Trim();
            IReadOnlyList<TableSummary> tables = await provider.GetTablesAsync(ctx, targetSchema, ct);
            return Results.Ok(tables);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }

    private static async Task<IResult> InspectTableSchemaAsync(
        Guid id,
        string tableName,
        string? schema,
        string? environmentKey,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Table name must not be empty.");
        }

        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, user, accessGuard, id, environmentKey, interpolator, protector, connectionGuard, ct);
        if (error is not null || ctx is null)
        {
            return error!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(ctx.Engine);
        try
        {
            string? effectiveSchema = string.IsNullOrWhiteSpace(schema) ? ctx.DefaultSchema : schema.Trim();
            TableSchema? inspected = await provider.InspectTableSchemaAsync(ctx, effectiveSchema, tableName.Trim(), ct);
            if (inspected is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Table not found",
                    detail: $"Table '{tableName}' was not found in data source '{ctx.DataSourceName}'.");
            }

            long? maxAutoIncrement = null;
            if (inspected.AutoIncrementColumn is { } autoCol)
            {
                maxAutoIncrement = await provider.GetMaxAutoIncrementValueAsync(
                    ctx, inspected.SchemaName ?? effectiveSchema, inspected.TableName, autoCol.Name, ct);
            }

            return Results.Ok(ApiDtoMapper.ToResponse(inspected, maxAutoIncrement));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }

    private static async Task<IResult> InspectQuerySchemaAsync(
        Guid id,
        InspectQuerySchemaRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        // 先执行与 /tables 相同的源数据源权限门控（他人私有库一律返 404 防 GUID 枚举，绝不在未鉴权前泄露 SQL 校验差异）。
        DataSourceProfile? profile = await db.DataSourceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id, ct);

        IResult? sourceAccessError = accessGuard.EnsureCanUseAsSource(user, profile, id);
        if (sourceAccessError is not null || profile is null)
        {
            return sourceAccessError!;
        }

        if (!CustomQuerySqlGuard.TryValidateReadOnlyQuery(request.QuerySql, out string normalizedSql, out string? sqlError))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid custom SQL query",
                detail: sqlError);
        }

        (ResolvedConnectionContext? ctx, IResult? resolveError) = await EndpointConnectionResolver.ResolveFromProfileAsync(
            db, profile, request.EnvironmentKey, interpolator, protector, connectionGuard, ct);
        if (resolveError is not null || ctx is null)
        {
            return resolveError!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(ctx.Engine);
        try
        {
            TableSchema inspected = await provider.InspectQuerySchemaAsync(ctx, normalizedSql, "custom_query", ct);
            return Results.Ok(ApiDtoMapper.ToResponse(inspected, currentMaxAutoIncrementValue: null));
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid custom SQL query result schema",
                detail: SecretRedactor.Redact(ex.Message, 1024, ctx.DecryptedPassword));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }

    private static async Task<IResult> InspectApiSchemaAsync(
        Guid id,
        InspectApiSchemaRequest request,
        ClaimsPrincipal principal,
        SynchronizerDbContext db,
        IResourceAccessGuard accessGuard,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);

        DataSourceProfile? profile = await db.DataSourceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id, ct);

        IResult? sourceAccessError = accessGuard.EnsureCanUseAsSource(user, profile, id);
        if (sourceAccessError is not null || profile is null)
        {
            return sourceAccessError!;
        }

        if (profile.Engine != DbEngine.HttpApi)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid data source engine",
                detail: $"数据源 '{profile.Name}' 引擎为 '{profile.Engine}'，仅 HttpApi 数据源支持接口 Schema 探查。");
        }

        string? configError = ApiInputValidator.ValidateHttpApiSourceConfig(request.ApiConfig);
        if (configError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid HTTP API source configuration",
                detail: configError);
        }

        (ResolvedConnectionContext? ctx, IResult? resolveError) = await EndpointConnectionResolver.ResolveFromProfileAsync(
            db, profile, request.EnvironmentKey, interpolator, protector, connectionGuard, ct);
        if (resolveError is not null || ctx is null)
        {
            return resolveError!;
        }

        IDbDialectSchemaProvider provider = serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(DbEngine.HttpApi);
        if (provider is not HttpApiSchemaProvider apiProvider)
        {
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "HttpApiSchemaProvider not registered");
        }

        try
        {
            ApiSchemaProbeResult probe = await apiProvider.InspectApiSchemaAsync(
                ctx, request.ApiConfig, request.VirtualTableName, lastWatermarkValue: null, ct);
            return Results.Ok(new InspectApiSchemaResponse
            {
                Schema = ApiDtoMapper.ToResponse(probe.Schema, currentMaxAutoIncrementValue: null),
                SampleRows = probe.SampleRows,
                ResolvedUrl = probe.ResolvedUrl,
                RawItemCount = probe.RawItemCount
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "HTTP API schema inspection failed",
                detail: SecretRedactor.Redact(ex.Message, 1024, ctx.DecryptedPassword));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EndpointConnectionResolver.MapDatabaseFailure(ex, ctx.DecryptedPassword);
        }
    }
}
