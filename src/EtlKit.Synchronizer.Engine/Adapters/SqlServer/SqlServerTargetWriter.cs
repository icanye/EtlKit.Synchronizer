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

    private static async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalUpsertAsync(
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

            // SQL Server 同一连接会话同一时刻只允许一张表开启 IDENTITY_INSERT，必须用 try/finally 确保无条件关闭
            if (hasIdentityColumnInBatch)
            {
                await ExecuteSqlAsync(conn, tx, $"SET IDENTITY_INSERT {qualifiedLive} ON;", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
                try
                {
                    await ExecuteSqlAsync(conn, tx, mergeSql!, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
                }
                finally
                {
                    await ExecuteSqlAsync(conn, tx, $"SET IDENTITY_INSERT {qualifiedLive} OFF;", target.EffectiveCommandTimeoutSeconds, CancellationToken.None).ConfigureAwait(false);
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
