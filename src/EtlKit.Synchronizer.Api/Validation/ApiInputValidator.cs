using System.Text.RegularExpressions;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Infrastructure.Orchestration;
using EtlKit.Synchronizer.Infrastructure.Security;

namespace EtlKit.Synchronizer.Api.Validation;

/// <summary>
/// API 边界显式请求校验器：执行环境变量命名、枚举合法性、驱动选项区间、连接串白名单预检、Cron 表达式及过滤 SQL 安全检查。
/// </summary>
public static partial class ApiInputValidator
{
    private const int MaxParallelTablesLimit = 64;

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentKeyRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableKeyRegex();

    [GeneratedRegex(@"\$\{[A-Za-z_][A-Za-z0-9_]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPlaceholderTokenRegex();

    /// <summary>
    /// 校验运行环境配置请求参数合法性（含变量键名规范、非空值及忽略大小写去重检查）。
    /// </summary>
    /// <param name="key">环境唯一标识 Key。</param>
    /// <param name="request">环境更新请求对象。</param>
    /// <returns>校验失败信息；合法时返回 <see langword="null"/>。</returns>
    public static string? ValidateEnvironment(string? key, UpsertEnvironmentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(key) || !EnvironmentKeyRegex().IsMatch(key.Trim()))
        {
            return "Environment key is required and must match [A-Za-z0-9_-]{1,64}.";
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "Environment name must not be empty.";
        }

        if (request.DefaultBatchSize <= 0)
        {
            return "DefaultBatchSize must be greater than zero.";
        }

        if (request.MaxParallelTables is <= 0 or > MaxParallelTablesLimit)
        {
            return $"MaxParallelTables must be between 1 and {MaxParallelTablesLimit}.";
        }

        if (request.DefaultCommandTimeoutSeconds is <= 0 or > 86400)
        {
            return "DefaultCommandTimeoutSeconds must be between 1 and 86400.";
        }

        if (request.Variables is not null)
        {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (varKey, varValue) in request.Variables)
            {
                if (string.IsNullOrWhiteSpace(varKey) || !EnvironmentVariableKeyRegex().IsMatch(varKey))
                {
                    return $"Environment variable key '{varKey}' is invalid and must match ^[A-Za-z_][A-Za-z0-9_]*$.";
                }

                if (!seenKeys.Add(varKey))
                {
                    return $"Environment variables contain case-insensitive duplicate key '{varKey}'.";
                }

                if (varValue is null)
                {
                    return $"Environment variable '{varKey}' value must not be null.";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 在映射为领域实体前预检数据源请求 DTO 的枚举值、端口与驱动子选项数值区间，防止静默默认值掩盖非法参数。
    /// </summary>
    /// <param name="request">数据源创建、更新或临时探查请求。</param>
    /// <param name="requireName">是否要求数据源名称非空（持久化 CRUD 为 <see langword="true"/>，临时探测可为 <see langword="false"/>）。</param>
    /// <returns>校验失败描述；合法时返回 <see langword="null"/>。</returns>
    public static string? ValidateDataSourceRequest(UpsertDataSourceRequest request, bool requireName = true)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (requireName && string.IsNullOrWhiteSpace(request.Name))
        {
            return "DataSource name must not be empty.";
        }

        if (!Enum.IsDefined(request.Engine))
        {
            return $"Invalid database engine value '{request.Engine}'.";
        }

        if (request.ShareScope.HasValue && !Enum.IsDefined(request.ShareScope.Value))
        {
            return $"Invalid data source share scope value '{request.ShareScope.Value}'.";
        }

        if (request.Port is < 0 or > 65535)
        {
            return "Port must be 0 (engine default) or between 1 and 65535.";
        }

        if (request.Options is not null)
        {
            string? optionsError = ValidateDriverOptionsDto(request.Options);
            if (optionsError is not null)
            {
                return optionsError;
            }
        }

        return null;
    }

    /// <summary>
    /// 校验数据源配置并在入库前通过 <see cref="IConnectionStringGuard"/> 预检扩展安全参数白名单与高危连接键拦截。
    /// </summary>
    /// <param name="profile">待持久化的领域数据源对象。</param>
    /// <param name="connectionGuard">连接串安全卫士。</param>
    /// <param name="requireName">是否要求数据源名称非空。</param>
    /// <returns>校验失败错误描述；通过校验时返回 <see langword="null"/>。</returns>
    public static string? ValidateDataSourceProfile(
        DataSourceProfile profile,
        IConnectionStringGuard connectionGuard,
        bool requireName = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(connectionGuard);

        if (requireName && string.IsNullOrWhiteSpace(profile.Name))
        {
            return "DataSource name must not be empty.";
        }

        if (!Enum.IsDefined(profile.Engine))
        {
            return $"Invalid database engine value '{profile.Engine}'.";
        }

        if (profile.Port < 0 || profile.Port > 65535)
        {
            return "Port must be 0 (engine default) or between 1 and 65535.";
        }

        try
        {
            // 保存模板时数据源字段允许包含 ${VAR_NAME} 占位符；此处将合法占位符替换为临时静态词元后交由 ConnectionStringGuard 预检，
            // 从而既允许保存参数化模板，又能在保存阶段立即拦截 Integrated Security、AttachDBFilename、Passfile 等高危选项或分号注入。
            var previewExtra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in profile.Options.ExtraSafeParameters)
            {
                previewExtra[k] = ReplacePlaceholdersForStaticCheck(v) ?? string.Empty;
            }

            var previewContext = new ResolvedConnectionContext
            {
                DataSourceId = profile.Id,
                DataSourceName = profile.Name,
                Engine = profile.Engine,
                EnvironmentKey = profile.EnvironmentKey ?? "Dev",
                Host = ReplacePlaceholdersForStaticCheck(profile.Host) ?? string.Empty,
                Port = profile.EffectivePort,
                DatabaseName = ReplacePlaceholdersForStaticCheck(profile.DatabaseName) ?? string.Empty,
                DefaultSchema = ReplacePlaceholdersForStaticCheck(profile.DefaultSchema),
                Username = ReplacePlaceholdersForStaticCheck(profile.Username) ?? string.Empty,
                DecryptedPassword = "static_validation_probe",
                Options = new DriverProfileOptions
                {
                    CommandTimeoutSeconds = profile.Options.CommandTimeoutSeconds,
                    ConnectTimeoutSeconds = profile.Options.ConnectTimeoutSeconds,
                    BatchSizeOverride = profile.Options.BatchSizeOverride,
                    UseSsl = profile.Options.UseSsl,
                    TrustServerCertificate = profile.Options.TrustServerCertificate,
                    TrustedForLocalInfile = profile.Options.TrustedForLocalInfile,
                    ExtraSafeParameters = previewExtra,
                    Doris = profile.Options.Doris,
                    HttpApi = new HttpApiDriverOptions
                    {
                        BaseUrl = ReplacePlaceholdersForStaticCheck(profile.Options.HttpApi.BaseUrl),
                        DefaultHeaders = profile.Options.HttpApi.DefaultHeaders,
                        DefaultQueryParameters = profile.Options.HttpApi.DefaultQueryParameters,
                        RequestTimeoutSeconds = profile.Options.HttpApi.RequestTimeoutSeconds,
                        FollowRedirects = profile.Options.HttpApi.FollowRedirects,
                        PreSyncAuth = profile.Options.HttpApi.PreSyncAuth
                    }
                }
            };

            _ = connectionGuard.BuildSafeConnectionString(previewContext);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 校验同步作业及子表任务的枚举合法性、Cron 语法、并发度、阶段目标冲突、批次边界与 <c>ParameterizedFilterSql</c> 注入防线。
    /// </summary>
    /// <param name="request">同步作业创建/更新请求。</param>
    /// <returns>校验失败错误描述；合法时返回 <see langword="null"/>。</returns>
    public static string? ValidateSyncJobRequest(UpsertSyncJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "Job name must not be empty.";
        }

        if (string.IsNullOrWhiteSpace(request.EnvironmentKey))
        {
            return "EnvironmentKey must not be empty.";
        }

        if (!string.IsNullOrWhiteSpace(request.CronExpression) &&
            !CronScheduleParser.TryParseCron(request.CronExpression, out _, out string? cronError))
        {
            return cronError;
        }

        if (!CronScheduleParser.TryResolveTimeZone(request.TimeZoneId, out _, out string? tzError))
        {
            return tzError;
        }

        if (request.MaxParallelTables.HasValue && request.MaxParallelTables.Value is <= 0 or > MaxParallelTablesLimit)
        {
            return $"MaxParallelTables must be between 1 and {MaxParallelTablesLimit}.";
        }

        if (request.MaxParallelTablesOverride.HasValue && request.MaxParallelTablesOverride.Value is <= 0 or > MaxParallelTablesLimit)
        {
            return $"MaxParallelTablesOverride must be between 1 and {MaxParallelTablesLimit}.";
        }

        if (request.MaxRetryAttempts is < 0 or > 10)
        {
            return "MaxRetryAttempts must be between 0 and 10.";
        }

        if (request.Tasks is null || request.Tasks.Count == 0)
        {
            return "At least one SyncTableTask is required in a SyncJob.";
        }

        var seenTaskIds = new HashSet<Guid>();
        var stageTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (UpsertSyncTableTaskRequest? task in request.Tasks)
        {
            if (task is null)
            {
                return "Tasks list must not contain null entries.";
            }

            if (task.Id is { } taskId && taskId != Guid.Empty && !seenTaskIds.Add(taskId))
            {
                return $"Duplicate SyncTableTask Id '{taskId}' is not allowed within the same SyncJob.";
            }

            string? taskError = ValidateTableTask(task);
            if (taskError is not null)
            {
                return taskError;
            }

            // 同阶段并发写入同一目标表会引发影子表互踩与锁争用，前置拦截。
            if (task.IsEnabled)
            {
                string targetKey = $"{task.ExecutionStage}|{task.TargetDataSourceId:N}|{task.TargetSchema?.Trim() ?? string.Empty}|{task.TargetTable.Trim()}";
                if (!stageTargets.Add(targetKey))
                {
                    return $"Duplicate target table '{task.TargetTable.Trim()}' found in ExecutionStage {task.ExecutionStage}.";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 校验表结构对比或应用请求的枚举、表名及列映射合法性。
    /// </summary>
    /// <param name="request">表结构计划或应用请求。</param>
    /// <returns>校验失败描述；合法时返回 <see langword="null"/>。</returns>
    public static string? ValidateSchemaPlanRequest(SchemaPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.SourceDataSourceId == Guid.Empty || request.TargetDataSourceId == Guid.Empty)
        {
            return "Both SourceDataSourceId and TargetDataSourceId must be specified.";
        }

        if (!Enum.IsDefined(request.SourceKind))
        {
            return $"Invalid SourceKind value '{request.SourceKind}'.";
        }

        if (string.IsNullOrWhiteSpace(request.TargetTable))
        {
            return "TargetTable is required.";
        }

        string sourceLabel;
        if (request.SourceKind == SyncSourceKind.HttpApi)
        {
            string? apiError = ValidateHttpApiSourceConfig(request.SourceApiConfig);
            if (apiError is not null)
            {
                return apiError;
            }

            sourceLabel = string.IsNullOrWhiteSpace(request.SourceTable)
                ? $"[API] {request.TargetTable.Trim()}"
                : request.SourceTable.Trim();
        }
        else if (request.SourceKind == SyncSourceKind.CustomSql)
        {
            if (!CustomQuerySqlGuard.TryValidateReadOnlyQuery(request.SourceQuerySql, out _, out string? sqlError))
            {
                return sqlError;
            }

            sourceLabel = string.IsNullOrWhiteSpace(request.SourceTable)
                ? $"[SQL] {request.TargetTable.Trim()}"
                : request.SourceTable.Trim();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.SourceTable))
            {
                return "SourceTable and TargetTable are required.";
            }

            sourceLabel = request.SourceTable.Trim();
        }

        string? enumError = ValidateSyncTaskEnums(
            request.SyncMode,
            request.SchemaSyncPolicy,
            request.OracleEmptyStringPolicy,
            request.HighPrecisionNumericPolicy);
        if (enumError is not null)
        {
            return enumError;
        }

        string? logicalKeyError = ValidateLogicalKeyColumns(request.LogicalKeyColumns, sourceLabel);
        if (logicalKeyError is not null)
        {
            return logicalKeyError;
        }

        return ValidateColumnMappings(request.ColumnMappings, sourceLabel);
    }

    /// <summary>
    /// 校验可选的 <c>ParameterizedFilterSql</c> 过滤条件，委托给与运行期共享的 <see cref="FilterSqlGuard"/>。
    /// </summary>
    /// <param name="filterSql">用户配置的过滤 SQL 片段。</param>
    /// <returns>违规原因描述；安全时返回 <see langword="null"/>。</returns>
    public static string? ValidateFilterSql(string? filterSql) =>
        FilterSqlGuard.Validate(filterSql);

    private static string? ValidateDriverOptionsDto(DriverProfileOptionsDto options)
    {
        if (options.CommandTimeoutSeconds.HasValue && options.CommandTimeoutSeconds.Value is <= 0 or > 86400)
        {
            return "CommandTimeoutSeconds must be between 1 and 86400.";
        }

        if (options.ConnectTimeoutSeconds is <= 0 or > 3600)
        {
            return "ConnectTimeoutSeconds must be between 1 and 3600.";
        }

        if (options.BatchSizeOverride.HasValue && options.BatchSizeOverride.Value is <= 0 or > 1_000_000)
        {
            return "BatchSizeOverride must be between 1 and 1000000.";
        }

        if (options.ExtraSafeParameters is not null)
        {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in options.ExtraSafeParameters)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    return "ExtraSafeParameters must not contain blank keys.";
                }

                if (key.Length > ConnectionStringGuard.MaxExtraParameterKeyLength)
                {
                    return $"ExtraSafeParameters key length ({key.Length}) exceeds the maximum allowed limit of {ConnectionStringGuard.MaxExtraParameterKeyLength} characters.";
                }

                if (!seenKeys.Add(key.Trim()))
                {
                    return $"ExtraSafeParameters contains case-insensitive duplicate key '{key}'.";
                }

                if (value is null)
                {
                    return $"ExtraSafeParameters value for '{key}' must not be null.";
                }
            }
        }

        if (options.Doris is not null)
        {
            DorisDriverOptionsDto doris = options.Doris;
            if (doris.FeHttpPort is <= 0 or > 65535)
            {
                return "Doris FeHttpPort must be between 1 and 65535.";
            }

            if (doris.BeHttpPort is <= 0 or > 65535)
            {
                return "Doris BeHttpPort must be between 1 and 65535.";
            }

            if (doris.StreamLoadTimeoutSeconds is <= 0 or > 86400)
            {
                return "Doris StreamLoadTimeoutSeconds must be between 1 and 86400.";
            }

            if (double.IsNaN(doris.MaxFilterRatio) || double.IsInfinity(doris.MaxFilterRatio) ||
                doris.MaxFilterRatio is < 0.0 or > 1.0)
            {
                return "Doris MaxFilterRatio must be between 0.0 and 1.0.";
            }

            if (doris.ProbeConnectTimeoutMilliseconds is < 100 or > 60000)
            {
                return "Doris ProbeConnectTimeoutMilliseconds must be between 100 and 60000.";
            }

            if (doris.BeHostMap is not null)
            {
                var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (beKey, beTarget) in doris.BeHostMap)
                {
                    if (string.IsNullOrWhiteSpace(beKey) || string.IsNullOrWhiteSpace(beTarget))
                    {
                        return "Doris BeHostMap must not contain blank keys or values.";
                    }

                    if (!seenHosts.Add(beKey.Trim()))
                    {
                        return $"Doris BeHostMap contains case-insensitive duplicate key '{beKey}'.";
                    }

                    try
                    {
                        string resolvedKey = ReplacePlaceholdersForStaticCheck(beKey) ?? string.Empty;
                        string resolvedTarget = ReplacePlaceholdersForStaticCheck(beTarget) ?? string.Empty;
                        if (ContainsUnsafeHostMapCharacters(resolvedKey) || ContainsUnsafeHostMapCharacters(resolvedTarget))
                        {
                            return $"Doris BeHostMap entry '{beKey}' -> '{beTarget}' contains disallowed whitespace, semicolon, or control characters.";
                        }
                    }
                    catch (InvalidOperationException ex)
                    {
                        return ex.Message;
                    }
                }
            }
        }

        return null;
    }

