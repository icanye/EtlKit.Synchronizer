using System.Data;
using System.Globalization;
using System.Text;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using EtlKit.Synchronizer.Engine.Pipeline;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Adapters.SqlServer;

/// <summary>
/// Microsoft SQL Server 高吞吐目标批量写入器：
/// 基于 <see cref="SqlBulkCopy"/>（开启 <c>KeepIdentity | KeepNulls</c> 与 <c>EnableStreaming</c>）写入微批次，
/// 全量模式采用影子表原子切换，Upsert 模式采用会话临时表 <c>#stg</c> + <c>MERGE</c>，并在事务提交后校准 <c>DBCC CHECKIDENT</c>。
/// </summary>
public sealed class SqlServerTargetWriter : IDbTargetWriter
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<SqlServerTargetWriter> _logger;

    /// <summary>
    /// 初始化 <see cref="SqlServerTargetWriter"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public SqlServerTargetWriter(
        IConnectionStringGuard connectionStringGuard,
        ILogger<SqlServerTargetWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前写入器负责的数据库引擎（<see cref="DbEngine.SqlServer"/>）。</summary>
    public DbEngine Engine => DbEngine.SqlServer;

    /// <summary>
    /// 将归一化后的 <see cref="RowBatch"/> 流批量写入 SQL Server 目标表，完成后校准自增种子高水位。
    /// </summary>
    public async Task<TargetWriteSummary> WriteBatchesAsync(
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(targetSchema);
        ArgumentNullException.ThrowIfNull(batches);

        string schemaName = string.IsNullOrWhiteSpace(task.TargetSchema)
            ? (string.IsNullOrWhiteSpace(target.DefaultSchema) ? (targetSchema.SchemaName ?? "dbo") : target.DefaultSchema)
            : task.TargetSchema;

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(target));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        (long rowsWritten, int batchesProcessed, string strategy) = task.SyncMode switch
        {
            SyncMode.FullOverwrite => await WriteFullOverwriteViaStagingAsync(conn, target, schemaName, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            SyncMode.IncrementalAppend => await WriteIncrementalAppendAsync(conn, target, schemaName, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            SyncMode.IncrementalUpsert => await WriteIncrementalUpsertAsync(conn, target, task, schemaName, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(task), task.SyncMode, "不支持的同步模式。")
        };

        // DBCC CHECKIDENT 不受 SQL Server 事务回滚控制，因此必须在正式事务提交成功之后独立执行高水位校准
        long? reseededTo = await ReseedIdentityIfPresentAsync(conn, target, schemaName, targetSchema, ct).ConfigureAwait(false);

        return new TargetWriteSummary
        {
            RowsWritten = rowsWritten,
            BatchesProcessed = batchesProcessed,
            AutoIncrementReseededTo = reseededTo,
            AdaptiveStrategyUsed = strategy
        };
    }

    private async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteFullOverwriteViaStagingAsync(
        SqlConnection conn,
        ResolvedConnectionContext target,
        string schemaName,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        string stagingTableName = SqlDialectHelper.BuildStagingTableName(targetSchema.TableName, maxIdentifierLength: 116);
        string quotedSchema = SqlServerSchemaProvider.QuoteSqlServerIdentifier(schemaName);
        string qualifiedLive = $"{quotedSchema}.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(targetSchema.TableName)}";
        string qualifiedStaging = $"{quotedSchema}.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(stagingTableName)}";

        // 在拉取源端数据前快速检查外键引用：SQL Server 严禁 DROP 被子表外键引用的生产表（Error 3726），提前给出明确策略提示
        await EnsureNoIncomingForeignKeysAsync(conn, qualifiedLive, schemaName, targetSchema.TableName, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);

        // 严禁预先 TRUNCATE 生产表：使用 SELECT TOP (0) * INTO 克隆全部列类型与 IDENTITY 属性至影子表，开启 TableLock 最小日志极速灌入
        await ExecuteSqlAsync(conn, null, $"SELECT TOP (0) * INTO {qualifiedStaging} FROM {qualifiedLive};", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);

        long totalRows = 0;
        int batchCount = 0;

        try
        {
            await foreach (var batch in batches.ConfigureAwait(false))
            {
                if (batch.RowCount == 0)
                {
                    continue;
                }

                await BulkCopyBatchAsync(
                    conn,
                    transaction: null,
                    qualifiedStaging,
                    batch,
                    targetSchema,
                    SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock,
                    target.EffectiveCommandTimeoutSeconds,
                    ct).ConfigureAwait(false);

                totalRows += batch.RowCount;
                batchCount++;
                ReportProgress(onProgress, batch, totalRows);
            }

            // 若目标表定义了物理主键，在置换上线前为影子表补齐主键约束，确保校验无误且切换后索引完整
            if (targetSchema.HasPrimaryKey)
            {
                var pkCols = targetSchema.PrimaryKeyColumns
                    .Select(c => SqlServerSchemaProvider.QuoteSqlServerIdentifier(c.Name));
                string addPkSql = $"ALTER TABLE {qualifiedStaging} ADD PRIMARY KEY ({string.Join(", ", pkCols)});";
                await ExecuteSqlAsync(conn, null, addPkSql, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            }

            // SELECT TOP (0) * INTO 不会复制 DEFAULT 约束与非主键二级索引：置换上线前从生产表补全至影子表，防止切换后永久丢失索引与默认值
            await CloneDefaultConstraintsAndSecondaryIndexesAsync(
                conn,
                schemaName,
                targetSchema.TableName,
                qualifiedStaging,
                target.EffectiveCommandTimeoutSeconds,
                ct).ConfigureAwait(false);

            // 所有批次落盘校验通过后，在元数据事务内原子删除旧表并将影子表重命名为正式表
            await using var swapTx = (SqlTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteSqlAsync(conn, swapTx, $"DROP TABLE {qualifiedLive};", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);

            await using (var renameCmd = new SqlCommand("EXEC sys.sp_rename @objname, @newname, N'OBJECT';", conn, swapTx))
            {
                renameCmd.CommandTimeout = target.EffectiveCommandTimeoutSeconds;
                renameCmd.Parameters.AddWithValue("@objname", qualifiedStaging);
                renameCmd.Parameters.AddWithValue("@newname", targetSchema.TableName);
                await renameCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await swapTx.CommitAsync(ct).ConfigureAwait(false);
            return (totalRows, batchCount, "SqlBulkCopy:StagingSwap");
        }
        catch
        {
            // 流式加载或置换失败时仅清理影子表，确保生产表零损毁
            try
            {
                await ExecuteSqlAsync(conn, null, $"IF OBJECT_ID(N'{qualifiedStaging.Replace("'", "''", StringComparison.Ordinal)}', N'U') IS NOT NULL DROP TABLE {qualifiedStaging};", 30, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "清理 SQL Server 失败影子表 {StagingTable} 时发生非致命异常", qualifiedStaging);
            }

            throw;
        }
    }

    private static async Task EnsureNoIncomingForeignKeysAsync(
        SqlConnection conn,
        string qualifiedLive,
        string schemaName,
        string tableName,
        int timeoutSeconds,
        CancellationToken ct)
    {
        const string fkCheckSql = """
            SELECT fk.name, OBJECT_SCHEMA_NAME(fk.parent_object_id), OBJECT_NAME(fk.parent_object_id)
            FROM sys.foreign_keys fk
            INNER JOIN sys.tables rt ON fk.referenced_object_id = rt.object_id
            INNER JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
            WHERE rs.name = @schema AND rt.name = @table;
            """;

        await using var cmd = new SqlCommand(fkCheckSql, conn) { CommandTimeout = timeoutSeconds };
        cmd.Parameters.AddWithValue("@schema", schemaName);
        cmd.Parameters.AddWithValue("@table", tableName);

        var referencing = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            referencing.Add($"{reader.GetString(1)}.{reader.GetString(2)} ({reader.GetString(0)})");
        }

        if (referencing.Count > 0)
        {
            throw new InvalidOperationException(
                $"SQL Server 目标表 {qualifiedLive} 正被下游外键引用 [{string.Join(", ", referencing)}]，无法执行 FullOverwrite 影子表 DROP 置换（Error 3726）。请改用 IncrementalUpsert 模式，或先在维护窗口解除外键约束后再执行全量覆盖。");
        }
    }

    private async Task CloneDefaultConstraintsAndSecondaryIndexesAsync(
        SqlConnection conn,
        string schemaName,
        string liveTableName,
        string qualifiedStaging,
        int timeoutSeconds,
        CancellationToken ct)
    {
        // 1. 克隆列级 DEFAULT 约束（使用无名 DEFAULT 约束，避免与正式表约束名冲突）
        const string defaultSql = """
            SELECT c.name, dc.definition
            FROM sys.default_constraints dc
            INNER JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
            INNER JOIN sys.tables t ON c.object_id = t.object_id
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            WHERE s.name = @schema AND t.name = @table;
            """;

        var defaultDefs = new List<(string ColumnName, string Definition)>();
        await using (var dcCmd = new SqlCommand(defaultSql, conn) { CommandTimeout = timeoutSeconds })
        {
            dcCmd.Parameters.AddWithValue("@schema", schemaName);
            dcCmd.Parameters.AddWithValue("@table", liveTableName);
            await using var reader = await dcCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                defaultDefs.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (colName, definition) in defaultDefs)
        {
            string addDefSql = $"ALTER TABLE {qualifiedStaging} ADD DEFAULT {definition} FOR {SqlServerSchemaProvider.QuoteSqlServerIdentifier(colName)};";
            await ExecuteSqlAsync(conn, null, addDefSql, timeoutSeconds, ct).ConfigureAwait(false);
        }

        // 2. 克隆非主键二级索引与唯一索引（保留键列顺序、ASC/DESC、INCLUDE 列与过滤谓词 WHERE）
        const string indexSql = """
            SELECT
                i.index_id, i.name, i.is_unique, i.type_desc, i.filter_definition,
                c.name AS col_name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
            FROM sys.indexes i
            INNER JOIN sys.tables t ON i.object_id = t.object_id
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            WHERE s.name = @schema AND t.name = @table
              AND i.is_primary_key = 0
              AND i.is_hypothetical = 0
              AND i.type IN (1, 2)
            ORDER BY i.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;
            """;

        var indexGroups = new Dictionary<int, (string Name, bool IsUnique, string TypeDesc, string? Filter, List<(string Col, bool Desc)> Keys, List<string> Includes)>();
        await using (var idxCmd = new SqlCommand(indexSql, conn) { CommandTimeout = timeoutSeconds })
        {
            idxCmd.Parameters.AddWithValue("@schema", schemaName);
            idxCmd.Parameters.AddWithValue("@table", liveTableName);
            await using var reader = await idxCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                int indexId = reader.GetInt32(0);
                if (!indexGroups.TryGetValue(indexId, out var entry))
                {
                    entry = (
                        reader.GetString(1),
                        reader.GetBoolean(2),
                        reader.GetString(3),
                        await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : reader.GetString(4),
                        [],
                        []);
                    indexGroups[indexId] = entry;
                }

                string colName = reader.GetString(5);
                bool isDesc = reader.GetBoolean(7);
                bool isIncluded = reader.GetBoolean(8);
                if (isIncluded)
                {
                    entry.Includes.Add(colName);
                }
                else
                {
                    entry.Keys.Add((colName, isDesc));
                }
            }
        }

        foreach (var idx in indexGroups.Values)
        {
            if (idx.Keys.Count == 0)
            {
                continue;
            }

            string createIdxSql = BuildCreateSecondaryIndexSql(qualifiedStaging, idx.Name, idx.IsUnique, idx.TypeDesc, idx.Keys, idx.Includes, idx.Filter);
            await ExecuteSqlAsync(conn, null, createIdxSql, timeoutSeconds, ct).ConfigureAwait(false);
        }
    }

    internal static string BuildCreateSecondaryIndexSql(
        string qualifiedStaging,
        string indexName,
        bool isUnique,
        string typeDesc,
        IReadOnlyList<(string ColumnName, bool IsDescending)> keyColumns,
        IReadOnlyList<string> includeColumns,
        string? filterDefinition)
    {
        string uniqueClause = isUnique ? "UNIQUE " : string.Empty;
        string typeClause = string.Equals(typeDesc, "CLUSTERED", StringComparison.OrdinalIgnoreCase) ? "CLUSTERED" : "NONCLUSTERED";
        string keysSql = string.Join(", ", keyColumns.Select(k =>
            $"{SqlServerSchemaProvider.QuoteSqlServerIdentifier(k.ColumnName)} {(k.IsDescending ? "DESC" : "ASC")}"));
        var sb = new StringBuilder(256)
            .Append($"CREATE {uniqueClause}{typeClause} INDEX {SqlServerSchemaProvider.QuoteSqlServerIdentifier(indexName)} ON {qualifiedStaging} ({keysSql})");
        if (includeColumns.Count > 0)
        {
            string incSql = string.Join(", ", includeColumns.Select(SqlServerSchemaProvider.QuoteSqlServerIdentifier));
            sb.Append($" INCLUDE ({incSql})");
        }

        if (!string.IsNullOrWhiteSpace(filterDefinition))
        {
            sb.Append($" WHERE {filterDefinition}");
        }

        sb.Append(';');
        return sb.ToString();
    }

    private static async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalAppendAsync(
        SqlConnection conn,
        ResolvedConnectionContext target,
        string schemaName,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        string qualifiedLive = $"{SqlServerSchemaProvider.QuoteSqlServerIdentifier(schemaName)}.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(targetSchema.TableName)}";
        long totalRows = 0;
        int batchCount = 0;

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var batch in batches.ConfigureAwait(false))
        {
            if (batch.RowCount == 0)
            {
                continue;
            }

            await BulkCopyBatchAsync(
                conn,
                tx,
                qualifiedLive,
                batch,
                targetSchema,
                SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls,
                target.EffectiveCommandTimeoutSeconds,
                ct).ConfigureAwait(false);

            totalRows += batch.RowCount;
            batchCount++;
            ReportProgress(onProgress, batch, totalRows);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (totalRows, batchCount, "SqlBulkCopy:Append");
    }

    private async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalUpsertAsync(
        SqlConnection conn,
        ResolvedConnectionContext target,
        SyncTableTask task,
        string schemaName,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        var keyColumns = SqlDialectHelper.ResolveEffectiveTargetKeyColumns(task, targetSchema);
        string qualifiedLive = $"{SqlServerSchemaProvider.QuoteSqlServerIdentifier(schemaName)}.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(targetSchema.TableName)}";
        string tempTable = $"[#stg_{Guid.NewGuid().ToString("N")[..8]}]";

        long totalRows = 0;
        int batchCount = 0;
        bool tempCreated = false;
        string? mergeSql = null;
        bool hasIdentityColumnInBatch = false;

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await foreach (var batch in batches.ConfigureAwait(false))
        {
            if (batch.RowCount == 0)
            {
                continue;
            }

            var exactBatchCols = ResolveExactTargetColumnNames(batch.Columns, targetSchema);
            if (!tempCreated)
            {
                string selectCols = string.Join(", ", exactBatchCols.Select(SqlServerSchemaProvider.QuoteSqlServerIdentifier));
                await ExecuteSqlAsync(
                    conn,
                    tx,
                    $"SELECT TOP (0) {selectCols} INTO {tempTable} FROM {qualifiedLive};",
                    target.EffectiveCommandTimeoutSeconds,
                    ct).ConfigureAwait(false);

                mergeSql = BuildMergeSql(qualifiedLive, tempTable, exactBatchCols, keyColumns, targetSchema.AutoIncrementColumn?.Name);
                hasIdentityColumnInBatch = targetSchema.AutoIncrementColumn is { } idCol &&
                                           exactBatchCols.Any(c => string.Equals(c, idCol.Name, StringComparison.OrdinalIgnoreCase));
                tempCreated = true;
            }
            else
            {
                await ExecuteSqlAsync(conn, tx, $"TRUNCATE TABLE {tempTable};", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            }

            await BulkCopyBatchAsync(
                conn,
                tx,
                tempTable,
                batch,
                targetSchema,
                SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls,
                target.EffectiveCommandTimeoutSeconds,
                ct).ConfigureAwait(false);

            // SQL Server 同一连接会话同一时刻只允许一张表开启 IDENTITY_INSERT，必须用 try/finally 确保关闭；
            // 若 MERGE 导致事务已中止或连接断开，finally 中必须捕获次生异常，避免掩盖真实的 MERGE 根因异常。
            if (hasIdentityColumnInBatch)
            {
                await ExecuteSqlAsync(conn, tx, $"SET IDENTITY_INSERT {qualifiedLive} ON;", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
                try
                {
                    await ExecuteSqlAsync(conn, tx, mergeSql!, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        if (conn.State == ConnectionState.Open)
                        {
                            await ExecuteSqlAsync(conn, tx, $"SET IDENTITY_INSERT {qualifiedLive} OFF;", target.EffectiveCommandTimeoutSeconds, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception offEx)
                    {
                        _logger.LogWarning(offEx, "SQL Server MERGE 结束后关闭 {Table} 的 IDENTITY_INSERT 时发生非致命异常（已保留原始异常）。", qualifiedLive);
                    }
                }
            }
            else
            {
                await ExecuteSqlAsync(conn, tx, mergeSql!, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            }

            totalRows += batch.RowCount;
            batchCount++;
            ReportProgress(onProgress, batch, totalRows);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (totalRows, batchCount, "SqlBulkCopy:TempTableMerge");
    }

    private static async Task BulkCopyBatchAsync(
        SqlConnection conn,
        SqlTransaction? transaction,
        string destinationTableName,
        RowBatch batch,
        TableSchema targetSchema,
        SqlBulkCopyOptions options,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var exactTargetByName = targetSchema.Columns.ToDictionary(c => c.Name, c => c.Name, StringComparer.OrdinalIgnoreCase);

        using var bulkCopy = new SqlBulkCopy(conn, options, transaction)
        {
            DestinationTableName = destinationTableName,
            BatchSize = batch.RowCount,
            BulkCopyTimeout = timeoutSeconds,
            EnableStreaming = true
        };

        // SqlBulkCopy 客户端内部按区分大小写方式匹配目标表元数据列名，必须对齐 sys.columns 探查出的真实大小写
        foreach (var col in batch.Columns)
        {
            string exactTargetCol = exactTargetByName.TryGetValue(col.Name, out string? actual) ? actual : col.Name;
            bulkCopy.ColumnMappings.Add(col.Name, exactTargetCol);
        }

        await using var reader = new BatchDataReaderAdapter(batch);
        await bulkCopy.WriteToServerAsync(reader, ct).ConfigureAwait(false);
    }

    private static string BuildMergeSql(
        string qualifiedLive,
        string tempTable,
        IReadOnlyList<string> batchColumns,
        IReadOnlyList<string> keyColumns,
        string? identityColumnName)
    {
        var keySet = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        string onPredicates = string.Join(" AND ", keyColumns.Select(k =>
        {
            string q = SqlServerSchemaProvider.QuoteSqlServerIdentifier(k);
            return $"T.{q} = S.{q}";
        }));

        // SQL Server 不允许在 MERGE UPDATE 子句中修改 IDENTITY 列或关联键列
        var updatableCols = batchColumns
            .Where(c => !keySet.Contains(c) && !string.Equals(c, identityColumnName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var sb = new StringBuilder(512);
        sb.Append($"MERGE INTO {qualifiedLive} WITH (HOLDLOCK) AS T USING {tempTable} AS S ON ({onPredicates}) ");

        if (updatableCols.Count > 0)
        {
            string setList = string.Join(", ", updatableCols.Select(c =>
            {
                string q = SqlServerSchemaProvider.QuoteSqlServerIdentifier(c);
                return $"T.{q} = S.{q}";
            }));
            sb.Append($"WHEN MATCHED THEN UPDATE SET {setList} ");
        }

        string insertCols = string.Join(", ", batchColumns.Select(SqlServerSchemaProvider.QuoteSqlServerIdentifier));
        string sourceVals = string.Join(", ", batchColumns.Select(c => $"S.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(c)}"));
        sb.Append($"WHEN NOT MATCHED BY TARGET THEN INSERT ({insertCols}) VALUES ({sourceVals});");
        return sb.ToString();
    }

    private static async Task<long?> ReseedIdentityIfPresentAsync(
        SqlConnection conn,
        ResolvedConnectionContext target,
        string schemaName,
        TableSchema targetSchema,
        CancellationToken ct)
    {
        if (targetSchema.AutoIncrementColumn is not { } idCol)
        {
            return null;
        }

        string qualifiedLive = $"{SqlServerSchemaProvider.QuoteSqlServerIdentifier(schemaName)}.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(targetSchema.TableName)}";
        string quotedId = SqlServerSchemaProvider.QuoteSqlServerIdentifier(idCol.Name);

        await using var maxCmd = new SqlCommand($"SELECT CONVERT(BIGINT, MAX({quotedId})) FROM {qualifiedLive};", conn)
        {
            CommandTimeout = target.EffectiveCommandTimeoutSeconds
        };

        object? rawMax = await maxCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (rawMax is null or DBNull)
        {
            return null;
        }

        long maxVal = Convert.ToInt64(rawMax, CultureInfo.InvariantCulture);
        await using var reseedCmd = new SqlCommand("DBCC CHECKIDENT (@tableName, RESEED, @maxVal);", conn)
        {
            CommandTimeout = target.EffectiveCommandTimeoutSeconds
        };
        reseedCmd.Parameters.AddWithValue("@tableName", qualifiedLive);
        reseedCmd.Parameters.AddWithValue("@maxVal", maxVal);
        await reseedCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return maxVal;
    }

    private static IReadOnlyList<string> ResolveExactTargetColumnNames(
        IReadOnlyList<ColumnSchema> batchColumns,
        TableSchema targetSchema)
    {
        var exactMap = targetSchema.Columns.ToDictionary(c => c.Name, c => c.Name, StringComparer.OrdinalIgnoreCase);
        return batchColumns
            .Select(c => exactMap.TryGetValue(c.Name, out string? actual) ? actual : c.Name)
            .ToList();
    }

    private static async Task ExecuteSqlAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        string sql,
        int timeoutSeconds,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = timeoutSeconds };
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void ReportProgress(Action<SyncBatchProgress>? onProgress, RowBatch batch, long cumulativeRows)
    {
        onProgress?.Invoke(new SyncBatchProgress
        {
            BatchSequence = batch.BatchSequence,
            BatchRows = batch.RowCount,
            CumulativeRowsWritten = cumulativeRows,
            EstimatedBatchBytes = batch.EstimatedBytes,
            TimestampUtc = DateTime.UtcNow
        });
    }
}
