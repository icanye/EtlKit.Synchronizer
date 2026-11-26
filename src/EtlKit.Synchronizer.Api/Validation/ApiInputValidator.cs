using System.Text.RegularExpressions;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Orchestration;

namespace EtlKit.Synchronizer.Api.Validation;

/// <summary>
/// API 边界显式请求校验器：执行环境变量命名、连接串白名单预检、Cron 表达式及过滤 SQL 安全检查。
/// </summary>
public static partial class ApiInputValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentKeyRegex();

    [GeneratedRegex(@"\$\{[A-Za-z_][A-Za-z0-9_]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPlaceholderTokenRegex();

    [GeneratedRegex(@"\b(DROP|DELETE|UPDATE|INSERT|ALTER|TRUNCATE|CREATE|EXEC|EXECUTE|MERGE|GRANT|REVOKE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenFilterSqlKeywordsRegex();

    /// <summary>
    /// 校验运行环境配置请求参数合法性。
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

        if (request.MaxParallelTables <= 0)
        {
            return "MaxParallelTables must be greater than zero.";
        }

        if (request.DefaultCommandTimeoutSeconds <= 0)
        {
            return "DefaultCommandTimeoutSeconds must be greater than zero.";
        }

        return null;
    }

    /// <summary>
    /// 校验数据源配置并在入库前通过 <see cref="IConnectionStringGuard"/> 预检扩展安全参数白名单与高危连接键拦截。
    /// </summary>
    /// <param name="profile">待持久化的领域数据源对象。</param>
    /// <param name="connectionGuard">连接串安全卫士。</param>
    /// <returns>校验失败错误描述；通过校验时返回 <see langword="null"/>。</returns>
    public static string? ValidateDataSourceProfile(DataSourceProfile profile, IConnectionStringGuard connectionGuard)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(connectionGuard);

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            return "DataSource name must not be empty.";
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
                    Doris = profile.Options.Doris
                }
            };

            _ = connectionGuard.BuildSafeConnectionString(previewContext);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 校验同步作业及子表任务的 Cron 语法、阶段编号、批次边界与 <c>ParameterizedFilterSql</c> 注入防线。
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

        if (request.MaxRetryAttempts is < 0 or > 10)
        {
            return "MaxRetryAttempts must be between 0 and 10.";
        }

        if (request.Tasks is null || request.Tasks.Count == 0)
        {
            return "At least one SyncTableTask is required in a SyncJob.";
        }

        foreach (UpsertSyncTableTaskRequest task in request.Tasks)
        {
            string? taskError = ValidateTableTask(task);
            if (taskError is not null)
            {
                return taskError;
            }
        }

        return null;
    }

    /// <summary>
    /// 校验可选的 <c>ParameterizedFilterSql</c> 过滤条件，严禁包含分号多语句、SQL 注释截断符及任何 DDL/DML 关键字。
    /// </summary>
    /// <param name="filterSql">用户配置的过滤 SQL 片段。</param>
    /// <returns>违规原因描述；安全时返回 <see langword="null"/>。</returns>
    public static string? ValidateFilterSql(string? filterSql)
    {
        if (string.IsNullOrWhiteSpace(filterSql))
        {
            return null;
        }

        if (filterSql.Contains(';', StringComparison.Ordinal) ||
            filterSql.Contains("--", StringComparison.Ordinal) ||
            filterSql.Contains("/*", StringComparison.Ordinal) ||
            filterSql.Contains("*/", StringComparison.Ordinal) ||
            filterSql.Contains('\0', StringComparison.Ordinal))
        {
            return "ParameterizedFilterSql must not contain semicolons, SQL comment sequences (-- or /* */), or null characters.";
        }

        if (ForbiddenFilterSqlKeywordsRegex().IsMatch(filterSql))
        {
            return "ParameterizedFilterSql must be a pure read-only predicate and cannot contain DDL/DML/EXEC keywords.";
        }

        return null;
    }

    private static string? ValidateTableTask(UpsertSyncTableTaskRequest task)
    {
        if (task.ExecutionStage <= 0)
        {
            return $"ExecutionStage must be >= 1 (configured: {task.ExecutionStage}).";
        }

        if (task.SourceDataSourceId == Guid.Empty || task.TargetDataSourceId == Guid.Empty)
        {
            return "Both SourceDataSourceId and TargetDataSourceId must be specified.";
        }

        if (string.IsNullOrWhiteSpace(task.SourceTable) || string.IsNullOrWhiteSpace(task.TargetTable))
        {
            return "Both SourceTable and TargetTable must not be empty.";
        }

        if (task.BatchSize <= 0)
        {
            return $"BatchSize must be positive for table '{task.SourceTable}'.";
        }

        if (task.MaxBatchBytes <= 0)
        {
            return $"MaxBatchBytes must be positive for table '{task.SourceTable}'.";
        }

        if (task.SyncMode == SyncMode.IncrementalAppend && string.IsNullOrWhiteSpace(task.WatermarkColumn))
        {
            return $"Table '{task.SourceTable}' uses IncrementalAppend mode and must specify a WatermarkColumn.";
        }

        return ValidateFilterSql(task.ParameterizedFilterSql);
    }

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