    private static string? ValidateTableTask(UpsertSyncTableTaskRequest task)
    {
        if (task.ExecutionStage <= 0)
        {
            return $"ExecutionStage must be >= 1 (configured: {task.ExecutionStage}).";
        }

        if (!string.IsNullOrWhiteSpace(task.Title) && task.Title.Trim().Length > 128)
        {
            return "Task Title must not exceed 128 characters.";
        }

        if (!string.IsNullOrWhiteSpace(task.Description) && task.Description.Trim().Length > 512)
        {
            return "Task Description must not exceed 512 characters.";
        }

        if (task.SourceDataSourceId == Guid.Empty || task.TargetDataSourceId == Guid.Empty)
        {
            return "Both SourceDataSourceId and TargetDataSourceId must be specified.";
        }

        if (!Enum.IsDefined(task.SourceKind))
        {
            return $"Invalid SourceKind value '{task.SourceKind}'.";
        }

        if (string.IsNullOrWhiteSpace(task.TargetTable))
        {
            return "TargetTable must not be empty.";
        }

        string sourceLabel;
        if (task.SourceKind == SyncSourceKind.HttpApi)
        {
            string? apiError = ValidateHttpApiSourceConfig(task.SourceApiConfig);
            if (apiError is not null)
            {
                return apiError;
            }

            sourceLabel = string.IsNullOrWhiteSpace(task.SourceTable)
                ? $"[API] {task.TargetTable.Trim()}"
                : task.SourceTable.Trim();
            if (sourceLabel.Length > 256)
            {
                return "SourceTable display alias must not exceed 256 characters.";
            }
        }
        else if (task.SourceKind == SyncSourceKind.CustomSql)
        {
            if (!CustomQuerySqlGuard.TryValidateReadOnlyQuery(task.SourceQuerySql, out _, out string? sqlError))
            {
                return sqlError;
            }

            sourceLabel = string.IsNullOrWhiteSpace(task.SourceTable)
                ? $"[SQL] {task.TargetTable.Trim()}"
                : task.SourceTable.Trim();
            if (sourceLabel.Length > 256)
            {
                return "SourceTable display alias must not exceed 256 characters.";
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(task.SourceTable))
            {
                return "Both SourceTable and TargetTable must not be empty.";
            }

            sourceLabel = task.SourceTable.Trim();
        }

        string? enumError = ValidateSyncTaskEnums(
            task.SyncMode,
            task.SchemaSyncPolicy,
            task.OracleEmptyStringPolicy,
            task.HighPrecisionNumericPolicy);
        if (enumError is not null)
        {
            return enumError;
        }

        if (task.BatchSize <= 0)
        {
            return $"BatchSize must be positive for table '{sourceLabel}'.";
        }

        if (task.MaxBatchBytes <= 0)
        {
            return $"MaxBatchBytes must be positive for table '{sourceLabel}'.";
        }

        if (task.SyncMode == SyncMode.IncrementalAppend && string.IsNullOrWhiteSpace(task.WatermarkColumn))
        {
            return $"Table '{sourceLabel}' uses IncrementalAppend mode and must specify a WatermarkColumn.";
        }

        string? logicalKeyError = ValidateLogicalKeyColumns(task.LogicalKeyColumns, sourceLabel);
        if (logicalKeyError is not null)
        {
            return logicalKeyError;
        }

        string? mappingError = ValidateColumnMappings(task.ColumnMappings, sourceLabel);
        if (mappingError is not null)
        {
            return mappingError;
        }

        return task.SourceKind == SyncSourceKind.HttpApi ? null : ValidateFilterSql(task.ParameterizedFilterSql);
    }


