using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Infrastructure.Orchestration;

namespace EtlKit.Synchronizer.Api.Mapping;

/// <summary>
/// 显式无反射的领域模型与 OpenAPI DTO 转换器，集中落实施加密码脱敏、保留既有密文、行级权限摘要回显与水位线保护逻辑。
/// </summary>
public static class ApiDtoMapper
{
    /// <summary>
    /// 将 <see cref="EnvironmentProfile"/> 转换为 OpenAPI 响应 DTO。
    /// </summary>
    public static EnvironmentResponse ToResponse(EnvironmentProfile entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return new EnvironmentResponse
        {
            Id = entity.Id,
            Key = entity.Key,
            Name = entity.Name,
            Description = entity.Description,
            Variables = new Dictionary<string, string>(entity.Variables, StringComparer.OrdinalIgnoreCase),
            DefaultBatchSize = entity.DefaultBatchSize,
            MaxParallelTables = entity.MaxParallelTables,
            DefaultCommandTimeoutSeconds = entity.DefaultCommandTimeoutSeconds,
            CreatedAtUtc = entity.CreatedAtUtc,
            UpdatedAtUtc = entity.UpdatedAtUtc
        };
    }

    /// <summary>
    /// 将 <see cref="DataSourceProfile"/> 转换为已脱敏的 OpenAPI 响应 DTO（绝不输出明文密码或底层密文）。
    /// </summary>
    public static DataSourceResponse ToResponse(
        DataSourceProfile entity,
        ICredentialProtector protector,
        OwnerDisplayInfo? ownerInfo = null,
        ResourceAccessLevel effectiveAccess = ResourceAccessLevel.Admin)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(protector);

        bool hasPassword = !string.IsNullOrEmpty(entity.EncryptedPassword);

