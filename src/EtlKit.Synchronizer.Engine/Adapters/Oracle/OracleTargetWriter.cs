using System.Globalization;
using System.Numerics;
using System.Text;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace EtlKit.Synchronizer.Engine.Adapters.Oracle;

/// <summary>
/// Oracle Database 高吞吐目标批量写入器：
/// 默认采用原生全异步且完整受事务保护的 <see cref="OracleCommand.ArrayBindCount"/> 列数组批量绑定（支持 <c>INSERT</c> 与 <c>MERGE INTO</c>），
/// 全量覆盖采用完整保留主键与自增定义的影子表原子切换，并在提交后执行 <c>START WITH LIMIT VALUE</c> 校准自增序列。
/// </summary>
public sealed class OracleTargetWriter : IDbTargetWriter
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<OracleTargetWriter> _logger;

    /// <summary>
    /// 初始化 <see cref="OracleTargetWriter"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public OracleTargetWriter(
        IConnectionStringGuard connectionStringGuard,
        ILogger<OracleTargetWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前写入器负责的数据库引擎（<see cref="DbEngine.Oracle"/>）。</summary>
    public DbEngine Engine => DbEngine.Oracle;

    /// <summary>
    /// 将归一化后的微批次流批量写入 Oracle 目标表，并在提交后校准 Identity 序列高水位。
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

        string owner = OracleSchemaProvider.ResolveEffectiveOwner(target, task.TargetSchema ?? targetSchema.SchemaName);
        string qualifiedLive = $"{OracleSchemaProvider.QuoteOracleIdentifier(owner)}.{OracleSchemaProvider.QuoteOracleIdentifier(targetSchema.TableName)}";

        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(target));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // 若既有目标表处于 RequireExisting/CreateIfMissing 策略且自增列仍为 GENERATED ALWAYS，写入前先修正为 BY DEFAULT 以防 ORA-32795
        await EnsureIdentityByDefaultAsync(conn, qualifiedLive, targetSchema, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);

        (long rowsWritten, int batchesProcessed, string strategy) = task.SyncMode switch
        {
            SyncMode.FullOverwrite => await WriteFullOverwriteViaStagingAsync(conn, target, task, owner, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            SyncMode.IncrementalAppend => await WriteIncrementalAppendAsync(conn, target, qualifiedLive, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            SyncMode.IncrementalUpsert => await WriteIncrementalUpsertAsync(conn, target, task, qualifiedLive, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(task), task.SyncMode, "不支持的同步模式。")
        };

        long? reseededTo = await CalibrateIdentityLimitValueAsync(conn, target, qualifiedLive, targetSchema, ct).ConfigureAwait(false);

        return new TargetWriteSummary
        {
            RowsWritten = rowsWritten,
            BatchesProcessed = batchesProcessed,
            AutoIncrementReseededTo = reseededTo,
            AdaptiveStrategyUsed = strategy
        };
    }

    private async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteFullOverwriteViaStagingAsync(
        OracleConnection conn,
        ResolvedConnectionContext target,
        SyncTableTask task,
        string owner,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        // Oracle 12.2+ 标识符上限为 128 字节；按 UTF-8 字节截断构造影子表与备份表名，避免中文表名截断丢失随机后缀
        string stagingName = SqlDialectHelper.BuildStagingTableName(targetSchema.TableName, maxIdentifierLength: 116);
        string backupName = SqlDialectHelper.BuildBoundedTableName(targetSchema.TableName, "__bak_", maxUtf8Bytes: 116);
        string qualifiedLive = $"{OracleSchemaProvider.QuoteOracleIdentifier(owner)}.{OracleSchemaProvider.QuoteOracleIdentifier(targetSchema.TableName)}";
        string qualifiedStaging = $"{OracleSchemaProvider.QuoteOracleIdentifier(owner)}.{OracleSchemaProvider.QuoteOracleIdentifier(stagingName)}";
        string qualifiedBackup = $"{OracleSchemaProvider.QuoteOracleIdentifier(owner)}.{OracleSchemaProvider.QuoteOracleIdentifier(backupName)}";

        string createStagingDdl = OracleSchemaProvider.BuildOracleCreateTableDdl(
            owner,
            stagingName,
            targetSchema.Columns,
            useNativeType: true,
            task.OracleEmptyStringPolicy,
            isHeterogeneous: false,
            autoIncrementSeed: 1);

        await ExecuteSqlAsync(conn, null, createStagingDdl, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);

        long totalRows = 0;
        int batchCount = 0;

        try
        {
            await using (var loadTx = (OracleTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                await foreach (var batch in batches.ConfigureAwait(false))
                {
                    if (batch.RowCount == 0)
                    {
                        continue;
                    }

                    await ExecuteArrayBindInsertAsync(conn, loadTx, qualifiedStaging, batch, targetSchema, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
                    totalRows += batch.RowCount;
                    batchCount++;
                    ReportProgress(onProgress, batch, totalRows);
                }

                await loadTx.CommitAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 数据写入影子表阶段尚未触碰正式表，安全清理影子表即可
            try
            {
                await ExecuteSqlAsync(conn, null, $"DROP TABLE {qualifiedStaging} PURGE", 30, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "清理 Oracle 失败影子表 {StagingTable} 时发生非致命异常", qualifiedStaging);
            }

            throw;
        }

        // Oracle DDL 自动提交且无法事务回滚：严禁先 DROP 生产表，必须使用两阶段重命名（live->backup, staging->live）并具备第二步失败自动回滚保护
        await ExecuteTwoPhaseSwapAsync(
            (sql, token) => ExecuteSqlAsync(conn, null, sql, target.EffectiveCommandTimeoutSeconds, token),
            qualifiedLive,
            qualifiedStaging,
            qualifiedBackup,
            OracleSchemaProvider.QuoteOracleIdentifier(targetSchema.TableName),
            OracleSchemaProvider.QuoteOracleIdentifier(backupName),
            _logger,
            ct).ConfigureAwait(false);

        return (totalRows, batchCount, "OracleArrayBind:TwoPhaseStagingSwap");
    }

    /// <summary>
    /// 执行 Oracle 两阶段原子表名置换：先 <c>live -&gt; backup</c>，再 <c>staging -&gt; live</c>；
    /// 若第二步失败立即使用 <see cref="CancellationToken.None"/> 回滚 <c>backup -&gt; live</c> 且绝不删除 <c>staging</c>；
    /// 两步均成功后静默清理 <c>backup</c>。
    /// </summary>
    internal static async Task ExecuteTwoPhaseSwapAsync(
        Func<string, CancellationToken, Task> executeSqlAsync,
        string qualifiedLive,
        string qualifiedStaging,
        string qualifiedBackup,
        string quotedLiveUnqualified,
        string quotedBackupUnqualified,
        ILogger logger,
        CancellationToken ct)
    {
        bool liveRenamedToBackup = false;

        try
        {
            // Oracle ALTER TABLE ... RENAME TO 右侧目标表名不得带 Schema 前缀
            await executeSqlAsync($"ALTER TABLE {qualifiedLive} RENAME TO {quotedBackupUnqualified}", ct).ConfigureAwait(false);
            liveRenamedToBackup = true;

            await executeSqlAsync($"ALTER TABLE {qualifiedStaging} RENAME TO {quotedLiveUnqualified}", ct).ConfigureAwait(false);
        }
        catch
        {
            if (liveRenamedToBackup)
            {
                // 第二步（staging -> live）失败：立即无视取消令牌将 backup 还原回 live，并严禁删除 staging 保留新数据供人工排查
                try
                {
                    await executeSqlAsync($"ALTER TABLE {qualifiedBackup} RENAME TO {quotedLiveUnqualified}", CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackEx)
                {
                    logger.LogCritical(
                        rollbackEx,
                        "Oracle 两阶段切换第二步失败后回滚备份表 {BackupTable} -> {LiveTable} 失败！已保留影子表 {StagingTable} 与备份表未删除。",
                        qualifiedBackup,
                        qualifiedLive,
                        qualifiedStaging);
                }
            }
            else
            {
                // 第一步（live -> backup）尚未成功，生产表完好无损，静默清理影子表
                try
                {
                    await executeSqlAsync($"DROP TABLE {qualifiedStaging} PURGE", CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogWarning(cleanupEx, "清理 Oracle 失败影子表 {StagingTable} 时发生非致命异常", qualifiedStaging);
                }
            }

            throw;
        }

        // 两阶段重命名已全部成功上线：使用 CancellationToken.None 静默清理旧备份表（清理失败仅记告警，不推翻已成功的切换）
        try
        {
            await executeSqlAsync($"DROP TABLE {qualifiedBackup} PURGE", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception dropBackupEx)
        {
            logger.LogWarning(dropBackupEx, "Oracle 两阶段切换已成功，但静默清理旧备份表 {BackupTable} 时发生非致命异常", qualifiedBackup);
        }
    }

    private static async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalAppendAsync(
        OracleConnection conn,
        ResolvedConnectionContext target,
        string qualifiedLive,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        long totalRows = 0;
        int batchCount = 0;

        await using var tx = (OracleTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var batch in batches.ConfigureAwait(false))
        {
            if (batch.RowCount == 0)
            {
                continue;
            }

            await ExecuteArrayBindInsertAsync(conn, tx, qualifiedLive, batch, targetSchema, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            totalRows += batch.RowCount;
            batchCount++;
            ReportProgress(onProgress, batch, totalRows);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (totalRows, batchCount, "OracleArrayBind:Append");
    }

    private static async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalUpsertAsync(
        OracleConnection conn,
        ResolvedConnectionContext target,
        SyncTableTask task,
        string qualifiedLive,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        var keyColumns = SqlDialectHelper.ResolveEffectiveTargetKeyColumns(task, targetSchema);
        long totalRows = 0;
        int batchCount = 0;
        string? mergeSql = null;

        await using var tx = (OracleTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var batch in batches.ConfigureAwait(false))
        {
            if (batch.RowCount == 0)
            {
                continue;
            }

            var resolvedCols = ResolveTargetColumns(batch.Columns, targetSchema);
            mergeSql ??= BuildArrayBindMergeSql(qualifiedLive, resolvedCols.Select(c => c.Name).ToList(), keyColumns);

            await using var cmd = new OracleCommand(mergeSql, conn)
            {
                Transaction = tx,
                BindByName = true,
                ArrayBindCount = batch.RowCount,
                CommandTimeout = target.EffectiveCommandTimeoutSeconds
            };

            AttachColumnArrayParameters(cmd, batch, resolvedCols);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            totalRows += batch.RowCount;
            batchCount++;
            ReportProgress(onProgress, batch, totalRows);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (totalRows, batchCount, "OracleArrayBind:Merge");
    }

    private static async Task ExecuteArrayBindInsertAsync(
        OracleConnection conn,
        OracleTransaction tx,
        string qualifiedTable,
        RowBatch batch,
        TableSchema targetSchema,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var resolvedCols = ResolveTargetColumns(batch.Columns, targetSchema);
        string colList = string.Join(", ", resolvedCols.Select(c => OracleSchemaProvider.QuoteOracleIdentifier(c.Name)));
        string paramList = string.Join(", ", Enumerable.Range(0, resolvedCols.Count).Select(i => $":p{i}"));
        string insertSql = $"INSERT INTO {qualifiedTable} ({colList}) VALUES ({paramList})";

        // 选用 ArrayBindCount 而非 OracleBulkCopy：ODP.NET Core 至今缺少异步 WriteToServerAsync 且 Direct-Path 不参与外部事务
        await using var cmd = new OracleCommand(insertSql, conn)
        {
            Transaction = tx,
            BindByName = true,
            ArrayBindCount = batch.RowCount,
            CommandTimeout = timeoutSeconds
        };

        AttachColumnArrayParameters(cmd, batch, resolvedCols);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void AttachColumnArrayParameters(
        OracleCommand cmd,
        RowBatch batch,
        IReadOnlyList<ColumnSchema> targetColumns)
    {
        int rowCount = batch.RowCount;
        for (int c = 0; c < targetColumns.Count; c++)
        {
            var col = targetColumns[c];
            OracleDbType dbType = ResolveOracleDbType(col);
            var values = new object[rowCount];

            for (int r = 0; r < rowCount; r++)
            {
                values[r] = CoerceForOracleParameter(batch.Rows[r][c], dbType);
            }

            var param = new OracleParameter($"p{c}", dbType)
            {
                Value = values
            };
            cmd.Parameters.Add(param);
        }
    }

    /// <summary>
    /// 将批次单元格值转换为与目标 <see cref="OracleDbType"/> 严格匹配的 ODP.NET 参数值。
    /// 对超 28 位数字字符串 / <see cref="Int128"/> / <see cref="BigInteger"/> 使用 <see cref="OracleDecimal.Parse(string)"/>，避免绑定至 <see cref="OracleDbType.Decimal"/> 时触发 .NET 28 位溢出。
    /// </summary>
    internal static object CoerceForOracleParameter(object? raw, OracleDbType dbType)
    {
        if (raw is null or DBNull)
        {
            return DBNull.Value;
        }

        if (dbType == OracleDbType.Decimal)
        {
            return raw switch
            {
                OracleDecimal od => od,
                decimal dec => new OracleDecimal(dec),
                string s => OracleDecimal.Parse(s.Trim()),
                Int128 i128 => OracleDecimal.Parse(i128.ToString(CultureInfo.InvariantCulture)),
                BigInteger bi => OracleDecimal.Parse(bi.ToString(CultureInfo.InvariantCulture)),
                IFormattable f => OracleDecimal.Parse(f.ToString(null, CultureInfo.InvariantCulture)),
                _ => OracleDecimal.Parse(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "0")
            };
        }

        return raw switch
        {
            bool b => b ? 1 : 0,
            Guid g => g.ToString("D"),
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            TimeOnly t => t.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
            TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
            DateTimeOffset dto when dbType is OracleDbType.TimeStamp or OracleDbType.Date => dto.UtcDateTime,
            DateTimeOffset dto when dbType == OracleDbType.TimeStampTZ => dto,
            DateTime dt when dbType == OracleDbType.TimeStampTZ =>
                dt.Kind == DateTimeKind.Local ? new DateTimeOffset(dt) : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => raw
        };
    }

    private static OracleDbType ResolveOracleDbType(ColumnSchema col)
    {
        string native = col.NativeType.ToUpperInvariant();
        if (native == "CLOB")
        {
            return OracleDbType.Clob;
        }

        if (native == "NCLOB")
        {
            return OracleDbType.NClob;
        }

        if (native == "BLOB")
        {
            return OracleDbType.Blob;
        }

        return col.CanonicalType switch
        {
            CanonicalDataType.Boolean or CanonicalDataType.Int16 => OracleDbType.Int16,
            CanonicalDataType.Int32 => OracleDbType.Int32,
            CanonicalDataType.Int64 => OracleDbType.Int64,
            CanonicalDataType.Float => OracleDbType.BinaryFloat,
            CanonicalDataType.Double => OracleDbType.BinaryDouble,
            CanonicalDataType.Decimal or CanonicalDataType.Int128 => OracleDbType.Decimal,
            CanonicalDataType.Bytes => OracleDbType.Blob,
            CanonicalDataType.DateOnly => OracleDbType.Date,
            CanonicalDataType.DateTimeUnspecified => native == "DATE" ? OracleDbType.Date : OracleDbType.TimeStamp,
            CanonicalDataType.DateTimeUtc => OracleDbType.TimeStampTZ,
            CanonicalDataType.Json => OracleDbType.Clob,
            CanonicalDataType.String when col.MaxLength is null or <= 0 or > 1000 => OracleDbType.Clob,
            _ => OracleDbType.Varchar2
        };
    }

    private static string BuildArrayBindMergeSql(
        string qualifiedLive,
        IReadOnlyList<string> batchColumns,
        IReadOnlyList<string> keyColumns)
    {
        var keySet = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        string dualProjection = string.Join(", ", batchColumns.Select((c, i) => $":p{i} AS {OracleSchemaProvider.QuoteOracleIdentifier(c)}"));
        string onClause = string.Join(" AND ", keyColumns.Select(k =>
        {
            string q = OracleSchemaProvider.QuoteOracleIdentifier(k);
            return $"T.{q} = S.{q}";
        }));

        var updatable = batchColumns.Where(c => !keySet.Contains(c)).ToList();
        var sb = new StringBuilder(512);
        sb.Append($"MERGE INTO {qualifiedLive} T USING (SELECT {dualProjection} FROM DUAL) S ON ({onClause}) ");

        if (updatable.Count > 0)
        {
            string setClause = string.Join(", ", updatable.Select(c =>
            {
                string q = OracleSchemaProvider.QuoteOracleIdentifier(c);
                return $"T.{q} = S.{q}";
            }));
            sb.Append($"WHEN MATCHED THEN UPDATE SET {setClause} ");
        }

        string insertCols = string.Join(", ", batchColumns.Select(OracleSchemaProvider.QuoteOracleIdentifier));
        string insertVals = string.Join(", ", batchColumns.Select(c => $"S.{OracleSchemaProvider.QuoteOracleIdentifier(c)}"));
        sb.Append($"WHEN NOT MATCHED THEN INSERT ({insertCols}) VALUES ({insertVals})");
        return sb.ToString();
    }

    private static async Task EnsureIdentityByDefaultAsync(
        OracleConnection conn,
        string qualifiedLive,
        TableSchema targetSchema,
        int timeoutSeconds,
        CancellationToken ct)
    {
        foreach (var col in targetSchema.Columns.Where(c => c.IsIdentityAlways))
        {
            string alterSql = $"ALTER TABLE {qualifiedLive} MODIFY ({OracleSchemaProvider.QuoteOracleIdentifier(col.Name)} GENERATED BY DEFAULT AS IDENTITY)";
            await ExecuteSqlAsync(conn, null, alterSql, timeoutSeconds, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 执行 Oracle 12.2+ 原生 <c>START WITH LIMIT VALUE</c> 原子语法，自动扫描表中最大主键值并将内部 Identity 序列推进至高水位之上。
    /// </summary>
    private static async Task<long?> CalibrateIdentityLimitValueAsync(
        OracleConnection conn,
        ResolvedConnectionContext target,
        string qualifiedLive,
        TableSchema targetSchema,
        CancellationToken ct)
    {
        if (targetSchema.AutoIncrementColumn is not { } idCol)
        {
            return null;
        }

        string quotedId = OracleSchemaProvider.QuoteOracleIdentifier(idCol.Name);
        string alterSql = $"ALTER TABLE {qualifiedLive} MODIFY ({quotedId} GENERATED BY DEFAULT AS IDENTITY (START WITH LIMIT VALUE))";
        await ExecuteSqlAsync(conn, null, alterSql, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);

        await using var maxCmd = new OracleCommand($"SELECT MAX({quotedId}) FROM {qualifiedLive}", conn)
        {
            CommandTimeout = target.EffectiveCommandTimeoutSeconds
        };
        object? maxVal = await maxCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return maxVal is null or DBNull ? null : Convert.ToInt64(maxVal, CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<ColumnSchema> ResolveTargetColumns(
        IReadOnlyList<ColumnSchema> batchColumns,
        TableSchema targetSchema)
    {
        var map = targetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        return batchColumns.Select(c => map.TryGetValue(c.Name, out var targetCol) ? targetCol : c).ToList();
    }

    private static async Task ExecuteSqlAsync(
        OracleConnection conn,
        OracleTransaction? tx,
        string sql,
        int timeoutSeconds,
        CancellationToken ct)
    {
        await using var cmd = new OracleCommand(sql, conn)
        {
            Transaction = tx,
            CommandTimeout = timeoutSeconds
        };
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