    /// <summary>
    /// 校验 HTTP/REST API 同步任务源配置（端点路径、方法、分页阈值与自定义 Header 合法性）。
    /// </summary>
    public static string? ValidateHttpApiSourceConfig(HttpApiSourceConfig? config)
    {
        if (config is null)
        {
            return "HttpApi 模式必须提供 SourceApiConfig 配置。";
        }

        if (string.IsNullOrWhiteSpace(config.EndpointPath))
        {
            return "SourceApiConfig.EndpointPath 不能为空。";
        }

        try
        {
            _ = HttpApiUrlGuard.ValidateHttpMethod(config.HttpMethod);
            foreach (var (hKey, hVal) in config.Headers)
            {
                HttpApiUrlGuard.ValidateHeader(hKey, hVal);
            }
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }

        HttpApiPaginationOptions paging = config.Pagination ?? new HttpApiPaginationOptions();
        if (!Enum.IsDefined(paging.Mode))
        {
            return $"Invalid HttpApi pagination mode '{paging.Mode}'.";
        }

        if (paging.PageSize is <= 0 or > 100_000)
        {
            return "Pagination.PageSize must be between 1 and 100000.";
        }

        if (paging.MaxPages is <= 0 or > 100_000)
        {
            return "Pagination.MaxPages must be between 1 and 100000.";
        }

        if (paging.RequestIntervalMs is < 0 or > 60_000)
        {
            return "Pagination.RequestIntervalMs must be between 0 and 60000.";
        }

        if (paging.Mode == HttpApiPaginationMode.Cursor && string.IsNullOrWhiteSpace(paging.NextCursorJsonPath))
        {
            return "Cursor 分页模式必须配置 Pagination.NextCursorJsonPath。";
        }

        if (paging.Mode == HttpApiPaginationMode.NextUrl && string.IsNullOrWhiteSpace(paging.NextUrlJsonPath))
        {
            return "NextUrl 分页模式必须配置 Pagination.NextUrlJsonPath。";
        }

        if (config.SchemaSampleSize is < 0 or > 200)
        {
            return "SourceApiConfig.SchemaSampleSize must be between 1 and 200.";
        }

        return null;
    }

