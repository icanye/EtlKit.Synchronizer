using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Validation;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 数据源与驱动参数管理、连通性测试及表元数据探查（<c>/api/datasources</c>）OpenAPI 端点注册器。
/// </summary>
public static class DataSourceEndpoints
{
    /// <summary>
    /// 注册数据源 CRUD、保存前/后连通性探测以及表清单与单表 Schema 探查端点。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>数据源管理路由组构建器。</returns>
    public static RouteGroupBuilder MapDataSourceEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/datasources")
            .WithTags("DataSources");

        group.MapGet("/", GetDataSourcesAsync)
            .WithSummary("获取所有数据源列表（密码已脱敏，支持按数据库引擎筛选）")
            .Produces<IReadOnlyList<DataSourceResponse>>(StatusCodes.Status200OK);

        group.MapGet("/{id:guid}", GetDataSourceByIdAsync)
            .WithSummary("按 ID 获取单个数据源及强类型驱动参数详情")
            .Produces<DataSourceResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/", CreateDataSourceAsync)
            .WithSummary("创建数据源（加密保存密码并预检连接参数白名单）")
            .Produces<DataSourceResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/update", UpdateDataSourceAsync)
            .WithSummary("更新数据源配置（密码留空时保留原有加密凭据不变）")
            .Produces<DataSourceResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/delete", DeleteDataSourceAsync)
            .WithSummary("删除未被同步作业引用的数据源")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/test", TestAdHocDataSourceAsync)
            .WithSummary("保存前临时测试数据源连接可用性与服务端能力")
            .Produces<ConnectionTestResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPost("/databases", DiscoverDatabasesAsync)
            .WithSummary("根据主机与账号凭据检索服务端可见数据库名列表（供新增/编辑数据源下拉选择）")
            .Produces<DiscoverDatabasesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/test", TestSavedDataSourceAsync)
            .WithSummary("测试已保存数据源在指定运行环境下的连通性")
            .Produces<ConnectionTestResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/tables", ListTablesAsync)
            .WithSummary("列出指定数据源下的用户表清单")
            .Produces<IReadOnlyList<TableSummary>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/tables/{tableName}/schema", InspectTableSchemaAsync)
            .WithSummary("探查单表完整字段定义、主键序号、自增属性与当前最大自增值")
            .Produces<TableSchemaResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> GetDataSourcesAsync(
        DbEngine? engine,
        SynchronizerDbContext db,
        ICredentialProtector protector,
        CancellationToken ct)
    {
        IQueryable<DataSourceProfile> query = db.DataSourceProfiles.AsNoTracking();
        if (engine.HasValue)
        {
            query = query.Where(d => d.Engine == engine.Value);
        }

        List<DataSourceProfile> list = await query.OrderBy(d => d.Name).ToListAsync(ct);
        return Results.Ok(list.Select(d => ApiDtoMapper.ToResponse(d, protector)).ToList());
    }

    private static async Task<IResult> GetDataSourceByIdAsync(
        Guid id,
        SynchronizerDbContext db,
        ICredentialProtector protector,
        CancellationToken ct)
    {
        DataSourceProfile? entity = await db.DataSourceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id, ct);

        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "DataSource not found",
                detail: $"DataSource '{id}' does not exist.");
        }

        return Results.Ok(ApiDtoMapper.ToResponse(entity, protector));
    }

    private static async Task<IResult> CreateDataSourceAsync(
        UpsertDataSourceRequest request,
        SynchronizerDbContext db,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "DataSource name must not be empty.");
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

        var entity = new DataSourceProfile { CreatedAtUtc = DateTime.UtcNow };
        ApiDtoMapper.ApplyToEntity(request, entity, protector, isUpdate: false);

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
        return Results.Created($"/api/datasources/{entity.Id}", ApiDtoMapper.ToResponse(entity, protector));
    }

    private static async Task<IResult> UpdateDataSourceAsync(
        Guid id,
        UpsertDataSourceRequest request,
        SynchronizerDbContext db,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        CancellationToken ct)
    {
        DataSourceProfile? entity = await db.DataSourceProfiles.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "DataSource not found",
                detail: $"DataSource '{id}' does not exist.");
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "DataSource name must not be empty.");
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

        ApiDtoMapper.ApplyToEntity(request, entity, protector, isUpdate: true);

        string? validationError = ApiInputValidator.ValidateDataSourceProfile(entity, connectionGuard);
        if (validationError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid DataSource options",
                detail: validationError);
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(ApiDtoMapper.ToResponse(entity, protector));
    }

    private static async Task<IResult> DeleteDataSourceAsync(
        Guid id,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        DataSourceProfile? entity = await db.DataSourceProfiles.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (entity is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "DataSource not found",
                detail: $"DataSource '{id}' does not exist.");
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
        UpsertDataSourceRequest request,
        SynchronizerDbContext db,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        var tempProfile = new DataSourceProfile();
        ApiDtoMapper.ApplyToEntity(request, tempProfile, protector, isUpdate: false);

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
        SynchronizerDbContext db,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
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
        // 编辑态未重新输入密码时，若传入了 ExistingDataSourceId，从本地元数据库复用其已加密凭据。
        if (request.ExistingDataSourceId is { } existingId && string.IsNullOrEmpty(request.Password))
        {
            DataSourceProfile? saved = await db.DataSourceProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == existingId, ct);
            if (saved is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "DataSource not found",
                    detail: $"DataSource '{existingId}' does not exist.");
            }

            tempProfile.EncryptedPassword = saved.EncryptedPassword;
            ApiDtoMapper.ApplyToEntity(request, tempProfile, protector, isUpdate: true);
        }
        else
        {
            ApiDtoMapper.ApplyToEntity(request, tempProfile, protector, isUpdate: false);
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
        HttpRequest httpRequest,
        SynchronizerDbContext db,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        string? envOverride = environmentKey;
        if (string.IsNullOrWhiteSpace(envOverride) &&
            httpRequest.ContentLength is > 0 &&
            httpRequest.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            TestSavedDataSourceRequest? body = await httpRequest.ReadFromJsonAsync<TestSavedDataSourceRequest>(ct);
            envOverride = body?.EnvironmentKey;
        }

        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, id, envOverride, interpolator, protector, connectionGuard, ct);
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
        SynchronizerDbContext db,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector protector,
        IConnectionStringGuard connectionGuard,
        IServiceProvider serviceProvider,
        CancellationToken ct)
    {
        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, id, environmentKey, interpolator, protector, connectionGuard, ct);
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
        SynchronizerDbContext db,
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

        (ResolvedConnectionContext? ctx, IResult? error) = await EndpointConnectionResolver.ResolveSavedAsync(
            db, id, environmentKey, interpolator, protector, connectionGuard, ct);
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
}
