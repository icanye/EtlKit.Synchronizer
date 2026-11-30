using System.Data.Common;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.HttpApi;
using EtlKit.Synchronizer.Engine.Pipeline;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace EtlKit.Synchronizer.Engine.Schema;

/// <summary>
/// 跨数据库表结构同步协调器：负责对比源表与目标表结构元数据，生成同构无损建表、异构 <c>5x5</c> 映射建表或非破坏性增量 <c>ALTER TABLE</c> 计划，
/// 并严格拦截删列、类型缩窄、主键不一致等破坏性变更。
/// </summary>
public sealed class SchemaSynchronizer : ISchemaSynchronizer
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<SchemaSynchronizer> _logger;
    private readonly RowNormalizer _rowNormalizer = new();

    /// <summary>
    /// 初始化 <see cref="SchemaSynchronizer"/> 实例。
    /// </summary>
    /// <param name="serviceProvider">用于按 <see cref="DbEngine"/> 解析键控 <see cref="IDbDialectSchemaProvider"/> 的服务提供程序。</param>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public SchemaSynchronizer(
        IServiceProvider serviceProvider,
        IConnectionStringGuard connectionStringGuard,
        ILogger<SchemaSynchronizer> logger)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _serviceProvider = serviceProvider;
        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>
    /// 在不修改目标数据库的前提下探查源端与目标端表结构，生成可预览的 <see cref="SchemaSyncPlan"/>。
    /// </summary>
    /// <param name="source">源库安全连接上下文。</param>
    /// <param name="target">目标库安全连接上下文。</param>
    /// <param name="task">表级同步任务配置。</param>
    /// <param name="preloadedSourceSchema">可选的已预加载源表结构（避免重复查询系统目录）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>包含可执行安全 DDL、阻断性差异及告警信息的表结构同步计划。</returns>
    public async Task<SchemaSyncPlan> BuildSyncPlanAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema? preloadedSourceSchema = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(task);

        var sourceDialect = _serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(source.Engine);
        var targetDialect = _serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(target.Engine);

        string? sourceSchemaName = string.IsNullOrWhiteSpace(task.SourceSchema) ? source.DefaultSchema : task.SourceSchema;
        string? targetSchemaName = ResolveEffectiveTargetSchemaName(target, task.TargetSchema);

        TableSchema sourceSchema;
        if (preloadedSourceSchema is not null)
        {
            sourceSchema = preloadedSourceSchema;
        }
        else if (task.SourceKind == SyncSourceKind.HttpApi)
        {
            if (sourceDialect is not HttpApiSchemaProvider apiSchemaProvider)
            {
                throw new InvalidOperationException($"源数据源 '{source.DataSourceName}' 引擎为 '{source.Engine}'，不支持 HttpApi 同步模式。");
            }

            HttpApiSourceConfig apiConfig = task.SourceApiConfig
                ?? throw new InvalidOperationException($"任务 '{task.TargetTable}' 为 HttpApi 模式，但缺少 SourceApiConfig 配置。");

            ApiSchemaProbeResult probe = await apiSchemaProvider
                .InspectApiSchemaAsync(source, apiConfig, task.TargetTable, task.LastWatermarkValue, ct)
                .ConfigureAwait(false);
            sourceSchema = probe.Schema;
        }
        else if (task.SourceKind == SyncSourceKind.CustomSql)
        {
            string validatedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(task.SourceQuerySql);
            sourceSchema = await sourceDialect
                .InspectQuerySchemaAsync(source, validatedSql, task.TargetTable, ct)
                .ConfigureAwait(false);
        }
        else
        {
            sourceSchema = await sourceDialect
                .InspectTableSchemaAsync(source, sourceSchemaName, task.SourceTable, ct)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"源表 '{sourceDialect.FormatTableName(sourceSchemaName, task.SourceTable)}' 不存在，无法制定结构同步计划。");
        }

        var desiredTargetSchema = _rowNormalizer.ProjectTargetSchema(sourceSchema, task, target.Engine, targetSchemaName);
        var existingTargetSchema = await targetDialect
            .InspectTableSchemaAsync(target, targetSchemaName, task.TargetTable, ct)
            .ConfigureAwait(false);

        var plan = new SchemaSyncPlan
        {
            SourceEngine = source.Engine,
            TargetEngine = target.Engine,
            TargetSchema = targetSchemaName,
            TargetTable = task.TargetTable,
            TargetTableExists = existingTargetSchema is not null,
            Policy = task.SchemaSyncPolicy,
            EffectiveTargetSchema = desiredTargetSchema
        };

        AppendAdvisoryWarnings(sourceSchema, desiredTargetSchema, existingTargetSchema, task, plan);

        if (existingTargetSchema is null)
        {
            await PlanMissingTargetTableAsync(
                source,
                target,
                task,
                sourceSchema,
                desiredTargetSchema,
                sourceDialect,
                targetDialect,
                plan,
                ct).ConfigureAwait(false);

            return plan;
        }

        PlanExistingTargetTableDiffs(task, sourceSchema, desiredTargetSchema, existingTargetSchema, targetDialect, plan);
        return plan;
    }

    /// <summary>
    /// 评估目标表结构同步计划；若存在阻断性差异则立即抛出异常熔断，否则在目标库上按序执行所有允许的安全 DDL 语句。
    /// </summary>
    /// <param name="source">源库安全连接上下文。</param>
    /// <param name="target">目标库安全连接上下文。</param>
    /// <param name="task">表级同步任务配置。</param>
    /// <param name="preloadedSourceSchema">可选的已预加载源表结构。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>已执行完毕的 <see cref="SchemaSyncPlan"/>。</returns>
    public async Task<SchemaSyncPlan> EnsureTargetSchemaAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema? preloadedSourceSchema = null,
        CancellationToken ct = default)
    {
        var plan = await BuildSyncPlanAsync(source, target, task, preloadedSourceSchema, ct).ConfigureAwait(false);
        if (!plan.CanProceed)
        {
            string reasons = string.Join("; ", plan.BlockingDiffs.Select(d => $"[{d.DiffType}] {d.Description}"));
            throw new InvalidOperationException(
                $"目标表 '{plan.TargetTable}' 存在阻断性结构差异或受策略 '{plan.Policy}' 限制而无法自动变更：{reasons}");
        }

        var statements = plan.ExecutableSqlStatements;
        if (statements.Count == 0)
        {
            return plan;
        }

        string safeConnStr = _connectionStringGuard.BuildSafeConnectionString(target);
        await using var conn = CreateEngineConnection(target.Engine, safeConnStr);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        foreach (string sql in statements)
        {
            _logger.LogInformation(
                "正在目标库 [{Engine}:{TargetTable}] 执行安全结构演进 DDL: {Sql}",
                target.Engine,
                plan.TargetTable,
                sql);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = target.EffectiveCommandTimeoutSeconds;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // 若刚刚在目标端新建或演进了表结构，重新探查一次真实物理元数据（确保后续 SqlBulkCopy 等拿到目标数据库精确列名与原生类型）
        var targetDialect = _serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(target.Engine);
        var refreshed = await targetDialect
            .InspectTableSchemaAsync(target, plan.TargetSchema, plan.TargetTable, ct)
            .ConfigureAwait(false);
        if (refreshed is not null)
        {
            plan.EffectiveTargetSchema = MergeEffectiveSchemaWithTargetCasing(plan.EffectiveTargetSchema, refreshed);
        }

        return plan;
    }

    private static async Task PlanMissingTargetTableAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema sourceSchema,
        TableSchema desiredTargetSchema,
        IDbDialectSchemaProvider sourceDialect,
        IDbDialectSchemaProvider targetDialect,
        SchemaSyncPlan plan,
        CancellationToken ct)
    {
        // 当目标表包含自增主键（尤其是 Doris 必须在 CREATE TABLE 阶段写入 AUTO_INCREMENT(max + 1) 初始种子）时，预先查询源表当前最大自增值
        long? autoIncrementSeed = null;
        if (task.SourceKind == SyncSourceKind.Table &&
            sourceSchema.AutoIncrementColumn is { } srcAutoCol &&
            desiredTargetSchema.AutoIncrementColumn is not null)
        {
            long? maxId = await sourceDialect.GetMaxAutoIncrementValueAsync(
                source,
                sourceSchema.SchemaName,
                sourceSchema.TableName,
                srcAutoCol.Name,
                ct).ConfigureAwait(false);

            if (maxId.HasValue)
            {
                autoIncrementSeed = Math.Max(1L, checked(maxId.Value + 1L));
            }
        }

        // 自定义 SQL 结果集不存在物理源表，即使源库与目标库同属一种引擎也严禁调用 SHOW CREATE TABLE / DBMS_METADATA.GET_DDL，
        // 必须始终基于推断后的标准中间列结构走 GenerateHeterogeneousCreateTableDdlAsync 生成目标建表 DDL。
        bool useHomogeneousClone = task.SourceKind == SyncSourceKind.Table &&
                                   source.Engine == target.Engine &&
                                   !HasCustomColumnProjection(task) &&
                                   (sourceSchema.HasPrimaryKey || task.LogicalKeyColumns.Count == 0);

        string createDdl = useHomogeneousClone
            ? await targetDialect.GenerateHomogeneousCreateTableDdlAsync(
                source,
                target,
                sourceSchema,
                plan.TargetSchema,
                plan.TargetTable,
                autoIncrementSeed,
                ct).ConfigureAwait(false)
            : await targetDialect.GenerateHeterogeneousCreateTableDdlAsync(
                target,
                desiredTargetSchema,
                task.OracleEmptyStringPolicy,
                autoIncrementSeed,
                ct).ConfigureAwait(false);

        var createItem = new SchemaDiffItem
        {
            DiffType = SchemaDiffType.CreateTable,
            ColumnName = null,
            IsDestructive = false,
            Description = $"创建目标表 '{targetDialect.FormatTableName(plan.TargetSchema, plan.TargetTable)}'。",
            SqlStatement = createDdl
        };

        if (task.SchemaSyncPolicy == SchemaSyncPolicy.RequireExisting)
        {
            createItem.Description += "（当前策略为 RequireExisting，禁止自动建表）";
            plan.BlockingDiffs.Add(createItem);
        }
        else
        {
            plan.SafeActions.Add(createItem);
        }
    }

    private static void PlanExistingTargetTableDiffs(
        SyncTableTask task,
        TableSchema sourceSchema,
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema,
        IDbDialectSchemaProvider targetDialect,
        SchemaSyncPlan plan)
    {
        // 当源表无物理主键、用户通过 LogicalKeyColumns 执行 Upsert 且既有目标表同样无物理主键时，
        // ProjectTargetSchema 为自动建表提升的逻辑主键标记不应触发既有表的 PrimaryKeyMismatch 熔断。
        TableSchema diffDesiredSchema = !sourceSchema.HasPrimaryKey &&
                                        task.LogicalKeyColumns.Count > 0 &&
                                        !existingTargetSchema.HasPrimaryKey
            ? StripSyntheticPrimaryKeyFlags(desiredTargetSchema)
            : desiredTargetSchema;

        var diffs = targetDialect.GenerateAdditiveAlterDdl(diffDesiredSchema, existingTargetSchema);

        foreach (var diff in diffs)
        {
            // 任何标记为破坏性的差异（删列、缩窄精度、主键变更、Doris Key 列变更）无条件进入 BlockingDiffs 熔断拦截
            if (diff.IsDestructive)
            {
                plan.BlockingDiffs.Add(diff);
                continue;
            }

            if (task.SchemaSyncPolicy == SchemaSyncPolicy.AutoSyncSafeAdditive)
            {
                plan.SafeActions.Add(diff);
            }
            else
            {
                plan.BlockingDiffs.Add(new SchemaDiffItem
                {
                    DiffType = diff.DiffType,
                    ColumnName = diff.ColumnName,
                    IsDestructive = false,
                    Description = $"{diff.Description}（当前策略 '{task.SchemaSyncPolicy}' 不允许自动修改既有表结构）",
                    SqlStatement = diff.SqlStatement
                });
            }
        }

        // 将既有目标表的真实列名大小写、原生类型与真实物理主键元数据回填至有效结构
        plan.EffectiveTargetSchema = MergeEffectiveSchemaWithTargetCasing(desiredTargetSchema, existingTargetSchema);
    }

    private static TableSchema StripSyntheticPrimaryKeyFlags(TableSchema desiredSchema) =>
        new()
        {
            Engine = desiredSchema.Engine,
            SourceEngine = desiredSchema.SourceEngine,
            SchemaName = desiredSchema.SchemaName,
            TableName = desiredSchema.TableName,
            Comment = desiredSchema.Comment,
            NativeCreateTableDdl = desiredSchema.NativeCreateTableDdl,
            Columns = desiredSchema.Columns.Select(c => new ColumnSchema
            {
                Name = c.Name,
                Ordinal = c.Ordinal,
                NativeType = c.NativeType,
                CanonicalType = c.CanonicalType,
                MaxLength = c.MaxLength,
                Precision = c.Precision,
                Scale = c.Scale,
                IsNullable = c.IsNullable,
                IsPrimaryKey = false,
                PrimaryKeyOrdinal = null,
                IsAutoIncrement = c.IsAutoIncrement,
                IsIdentityAlways = c.IsIdentityAlways,
                DefaultExpression = c.DefaultExpression,
                Comment = c.Comment
            }).ToList()
        };

    private static TableSchema MergeEffectiveSchemaWithTargetCasing(
        TableSchema desiredSchema,
        TableSchema existingTargetSchema)
    {
        var existingByName = existingTargetSchema.Columns
            .ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        var mergedCols = new List<ColumnSchema>(desiredSchema.Columns.Count);
        foreach (var desiredCol in desiredSchema.Columns)
        {
            if (existingByName.TryGetValue(desiredCol.Name, out var existingCol))
            {
                // 物理主键与序号必须严格以目标表真实元数据为准，绝不能用 LogicalKeyColumns 伪造 IsPrimaryKey = true，
                // 否则 PostgreSQL 会误走 ON CONFLICT 报 42P10，SQL Server 会对可空列执行 ADD PRIMARY KEY 报 Error 8111。
                mergedCols.Add(new ColumnSchema
                {
                    Name = existingCol.Name,
                    Ordinal = desiredCol.Ordinal,
                    NativeType = existingCol.NativeType,
                    CanonicalType = existingCol.CanonicalType,
                    MaxLength = existingCol.MaxLength ?? desiredCol.MaxLength,
                    Precision = existingCol.Precision ?? desiredCol.Precision,
                    Scale = existingCol.Scale ?? desiredCol.Scale,
                    IsNullable = existingCol.IsNullable,
                    IsPrimaryKey = existingCol.IsPrimaryKey,
                    PrimaryKeyOrdinal = existingCol.PrimaryKeyOrdinal,
                    IsAutoIncrement = existingCol.IsAutoIncrement,
                    IsIdentityAlways = existingCol.IsIdentityAlways,
                    DefaultExpression = existingCol.DefaultExpression,
                    Comment = existingCol.Comment ?? desiredCol.Comment
                });
            }
            else
            {
                mergedCols.Add(desiredCol);
            }
        }

        return new TableSchema
        {
            Engine = existingTargetSchema.Engine,
            SourceEngine = desiredSchema.SourceEngine,
            SchemaName = existingTargetSchema.SchemaName ?? desiredSchema.SchemaName,
            TableName = existingTargetSchema.TableName,
            Comment = existingTargetSchema.Comment ?? desiredSchema.Comment,
            Columns = mergedCols
        };
    }

    private static void AppendAdvisoryWarnings(
        TableSchema sourceSchema,
        TableSchema desiredTargetSchema,
        TableSchema? existingTargetSchema,
        SyncTableTask task,
        SchemaSyncPlan plan)
    {
        if (plan.TargetEngine == DbEngine.Oracle &&
            plan.SourceEngine != DbEngine.Oracle &&
            existingTargetSchema is null &&
            task.OracleEmptyStringPolicy == OracleEmptyStringPolicy.RelaxColumnNullability &&
            sourceSchema.Columns.Any(c => !c.IsPrimaryKey && !c.IsNullable && c.CanonicalType is CanonicalDataType.String or CanonicalDataType.Json))
        {
            plan.Warnings.Add("Oracle 目标表已按 RelaxColumnNullability 策略将非主键字符串/JSON 列放宽为可空，以兼容源端空字符串 \"\"。");
        }

        if (plan.TargetEngine == DbEngine.Doris &&
            existingTargetSchema is null &&
            desiredTargetSchema.HasPrimaryKey)
        {
            var pkNames = desiredTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
            var leadingNames = desiredTargetSchema.Columns.Take(pkNames.Count).Select(c => c.Name).ToList();
            if (!pkNames.SequenceEqual(leadingNames, StringComparer.OrdinalIgnoreCase))
            {
                plan.Warnings.Add("Apache Doris UNIQUE KEY 模型要求所有键列前置，建表 DDL 将自动把主键列调整至列定义最前方。");
            }
        }

        if (!sourceSchema.HasPrimaryKey &&
            task.LogicalKeyColumns.Count == 0 &&
            task.SyncMode == SyncMode.IncrementalAppend)
        {
            plan.Warnings.Add("源表无主键且处于 IncrementalAppend 模式，若发生网络重试可能产生重复追加行。");
        }
    }

    private static bool HasCustomColumnProjection(SyncTableTask task)
    {
        if (task.ColumnMappings.Count == 0)
        {
            return false;
        }

        return task.ColumnMappings.Any(m =>
            !m.IsIncluded ||
            m.TargetTypeOverride.HasValue ||
            (!string.IsNullOrWhiteSpace(m.TargetColumn) &&
             !string.Equals(m.SourceColumn, m.TargetColumn, StringComparison.Ordinal)));
    }

    private static string? ResolveEffectiveTargetSchemaName(ResolvedConnectionContext target, string? overrideSchema)
    {
        if (!string.IsNullOrWhiteSpace(overrideSchema))
        {
            return overrideSchema;
        }

        if (!string.IsNullOrWhiteSpace(target.DefaultSchema))
        {
            return target.DefaultSchema;
        }

        return target.Engine switch
        {
            DbEngine.SqlServer => "dbo",
            DbEngine.Postgres => "public",
            DbEngine.MySql or DbEngine.Doris => target.DatabaseName,
            DbEngine.Oracle => target.Username.ToUpperInvariant(),
            _ => null
        };
    }

    private static DbConnection CreateEngineConnection(DbEngine engine, string safeConnectionString) => engine switch
    {
        DbEngine.SqlServer => new SqlConnection(safeConnectionString),
        DbEngine.MySql or DbEngine.Doris => new MySqlConnection(safeConnectionString),
        DbEngine.Oracle => new OracleConnection(safeConnectionString),
        DbEngine.Postgres => new NpgsqlConnection(safeConnectionString),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "不支持的数据库引擎。")
    };
}