    private static string? ValidateSyncTaskEnums(
        SyncMode syncMode,
        SchemaSyncPolicy schemaSyncPolicy,
        OracleEmptyStringPolicy oracleEmptyStringPolicy,
        HighPrecisionNumericPolicy highPrecisionNumericPolicy)
    {
        if (!Enum.IsDefined(syncMode))
        {
            return $"Invalid SyncMode value '{syncMode}'.";
        }

        if (!Enum.IsDefined(schemaSyncPolicy))
        {
            return $"Invalid SchemaSyncPolicy value '{schemaSyncPolicy}'.";
        }

        if (!Enum.IsDefined(oracleEmptyStringPolicy))
        {
            return $"Invalid OracleEmptyStringPolicy value '{oracleEmptyStringPolicy}'.";
        }

        if (!Enum.IsDefined(highPrecisionNumericPolicy))
        {
            return $"Invalid HighPrecisionNumericPolicy value '{highPrecisionNumericPolicy}'.";
        }

        return null;
    }

    private static string? ValidateLogicalKeyColumns(IReadOnlyList<string>? logicalKeyColumns, string sourceTable)
    {
        if (logicalKeyColumns is null)
        {
            return null;
        }

        foreach (string? col in logicalKeyColumns)
        {
            if (string.IsNullOrWhiteSpace(col))
            {
                return $"LogicalKeyColumns for table '{sourceTable}' must not contain null or blank column names.";
            }
        }

        return null;
    }