        return new DataSourceResponse
        {
            Id = entity.Id,
            Name = entity.Name,
            Engine = entity.Engine,
            Host = entity.Host,
            Port = entity.Port,
            EffectivePort = entity.EffectivePort,
            DatabaseName = entity.DatabaseName,
            DefaultSchema = entity.DefaultSchema,
            Username = entity.Username,
            HasPassword = hasPassword,
            MaskedPassword = protector.Mask(entity.EncryptedPassword),
            EnvironmentKey = entity.EnvironmentKey,
            OwnerUserId = entity.OwnerUserId,
            OwnerUsername = ownerInfo?.Username,
            OwnerDisplayName = ownerInfo?.DisplayName,
            ShareScope = entity.ShareScope,
            EffectiveAccess = effectiveAccess,
            Options = ToDto(entity.Options),
            CreatedAtUtc = entity.CreatedAtUtc,
            UpdatedAtUtc = entity.UpdatedAtUtc
        };
    }

    /// <summary>
    /// 将创建或更新请求应用到 <see cref="DataSourceProfile"/> 实体，遵循“未传新密码则保留既有密文不变”的只写密钥规则。
    /// </summary>
    public static void ApplyToEntity(
        UpsertDataSourceRequest request,
        DataSourceProfile target,
        ICredentialProtector protector,
        bool isUpdate)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(protector);

        target.Name = (request.Name ?? string.Empty).Trim();
        target.Engine = request.Engine;
        target.Host = (request.Host ?? string.Empty).Trim();
        target.Port = request.Port;
        target.DatabaseName = (request.DatabaseName ?? string.Empty).Trim();
        target.DefaultSchema = TrimOrNull(request.DefaultSchema);
        target.Username = (request.Username ?? string.Empty).Trim();
        target.EnvironmentKey = TrimOrNull(request.EnvironmentKey);
        target.Options = ToModel(request.Options);
        target.UpdatedAtUtc = DateTime.UtcNow;

        // 只写凭据更新策略：前端在编辑表单未改动密码框时传 null 或空串，后端保持原 EncryptedPassword 不变，避免用户每次改超时参数都需重输密码。
        if (!string.IsNullOrEmpty(request.Password))
        {
            target.EncryptedPassword = protector.Protect(request.Password);
        }
        else if (!isUpdate)
        {
            target.EncryptedPassword = string.Empty;
        }
    }

    /// <summary>
    /// 将驱动选项 DTO 转换为领域对象。
    /// </summary>
    public static DriverProfileOptions ToModel(DriverProfileOptionsDto? dto)
    {
        if (dto is null)
        {
            return new DriverProfileOptions();
        }

        return new DriverProfileOptions
        {
            CommandTimeoutSeconds = dto.CommandTimeoutSeconds,
            ConnectTimeoutSeconds = dto.ConnectTimeoutSeconds > 0 ? dto.ConnectTimeoutSeconds : 15,
            BatchSizeOverride = dto.BatchSizeOverride,
            UseSsl = dto.UseSsl,
            TrustServerCertificate = dto.TrustServerCertificate,
            TrustedForLocalInfile = dto.TrustedForLocalInfile,
            ExtraSafeParameters = dto.ExtraSafeParameters is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(dto.ExtraSafeParameters, StringComparer.OrdinalIgnoreCase),
            Doris = dto.Doris is null
                ? new DorisDriverOptions()
                : new DorisDriverOptions
                {
                    FeHttpPort = dto.Doris.FeHttpPort > 0 ? dto.Doris.FeHttpPort : 8030,
                    BeHttpPort = dto.Doris.BeHttpPort > 0 ? dto.Doris.BeHttpPort : 8040,
                    BeHostMap = dto.Doris.BeHostMap is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(dto.Doris.BeHostMap, StringComparer.OrdinalIgnoreCase),
                    TwoPhaseCommit = dto.Doris.TwoPhaseCommit,
                    StreamLoadTimeoutSeconds = dto.Doris.StreamLoadTimeoutSeconds > 0 ? dto.Doris.StreamLoadTimeoutSeconds : 600,
                    MaxFilterRatio = dto.Doris.MaxFilterRatio,
                    ProbeConnectTimeoutMilliseconds = dto.Doris.ProbeConnectTimeoutMilliseconds > 0
                        ? dto.Doris.ProbeConnectTimeoutMilliseconds
                        : 1500
                },
            HttpApi = dto.HttpApi is null
                ? new HttpApiDriverOptions()
                : new HttpApiDriverOptions
                {
                    BaseUrl = TrimOrNull(dto.HttpApi.BaseUrl),
                    DefaultHeaders = dto.HttpApi.DefaultHeaders is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(dto.HttpApi.DefaultHeaders, StringComparer.OrdinalIgnoreCase),
                    DefaultQueryParameters = dto.HttpApi.DefaultQueryParameters is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(dto.HttpApi.DefaultQueryParameters, StringComparer.OrdinalIgnoreCase),
                    RequestTimeoutSeconds = dto.HttpApi.RequestTimeoutSeconds > 0 ? dto.HttpApi.RequestTimeoutSeconds : 60,
                    FollowRedirects = dto.HttpApi.FollowRedirects,
                    PreSyncAuth = dto.HttpApi.PreSyncAuth is null
                        ? new HttpApiAuthOptions()
                        : new HttpApiAuthOptions
                        {
                            Mode = dto.HttpApi.PreSyncAuth.Mode,
                            AuthUrl = TrimOrNull(dto.HttpApi.PreSyncAuth.AuthUrl),
                            HttpMethod = string.IsNullOrWhiteSpace(dto.HttpApi.PreSyncAuth.HttpMethod) ? "POST" : dto.HttpApi.PreSyncAuth.HttpMethod.Trim().ToUpperInvariant(),
                            ContentType = string.IsNullOrWhiteSpace(dto.HttpApi.PreSyncAuth.ContentType) ? "application/json" : dto.HttpApi.PreSyncAuth.ContentType.Trim(),
                            Headers = dto.HttpApi.PreSyncAuth.Headers is null
                                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, string>(dto.HttpApi.PreSyncAuth.Headers, StringComparer.OrdinalIgnoreCase),
                            BodyTemplate = dto.HttpApi.PreSyncAuth.BodyTemplate,
                            TokenJsonPath = TrimOrNull(dto.HttpApi.PreSyncAuth.TokenJsonPath),
                            ExtractFields = dto.HttpApi.PreSyncAuth.ExtractFields is null
                                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, string>(dto.HttpApi.PreSyncAuth.ExtractFields, StringComparer.OrdinalIgnoreCase),
                            InjectLocation = dto.HttpApi.PreSyncAuth.InjectLocation,
                            InjectName = string.IsNullOrWhiteSpace(dto.HttpApi.PreSyncAuth.InjectName) ? "Authorization" : dto.HttpApi.PreSyncAuth.InjectName.Trim(),
                            InjectValueTemplate = string.IsNullOrWhiteSpace(dto.HttpApi.PreSyncAuth.InjectValueTemplate) ? "Bearer ${auth.token}" : dto.HttpApi.PreSyncAuth.InjectValueTemplate,
                            ExpiresInJsonPath = TrimOrNull(dto.HttpApi.PreSyncAuth.ExpiresInJsonPath),
                            DefaultCacheSeconds = Math.Max(0, dto.HttpApi.PreSyncAuth.DefaultCacheSeconds)
                        }
                }
        };
    }

    /// <summary>
    /// 将领域驱动选项转换为 DTO。
    /// </summary>
    public static DriverProfileOptionsDto ToDto(DriverProfileOptions model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return new DriverProfileOptionsDto
        {
            CommandTimeoutSeconds = model.CommandTimeoutSeconds,
            ConnectTimeoutSeconds = model.ConnectTimeoutSeconds,
            BatchSizeOverride = model.BatchSizeOverride,
            UseSsl = model.UseSsl,
            TrustServerCertificate = model.TrustServerCertificate,
            TrustedForLocalInfile = model.TrustedForLocalInfile,
            ExtraSafeParameters = new Dictionary<string, string>(model.ExtraSafeParameters, StringComparer.OrdinalIgnoreCase),
            Doris = new DorisDriverOptionsDto
            {
                FeHttpPort = model.Doris.FeHttpPort,
                BeHttpPort = model.Doris.BeHttpPort,
                BeHostMap = new Dictionary<string, string>(model.Doris.BeHostMap, StringComparer.OrdinalIgnoreCase),
                TwoPhaseCommit = model.Doris.TwoPhaseCommit,
                StreamLoadTimeoutSeconds = model.Doris.StreamLoadTimeoutSeconds,
                MaxFilterRatio = model.Doris.MaxFilterRatio,
                ProbeConnectTimeoutMilliseconds = model.Doris.ProbeConnectTimeoutMilliseconds
            },
            HttpApi = new HttpApiDriverOptionsDto
            {
                BaseUrl = model.HttpApi.BaseUrl,
                DefaultHeaders = new Dictionary<string, string>(model.HttpApi.DefaultHeaders, StringComparer.OrdinalIgnoreCase),
                DefaultQueryParameters = new Dictionary<string, string>(model.HttpApi.DefaultQueryParameters, StringComparer.OrdinalIgnoreCase),
                RequestTimeoutSeconds = model.HttpApi.RequestTimeoutSeconds,
                FollowRedirects = model.HttpApi.FollowRedirects,
                PreSyncAuth = new HttpApiAuthOptionsDto
                {
                    Mode = model.HttpApi.PreSyncAuth.Mode,
                    AuthUrl = model.HttpApi.PreSyncAuth.AuthUrl,
                    HttpMethod = model.HttpApi.PreSyncAuth.HttpMethod,
                    ContentType = model.HttpApi.PreSyncAuth.ContentType,
                    Headers = new Dictionary<string, string>(model.HttpApi.PreSyncAuth.Headers, StringComparer.OrdinalIgnoreCase),
                    BodyTemplate = model.HttpApi.PreSyncAuth.BodyTemplate,
                    TokenJsonPath = model.HttpApi.PreSyncAuth.TokenJsonPath,
                    ExtractFields = new Dictionary<string, string>(model.HttpApi.PreSyncAuth.ExtractFields, StringComparer.OrdinalIgnoreCase),
                    InjectLocation = model.HttpApi.PreSyncAuth.InjectLocation,
                    InjectName = model.HttpApi.PreSyncAuth.InjectName,
                    InjectValueTemplate = model.HttpApi.PreSyncAuth.InjectValueTemplate,
                    ExpiresInJsonPath = model.HttpApi.PreSyncAuth.ExpiresInJsonPath,
                    DefaultCacheSeconds = model.HttpApi.PreSyncAuth.DefaultCacheSeconds
                }
            }
        };
    }

    /// <summary>
    /// 将 <see cref="TableSchema"/> 与探查出的当前最大自增值组合映射为 API 响应。
    /// </summary>
    public static TableSchemaResponse ToResponse(TableSchema schema, long? currentMaxAutoIncrementValue)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new TableSchemaResponse
        {
            Engine = schema.Engine,
            SchemaName = schema.SchemaName,
            TableName = schema.TableName,
            Comment = schema.Comment,
            HasPrimaryKey = schema.HasPrimaryKey,
            PrimaryKeyColumnNames = schema.PrimaryKeyColumns.Select(c => c.Name).ToList(),
            AutoIncrementColumnName = schema.AutoIncrementColumn?.Name,
            CurrentMaxAutoIncrementValue = currentMaxAutoIncrementValue,
            Columns = schema.Columns,
            NativeCreateTableDdl = schema.NativeCreateTableDdl
        };
    }

    /// <summary>
    /// 将 <see cref="SchemaSyncPlan"/> 转换为兼容前端 DDL 预览弹窗的响应 DTO。
    /// </summary>
    public static SchemaPlanResponse ToResponse(SchemaSyncPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var allDiffs = new List<SchemaDiffItem>(plan.SafeActions.Count + plan.BlockingDiffs.Count);
        allDiffs.AddRange(plan.SafeActions);
        allDiffs.AddRange(plan.BlockingDiffs);

        string? createTableDdl = plan.SafeActions
            .FirstOrDefault(a => a.DiffType == SchemaDiffType.CreateTable && !string.IsNullOrWhiteSpace(a.SqlStatement))
            ?.SqlStatement;

        return new SchemaPlanResponse
        {
            SourceEngine = plan.SourceEngine,
            TargetEngine = plan.TargetEngine,
            TargetSchema = plan.TargetSchema,
            TargetTable = plan.TargetTable,
            TargetTableExists = plan.TargetTableExists,
            Policy = plan.Policy,
            IsHomogeneous = plan.IsHomogeneous,
            CanProceed = plan.CanProceed,
            HasDestructiveChanges = allDiffs.Any(d => d.IsDestructive),
            GeneratedCreateTableDdl = createTableDdl,
            SafeActions = plan.SafeActions,
            BlockingDiffs = plan.BlockingDiffs,
            Diffs = allDiffs,
            EffectiveTargetSchema = plan.EffectiveTargetSchema,
            Warnings = plan.Warnings
        };
    }

    /// <summary>
    /// 将单表配置请求转换为领域 <see cref="SyncTableTask"/>，在编辑场景下智能保留已推进的增量水位线。
    /// </summary>
    public static SyncTableTask ToTaskEntity(
        UpsertSyncTableTaskRequest req,
        Guid jobId,
        IReadOnlyDictionary<Guid, SyncTableTask>? existingById = null,
        IReadOnlyList<SyncTableTask>? existingTasks = null,
        bool allowPreserveExistingId = true,
        int? defaultTaskOrder = null)
    {
        ArgumentNullException.ThrowIfNull(req);

        string targetTable = (req.TargetTable ?? string.Empty).Trim();
        bool isCustomSql = req.SourceKind == SyncSourceKind.CustomSql;
        bool isHttpApi = req.SourceKind == SyncSourceKind.HttpApi;
        string? normalizedQuerySql = isCustomSql && !string.IsNullOrWhiteSpace(req.SourceQuerySql)
            ? CustomQuerySqlGuard.ValidateReadOnlyQuery(req.SourceQuerySql)
            : null;
        string sourceTable = isCustomSql
            ? (string.IsNullOrWhiteSpace(req.SourceTable) ? $"[SQL] {targetTable}" : req.SourceTable.Trim())
            : isHttpApi
                ? (string.IsNullOrWhiteSpace(req.SourceTable) ? $"[API] {targetTable}" : req.SourceTable.Trim())
                : (req.SourceTable ?? string.Empty).Trim();
        string? sourceSchema = (isCustomSql || isHttpApi) ? null : TrimOrNull(req.SourceSchema);
        string? targetSchema = TrimOrNull(req.TargetSchema);
        string? watermarkColumn = TrimOrNull(req.WatermarkColumn);

        SyncTableTask? matchedExisting = null;
        if (allowPreserveExistingId && req.Id is { } explicitId && explicitId != Guid.Empty && existingById is not null)
        {
            existingById.TryGetValue(explicitId, out matchedExisting);
        }

        if (allowPreserveExistingId && matchedExisting is null && existingTasks is not null)
        {
            // 兜底匹配必须同时核对 SourceKind、SourceSchema 与 TargetSchema，避免同表名跨模式或跨 Schema 串用其他任务的历史水位线。
            matchedExisting = existingTasks.FirstOrDefault(t =>
                t.SourceKind == req.SourceKind &&
                t.SourceDataSourceId == req.SourceDataSourceId &&
                t.TargetDataSourceId == req.TargetDataSourceId &&
                string.Equals(TrimOrNull(t.SourceSchema), sourceSchema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.SourceTable, sourceTable, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(TrimOrNull(t.TargetSchema), targetSchema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.TargetTable, targetTable, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(TrimOrNull(t.WatermarkColumn), watermarkColumn, StringComparison.OrdinalIgnoreCase));
        }

        // 保留既有增量水位线原因：前端更新作业 Cron 或批次大小时通常不会携带实时变化的 LastWatermarkValue；
        // 仅当未请求重置且 WatermarkColumn 未变更时继承既有水位线，防止修改水位线列后继承旧列值导致类型或窗口错乱。
        bool sameWatermarkColumn = matchedExisting is not null &&
            string.Equals(TrimOrNull(matchedExisting.WatermarkColumn), watermarkColumn, StringComparison.OrdinalIgnoreCase);

        string? effectiveWatermark = req.ResetWatermark
            ? null
            : !string.IsNullOrWhiteSpace(req.LastWatermarkValue)
                ? req.LastWatermarkValue.Trim()
                : sameWatermarkColumn
                    ? matchedExisting!.LastWatermarkValue
                    : null;

        // 安全主键生成原因：新建作业强制忽略客户端传入 Task.Id，更新作业仅复用属于本作业的已匹配 Task.Id，
        // 杜绝重复 Task.Id 或跨作业 Task.Id 触发 EF Core 追踪异常或主键冲突。
        Guid effectiveId = allowPreserveExistingId && matchedExisting is not null
            ? matchedExisting.Id
            : Guid.NewGuid();

        return new SyncTableTask
        {
            Id = effectiveId,
            SyncJobId = jobId,
            Title = TrimOrNull(req.Title) ?? (defaultTaskOrder.HasValue ? $"State {defaultTaskOrder.Value}" : null),
            Description = TrimOrNull(req.Description),
            ExecutionStage = req.ExecutionStage,
            IsEnabled = req.IsEnabled,
            SourceDataSourceId = req.SourceDataSourceId,
            SourceKind = req.SourceKind,
            SourceQuerySql = normalizedQuerySql,
            SourceApiConfig = isHttpApi ? req.SourceApiConfig : null,
            SourceSchema = sourceSchema,
            SourceTable = sourceTable,
            ParameterizedFilterSql = TrimOrNull(req.ParameterizedFilterSql),
            TargetDataSourceId = req.TargetDataSourceId,
            TargetSchema = targetSchema,
            TargetTable = targetTable,
            SyncMode = req.SyncMode,
            SchemaSyncPolicy = req.SchemaSyncPolicy,
            BatchSize = req.BatchSize,
            MaxBatchBytes = req.MaxBatchBytes,
            WatermarkColumn = watermarkColumn,
            LastWatermarkValue = effectiveWatermark,
            LogicalKeyColumns = req.LogicalKeyColumns?
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList() ?? [],
            ColumnMappings = req.ColumnMappings?
                .Where(m => m is not null)
                .ToList() ?? [],
            OracleEmptyStringPolicy = req.OracleEmptyStringPolicy,
            HighPrecisionNumericPolicy = req.HighPrecisionNumericPolicy
        };
    }

    /// <summary>
    /// 将 <see cref="SyncJob"/> 转换为列表摘要响应（附带去重排序后的源/目标数据源轻量引用）。
    /// </summary>
    public static SyncJobSummaryResponse ToSummaryResponse(
        SyncJob job,
        SyncRun? latestRun,
        bool isRunning,
        DateTime nowUtc,
        OwnerDisplayInfo? ownerInfo = null,
        ResourceAccessLevel effectiveAccess = ResourceAccessLevel.Admin,
        IReadOnlyDictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new SyncJobSummaryResponse
        {
            Id = job.Id,
            Name = job.Name,
            Description = job.Description,
            EnvironmentKey = job.EnvironmentKey,
            IsEnabled = job.IsEnabled,
            CronExpression = job.CronExpression,
            TimeZoneId = job.TimeZoneId,
            MaxParallelTables = job.MaxParallelTables,
            MaxRetryAttempts = job.MaxRetryAttempts,
            ContinueOnStageFailure = job.ContinueOnStageFailure,
            TaskCount = job.Tasks.Count,
            IsRunning = isRunning,
            NextRunAtUtc = job.IsEnabled
                ? CronScheduleParser.GetNextOccurrenceUtc(job.CronExpression, job.TimeZoneId, nowUtc)
                : null,
            LastRunId = latestRun?.Id,
            LastRunStatus = latestRun?.Status,
            LastRunAtUtc = latestRun?.CreatedAtUtc,
            OwnerUserId = job.OwnerUserId,
            OwnerUsername = ownerInfo?.Username,
            OwnerDisplayName = ownerInfo?.DisplayName,
            EffectiveAccess = effectiveAccess,
            SourceDataSources = BuildDistinctDataSourceRefs(job.Tasks.Select(t => t.SourceDataSourceId), dataSourceRefs),
            TargetDataSources = BuildDistinctDataSourceRefs(job.Tasks.Select(t => t.TargetDataSourceId), dataSourceRefs),
            TaskSummaries = BuildTaskSummaries(job.Tasks, dataSourceRefs),
            CreatedAtUtc = job.CreatedAtUtc,
            UpdatedAtUtc = job.UpdatedAtUtc
        };
    }

    /// <summary>
    /// 将 <see cref="SyncJob"/> 转换为包含子表任务明细与数据源只读快照的完整详情响应。
    /// </summary>
    public static SyncJobDetailResponse ToDetailResponse(
        SyncJob job,
        SyncRun? latestRun,
        bool isRunning,
        DateTime nowUtc,
        OwnerDisplayInfo? ownerInfo = null,
        ResourceAccessLevel effectiveAccess = ResourceAccessLevel.Admin,
        IReadOnlyDictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new SyncJobDetailResponse
        {
            Id = job.Id,
            Name = job.Name,
            Description = job.Description,
            EnvironmentKey = job.EnvironmentKey,
            IsEnabled = job.IsEnabled,
            CronExpression = job.CronExpression,
            TimeZoneId = job.TimeZoneId,
            MaxParallelTables = job.MaxParallelTables,
            MaxRetryAttempts = job.MaxRetryAttempts,
            ContinueOnStageFailure = job.ContinueOnStageFailure,
            TaskCount = job.Tasks.Count,
            IsRunning = isRunning,
            NextRunAtUtc = job.IsEnabled
                ? CronScheduleParser.GetNextOccurrenceUtc(job.CronExpression, job.TimeZoneId, nowUtc)
                : null,
            LastRunId = latestRun?.Id,
            LastRunStatus = latestRun?.Status,
            LastRunAtUtc = latestRun?.CreatedAtUtc,
            OwnerUserId = job.OwnerUserId,
            OwnerUsername = ownerInfo?.Username,
            OwnerDisplayName = ownerInfo?.DisplayName,
            EffectiveAccess = effectiveAccess,
            SourceDataSources = BuildDistinctDataSourceRefs(job.Tasks.Select(t => t.SourceDataSourceId), dataSourceRefs),
            TargetDataSources = BuildDistinctDataSourceRefs(job.Tasks.Select(t => t.TargetDataSourceId), dataSourceRefs),
            CreatedAtUtc = job.CreatedAtUtc,
            UpdatedAtUtc = job.UpdatedAtUtc,
            Tasks = job.Tasks
                .OrderBy(t => t.ExecutionStage)
                .ThenBy(t => t.SourceTable, StringComparer.OrdinalIgnoreCase)
                .Select(t => ToTaskResponse(t, dataSourceRefs))
                .ToList()
        };
    }

    /// <summary>
    /// 将单表同步任务实体转换为内联源/目标数据源快照的只读响应视图。
    /// </summary>
    public static SyncTableTaskResponse ToTaskResponse(
        SyncTableTask task,
        IReadOnlyDictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        JobDataSourceRefResponse? src = null;
        JobDataSourceRefResponse? dst = null;
        dataSourceRefs?.TryGetValue(task.SourceDataSourceId, out src);
        dataSourceRefs?.TryGetValue(task.TargetDataSourceId, out dst);

        return new SyncTableTaskResponse
        {
            Id = task.Id,
            SyncJobId = task.SyncJobId,
            Title = task.Title,
            Description = task.Description,
            ExecutionStage = task.ExecutionStage,
            IsEnabled = task.IsEnabled,
            SourceDataSourceId = task.SourceDataSourceId,
            SourceDataSourceName = src?.Name,
            SourceEngine = src?.Engine,
            SourceKind = task.SourceKind,
            SourceQuerySql = task.SourceQuerySql,
            SourceApiConfig = task.SourceApiConfig,
            SourceSchema = task.SourceSchema,
            SourceTable = task.SourceTable,
            ParameterizedFilterSql = task.ParameterizedFilterSql,
            TargetDataSourceId = task.TargetDataSourceId,
            TargetDataSourceName = dst?.Name,
            TargetEngine = dst?.Engine,
            TargetSchema = task.TargetSchema,
            TargetTable = task.TargetTable,
            SyncMode = task.SyncMode,
            SchemaSyncPolicy = task.SchemaSyncPolicy,
            BatchSize = task.BatchSize,
            MaxBatchBytes = task.MaxBatchBytes,
            WatermarkColumn = task.WatermarkColumn,
            LastWatermarkValue = task.LastWatermarkValue,
            LogicalKeyColumns = task.LogicalKeyColumns,
            ColumnMappings = task.ColumnMappings,
            OracleEmptyStringPolicy = task.OracleEmptyStringPolicy,
            HighPrecisionNumericPolicy = task.HighPrecisionNumericPolicy
        };
    }

    /// <summary>
    /// 将 <see cref="SyncRun"/> 转换为列表摘要响应。
    /// </summary>
    public static SyncRunSummaryResponse ToSummaryResponse(SyncRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new SyncRunSummaryResponse
        {
            Id = run.Id,
            SyncJobId = run.SyncJobId,
            JobNameSnapshot = run.JobNameSnapshot,
            EnvironmentKey = run.EnvironmentKey,
            TriggerSource = run.TriggerSource,
            Status = run.Status,
            TotalTables = run.TotalTables,
            SucceededTables = run.SucceededTables,
            FailedTables = run.FailedTables,
            RowsRead = run.RowsRead,
            RowsWritten = run.RowsWritten,
            BatchesProcessed = run.BatchesProcessed,
            CreatedAtUtc = run.CreatedAtUtc,
            StartedAtUtc = run.StartedAtUtc,
            FinishedAtUtc = run.FinishedAtUtc,
            LastHeartbeatUtc = run.LastHeartbeatUtc,
            ErrorSummary = run.ErrorSummary
        };
    }

    /// <summary>
    /// 将 <see cref="SyncRun"/> 转换为含子表运行日志明细的完整详情响应。
    /// </summary>
    public static SyncRunDetailResponse ToDetailResponse(SyncRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new SyncRunDetailResponse
        {
            Id = run.Id,
            SyncJobId = run.SyncJobId,
            JobNameSnapshot = run.JobNameSnapshot,
            EnvironmentKey = run.EnvironmentKey,
            TriggerSource = run.TriggerSource,
            Status = run.Status,
            TotalTables = run.TotalTables,
            SucceededTables = run.SucceededTables,
            FailedTables = run.FailedTables,
            RowsRead = run.RowsRead,
            RowsWritten = run.RowsWritten,
            BatchesProcessed = run.BatchesProcessed,
            CreatedAtUtc = run.CreatedAtUtc,
            StartedAtUtc = run.StartedAtUtc,
            FinishedAtUtc = run.FinishedAtUtc,
            LastHeartbeatUtc = run.LastHeartbeatUtc,
            ErrorSummary = run.ErrorSummary,
            DiagnosticExcerpt = run.DiagnosticExcerpt,
            TableLogs = run.TableLogs
                .OrderBy(l => l.ExecutionStage)
                .ThenBy(l => l.SourceTable, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    /// <summary>
    /// 将 <see cref="UserAccount"/> 转换为严格脱敏的用户响应 DTO（按当前 UTC 实时计算锁定态，绝不暴露密码哈希或失败计数）。
    /// </summary>
    public static AuthUserResponse ToResponse(UserAccount entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        DateTime nowUtc = DateTime.UtcNow;
        bool isLockedOut = entity.LockoutEndUtc is { } lockoutEnd && lockoutEnd > nowUtc;

        return new AuthUserResponse
        {
            Id = entity.Id,
            Username = entity.Username,
            DisplayName = entity.DisplayName,
            Role = entity.Role,
            IsEnabled = entity.IsEnabled,
            MustChangePassword = entity.MustChangePassword,
            IsLockedOut = isLockedOut,
            LockoutEndUtc = isLockedOut ? entity.LockoutEndUtc : null,
            CreatedAtUtc = entity.CreatedAtUtc,
            LastLoginAtUtc = entity.LastLoginAtUtc
        };
    }


    private static List<JobTaskSummaryResponse> BuildTaskSummaries(
        IReadOnlyList<SyncTableTask> tasks,
        IReadOnlyDictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs)
    {
        return tasks
            .OrderBy(t => t.ExecutionStage)
            .ThenBy(t => t.Title ?? t.SourceTable, StringComparer.OrdinalIgnoreCase)
            .Select((t, idx) =>
            {
                JobDataSourceRefResponse? srcRef = dataSourceRefs is not null && dataSourceRefs.TryGetValue(t.SourceDataSourceId, out var sr) ? sr : null;
                JobDataSourceRefResponse? tgtRef = dataSourceRefs is not null && dataSourceRefs.TryGetValue(t.TargetDataSourceId, out var tr) ? tr : null;
                return new JobTaskSummaryResponse
                {
                    Id = t.Id,
                    Title = string.IsNullOrWhiteSpace(t.Title) ? $"State {idx + 1}" : t.Title,
                    Description = t.Description,
                    ExecutionStage = t.ExecutionStage,
                    IsEnabled = t.IsEnabled,
                    SourceKind = t.SourceKind,
                    SourceEngine = srcRef?.Engine,
                    SourceDataSourceName = srcRef?.Name,
                    SourceSchema = t.SourceSchema,
                    SourceTable = t.SourceTable,
                    TargetEngine = tgtRef?.Engine,
                    TargetDataSourceName = tgtRef?.Name,
                    TargetSchema = t.TargetSchema,
                    TargetTable = t.TargetTable,
                    SyncMode = t.SyncMode,
                    BatchSize = t.BatchSize,
                    WatermarkColumn = t.WatermarkColumn
                };
            })
            .ToList();
    }

    private static List<JobDataSourceRefResponse> BuildDistinctDataSourceRefs(
        IEnumerable<Guid> dataSourceIds,
        IReadOnlyDictionary<Guid, JobDataSourceRefResponse>? dataSourceRefs)
    {
        if (dataSourceRefs is null || dataSourceRefs.Count == 0)
        {
            return [];
        }

        var result = new List<JobDataSourceRefResponse>();
        var seen = new HashSet<Guid>();
        foreach (Guid dsId in dataSourceIds)
        {
            if (seen.Add(dsId) && dataSourceRefs.TryGetValue(dsId, out JobDataSourceRefResponse? dsRef))
            {
                result.Add(dsRef);
            }
        }

        result.Sort(static (left, right) =>
        {
            int byName = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return byName != 0 ? byName : left.Id.CompareTo(right.Id);
        });
        return result;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
