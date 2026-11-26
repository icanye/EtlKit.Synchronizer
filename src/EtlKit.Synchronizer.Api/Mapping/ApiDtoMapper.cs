using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Orchestration;

namespace EtlKit.Synchronizer.Api.Mapping;

/// <summary>
/// 显式无反射的领域模型与 OpenAPI DTO 转换器，集中落实施加密码脱敏、保留既有密文与水位线保护逻辑。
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
    public static DataSourceResponse ToResponse(DataSourceProfile entity, ICredentialProtector protector)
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

        target.Name = request.Name.Trim();
        target.Engine = request.Engine;
        target.Host = request.Host.Trim();
        target.Port = request.Port;
        target.DatabaseName = request.DatabaseName.Trim();
        target.DefaultSchema = string.IsNullOrWhiteSpace(request.DefaultSchema) ? null : request.DefaultSchema.Trim();
        target.Username = request.Username.Trim();
        target.EnvironmentKey = string.IsNullOrWhiteSpace(request.EnvironmentKey) ? null : request.EnvironmentKey.Trim();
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
        IReadOnlyList<SyncTableTask>? existingTasks = null)
    {
        ArgumentNullException.ThrowIfNull(req);

        SyncTableTask? matchedExisting = null;
        if (req.Id is { } explicitId && explicitId != Guid.Empty && existingById is not null)
        {
            existingById.TryGetValue(explicitId, out matchedExisting);
        }

        matchedExisting ??= existingTasks?.FirstOrDefault(t =>
            t.SourceDataSourceId == req.SourceDataSourceId &&
            t.TargetDataSourceId == req.TargetDataSourceId &&
            string.Equals(t.SourceTable, req.SourceTable.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.TargetTable, req.TargetTable.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.WatermarkColumn, req.WatermarkColumn?.Trim(), StringComparison.OrdinalIgnoreCase));

        // 保留既有增量水位线原因：前端更新作业 Cron 或批次大小时通常不会携带实时变化的 LastWatermarkValue；
        // 除非用户显式传入 ResetWatermark = true 或新起始值，否则继承数据库当前最新水位线防止增量数据重复回灌。
        string? effectiveWatermark = req.ResetWatermark
            ? null
            : !string.IsNullOrWhiteSpace(req.LastWatermarkValue)
                ? req.LastWatermarkValue.Trim()
                : matchedExisting?.LastWatermarkValue;

        return new SyncTableTask
        {
            Id = matchedExisting?.Id ?? (req.Id is { } id && id != Guid.Empty ? id : Guid.NewGuid()),
            SyncJobId = jobId,
            ExecutionStage = req.ExecutionStage,
            IsEnabled = req.IsEnabled,
            SourceDataSourceId = req.SourceDataSourceId,
            SourceSchema = TrimOrNull(req.SourceSchema),
            SourceTable = req.SourceTable.Trim(),
            ParameterizedFilterSql = TrimOrNull(req.ParameterizedFilterSql),
            TargetDataSourceId = req.TargetDataSourceId,
            TargetSchema = TrimOrNull(req.TargetSchema),
            TargetTable = req.TargetTable.Trim(),
            SyncMode = req.SyncMode,
            SchemaSyncPolicy = req.SchemaSyncPolicy,
            BatchSize = req.BatchSize,
            MaxBatchBytes = req.MaxBatchBytes,
            WatermarkColumn = TrimOrNull(req.WatermarkColumn),
            LastWatermarkValue = effectiveWatermark,
            LogicalKeyColumns = req.LogicalKeyColumns?.Select(c => c.Trim()).Where(c => c.Length > 0).ToList() ?? [],
            ColumnMappings = req.ColumnMappings ?? [],
            OracleEmptyStringPolicy = req.OracleEmptyStringPolicy,
            HighPrecisionNumericPolicy = req.HighPrecisionNumericPolicy
        };
    }

    /// <summary>
    /// 将 <see cref="SyncJob"/> 转换为列表摘要响应。
    /// </summary>
    public static SyncJobSummaryResponse ToSummaryResponse(
        SyncJob job,
        SyncRun? latestRun,
        bool isRunning,
        DateTime nowUtc)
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
            CreatedAtUtc = job.CreatedAtUtc,
            UpdatedAtUtc = job.UpdatedAtUtc
        };
    }

    /// <summary>
    /// 将 <see cref="SyncJob"/> 转换为包含子表任务明细的完整详情响应。
    /// </summary>
    public static SyncJobDetailResponse ToDetailResponse(
        SyncJob job,
        SyncRun? latestRun,
        bool isRunning,
        DateTime nowUtc)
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
            CreatedAtUtc = job.CreatedAtUtc,
            UpdatedAtUtc = job.UpdatedAtUtc,
            Tasks = job.Tasks
                .OrderBy(t => t.ExecutionStage)
                .ThenBy(t => t.SourceTable, StringComparer.OrdinalIgnoreCase)
                .ToList()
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

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