    private static string? ValidateColumnMappings(IReadOnlyList<ColumnMapping>? mappings, string sourceTable)
    {
        if (mappings is null || mappings.Count == 0)
        {
            return null;
        }

        int includedCount = 0;
        var targetColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ColumnMapping? mapping in mappings)
        {
            if (mapping is null)
            {
                return $"ColumnMappings for table '{sourceTable}' must not contain null entries.";
            }

            if (string.IsNullOrWhiteSpace(mapping.SourceColumn))
            {
                return $"ColumnMappings for table '{sourceTable}' contains an entry with empty SourceColumn.";
            }

            if (mapping.TargetTypeOverride.HasValue && !Enum.IsDefined(mapping.TargetTypeOverride.Value))
            {
                return $"Invalid TargetTypeOverride value '{mapping.TargetTypeOverride.Value}' on column '{mapping.SourceColumn}'.";
            }

            if (mapping.IsIncluded)
            {
                includedCount++;
                if (string.IsNullOrWhiteSpace(mapping.TargetColumn))
                {
                    return $"Included column mapping '{mapping.SourceColumn}' for table '{sourceTable}' must specify a non-empty TargetColumn.";
                }

                if (!targetColumns.Add(mapping.TargetColumn.Trim()))
                {
                    return $"Duplicate TargetColumn '{mapping.TargetColumn.Trim()}' in ColumnMappings for table '{sourceTable}'.";
                }
            }
        }

        if (includedCount == 0)
        {
            return $"ColumnMappings for table '{sourceTable}' must include at least one column.";
        }

        return null;
    }

    private static bool ContainsUnsafeHostMapCharacters(string value) =>
        value.Any(c => char.IsWhiteSpace(c) || c is ';' or '\0' or '\r' or '\n');

    private static string? ReplacePlaceholdersForStaticCheck(string? input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("${", StringComparison.Ordinal))
        {
            return input;
        }

        string replaced = ValidPlaceholderTokenRegex().Replace(input, "env_value");
        if (replaced.Contains("${", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Malformed environment placeholder in '{input}'.");
        }

        return replaced;
    }
}
