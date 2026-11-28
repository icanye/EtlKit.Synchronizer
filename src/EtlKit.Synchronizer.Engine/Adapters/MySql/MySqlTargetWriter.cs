using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace EtlKit.Synchronizer.Engine.Adapters.MySql;

/// <summary>
/// MySQL 高吞吐批量目标写入器。
/// 支持会话级 <c>NO_AUTO_VALUE_ON_ZERO</c> 主键 <c>0</c> 保真、云 RDS <c>local_infile</c> 自适应降级、
/// 基于 <c>60000 / 列数</c> 与 <c>max_allowed_packet</c> 的多行参数化 <c>INSERT / Upsert</c> 分片、
/// <see cref="SyncMode.FullOverwrite"/> 影子表原子 <c>RENAME TABLE</c> 切换及提交后 <c>AUTO_INCREMENT</c> 高水位校准。
/// </summary>
public sealed class MySqlTargetWriter : IDbTargetWriter
{
    private static readonly TimeSpan CapabilityCacheTtl = TimeSpan.FromMinutes(15);
    private const int MaxCacheEntries = 1024;
    private const long DefaultMaxAllowedPacket = 16L * 1024 * 1024; // 16 MiB 保守回退值
    private const long FourMegabytes = 4L * 1024 * 1024;

    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<MySqlTargetWriter> _logger;
    private readonly ConcurrentDictionary<Guid, CachedMySqlCapability> _capabilityCache = new();

    /// <summary>
    /// 初始化 <see cref="MySqlTargetWriter"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">连接串安全构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public MySqlTargetWriter(
        IConnectionStringGuard connectionStringGuard,
        ILogger<MySqlTargetWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前写入器对应的数据库引擎（<see cref="DbEngine.MySql"/>）。</summary>
    public DbEngine Engine => DbEngine.MySql;

    /// <summary>
    /// 将归一化后的 <see cref="RowBatch"/> 流写入 MySQL 目标表，并在全部落盘后校准自增序列。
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

        string effectiveDb = ResolveDatabaseName(target, targetSchema.SchemaName ?? task.TargetSchema);
        string liveTableSql = FormatTable(effectiveDb, targetSchema.TableName);
        string? stagingTableName = task.SyncMode == SyncMode.FullOverwrite
            ? BuildBoundedTempTableName(targetSchema.TableName, "__stg_")
            : null;
        string writeTableSql = stagingTableName is not null
            ? FormatTable(effectiveDb, stagingTableName)
            : liveTableSql;

        string connStr = _connectionStringGuard.BuildSafeConnectionString(target);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        // 铁律：连接打开后首条语句必须开启 NO_AUTO_VALUE_ON_ZERO，
        // 否则 MySQL 会把源表显式主键 0 当成自增申请请求篡改为新序列值！
        await ExecuteNonQueryAsync(
            conn,
            "SET SESSION sql_mode = CONCAT_WS(',', @@SESSION.sql_mode, 'NO_AUTO_VALUE_ON_ZERO');",
            target.EffectiveCommandTimeoutSeconds,
            ct);

        var capability = await GetOrProbeCapabilityAsync(conn, target, ct);
        var warnings = new List<string>();
        string strategyUsed = ResolveInitialStrategyName(target, task, capability);

        if (stagingTableName is not null)
        {
            // FullOverwrite 严禁预先 TRUNCATE 正式生产表，先克隆同结构影子表承接全量流式批次
            await ExecuteNonQueryAsync(conn, $"DROP TABLE IF EXISTS {writeTableSql};", target.EffectiveCommandTimeoutSeconds, ct);
            await ExecuteNonQueryAsync(conn, $"CREATE TABLE {writeTableSql} LIKE {liveTableSql};", target.EffectiveCommandTimeoutSeconds, ct);
        }

        long totalRows = 0;
        int totalBatches = 0;

        try
        {
            await foreach (var batch in batches.WithCancellation(ct))
            {
                if (batch.RowCount == 0)
                {
                    continue;
                }

                bool canAttemptBulkCopy = task.SyncMode != SyncMode.IncrementalUpsert
                    && target.Options.TrustedForLocalInfile
                    && capability.LocalInfileSupported;

                if (canAttemptBulkCopy)
                {
                    bool bulkSucceeded = await TryWriteBatchViaBulkCopyAsync(conn, target, writeTableSql, batch, warnings, ct);
                    if (!bulkSucceeded)
                    {
                        // 云 RDS 拦截了 LOCAL INFILE（错误码 3948 / 1148），缓存已降级，当前内存批次立即无缝切换多行参数化 INSERT
                        capability = capability with { LocalInfileSupported = false };
                        _capabilityCache[target.DataSourceId] = capability;
                        strategyUsed = "MySqlMultiRowInsertFallback";
                        await WriteBatchMultiRowAsync(conn, target, task, targetSchema, writeTableSql, batch, capability, ct);
                    }
                    else
                    {
                        strategyUsed = "MySqlBulkCopyLocalInfile";
                    }
                }
                else
                {
                    await WriteBatchMultiRowAsync(conn, target, task, targetSchema, writeTableSql, batch, capability, ct);
                }

                totalRows += batch.RowCount;
                totalBatches++;
                onProgress?.Invoke(new SyncBatchProgress
                {
                    BatchSequence = batch.BatchSequence,
                    BatchRows = batch.RowCount,
                    CumulativeRowsWritten = totalRows,
                    EstimatedBatchBytes = batch.EstimatedBytes,
                    TimestampUtc = DateTime.UtcNow
                });
            }

            if (stagingTableName is not null)
            {
                string backupTableName = BuildBoundedTempTableName(targetSchema.TableName, "__old_");
                string backupTableSql = FormatTable(effectiveDb, backupTableName);

                // MySQL 多表 RENAME TABLE 在元数据锁保护下属于单步原子切换，目标表零真空期
                await ExecuteNonQueryAsync(
                    conn,
                    $"RENAME TABLE {liveTableSql} TO {backupTableSql}, {writeTableSql} TO {liveTableSql};",
                    target.EffectiveCommandTimeoutSeconds,
                    ct);
                await ExecuteNonQueryAsync(conn, $"DROP TABLE IF EXISTS {backupTableSql};", target.EffectiveCommandTimeoutSeconds, ct);
            }

            long? reseededTo = await CalibrateAutoIncrementAsync(conn, liveTableSql, targetSchema, target.EffectiveCommandTimeoutSeconds, ct);

            return new TargetWriteSummary
            {
                RowsWritten = totalRows,
                BatchesProcessed = totalBatches,
                AutoIncrementReseededTo = reseededTo,
                AdaptiveStrategyUsed = strategyUsed,
                Warnings = warnings
            };
        }
        catch
        {
            if (stagingTableName is not null)
            {
                try
                {
                    await ExecuteNonQueryAsync(conn, $"DROP TABLE IF EXISTS {writeTableSql};", target.EffectiveCommandTimeoutSeconds, CancellationToken.None);
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogWarning(cleanupEx, "清理失败的 MySQL 影子表 {StagingTable} 时发生非致命异常。", writeTableSql);
                }
            }
            throw;
        }
    }

    private async Task<bool> TryWriteBatchViaBulkCopyAsync(
        MySqlConnection conn,
        ResolvedConnectionContext target,
        string writeTableSql,
        RowBatch batch,
        List<string> warnings,
        CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var bulkCopy = new MySqlBulkCopy(conn, tx)
            {
                DestinationTableName = writeTableSql,
                BulkCopyTimeout = target.EffectiveCommandTimeoutSeconds
            };

            // MySqlBulkCopy 将 DestinationColumn 原样拼入 LOAD DATA LOCAL INFILE 列清单，必须反引号转义以兼容 order/group/key 等保留字列名
            foreach (var mapping in BuildBulkCopyColumnMappings(batch.Columns))
            {
                bulkCopy.ColumnMappings.Add(mapping);
            }

            await using var batchReader = new RowBatchDbDataReader(batch);
            await bulkCopy.WriteToServerAsync(batchReader, ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (MySqlException ex) when (ex.Number is 3948 or 1148)
        {
            // 3948: ER_OPT_LOCAL_INFILE_REJECTED; 1148: ER_NOT_ALLOWED_COMMAND（云 RDS 代理或服务端禁用 LOCAL INFILE）
            try { await tx.RollbackAsync(ct); } catch { /* 忽略回滚次生异常 */ }

            string msg = $"MySQL 服务端拒绝 LOCAL INFILE（错误码 {ex.Number}），已自动降级为参数化多行 INSERT 并缓存 15 分钟。";
            _logger.LogWarning("数据源 {DataSource}: {Message}", target, msg);
            warnings.Add(msg);
            return false;
        }
    }

    /// <summary>
    /// 构造带反引号安全转义目标列名的 <see cref="MySqlBulkCopyColumnMapping"/> 集合。
    /// </summary>
    internal static List<MySqlBulkCopyColumnMapping> BuildBulkCopyColumnMappings(IReadOnlyList<ColumnSchema> columns)
    {
        var mappings = new List<MySqlBulkCopyColumnMapping>(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            mappings.Add(new MySqlBulkCopyColumnMapping(i, QuoteIdentifier(columns[i].Name)));
        }

        return mappings;
    }

    private static async Task WriteBatchMultiRowAsync(
        MySqlConnection conn,
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema targetSchema,
        string writeTableSql,
        RowBatch batch,
        CachedMySqlCapability capability,
        CancellationToken ct)
    {
        int colCount = batch.Columns.Count;
        if (colCount == 0)
        {
            throw new InvalidOperationException("批次列定义为空，无法生成 MySQL INSERT 语句。");
        }

        // MySQL 预编译占位符硬上限为 uint16 (65,535)，按 60,000 / 列数留足安全余量，避免 Error 1390；
        // 同时按 min(4 MiB, 0.5 * max_allowed_packet) 控制单包字节数，避免 Error 1153。
        int maxRowsPerStmt = Math.Max(1, Math.Min(batch.RowCount, 60_000 / colCount));
        long maxBytesPerStmt = Math.Max(64 * 1024L, Math.Min(FourMegabytes, capability.MaxAllowedPacket / 2));

        string columnListSql = string.Join(", ", batch.Columns.Select(c => QuoteIdentifier(c.Name)));
        string? upsertTailSql = task.SyncMode == SyncMode.IncrementalUpsert
            ? BuildUpsertClause(batch.Columns, task, targetSchema, capability.SupportsInsertRowAlias)
            : null;

        await using var tx = await conn.BeginTransactionAsync(ct);

        int rowIndex = 0;
        while (rowIndex < batch.RowCount)
        {
            int chunkStart = rowIndex;
            long chunkBytes = 256;

            while (rowIndex < batch.RowCount && (rowIndex - chunkStart) < maxRowsPerStmt)
            {
                long rowBytes = EstimateRowPacketBytes(batch.Rows[rowIndex]);
                if (rowIndex > chunkStart && chunkBytes + rowBytes > maxBytesPerStmt)
                {
                    break;
                }

                chunkBytes += rowBytes;
                rowIndex++;
            }

            await ExecuteMultiRowChunkAsync(
                conn,
                tx,
                writeTableSql,
                columnListSql,
                upsertTailSql,
                batch.Rows,
                chunkStart,
                rowIndex - chunkStart,
                colCount,
                target.EffectiveCommandTimeoutSeconds,
                ct);
        }

        await tx.CommitAsync(ct);
    }

    private static async Task ExecuteMultiRowChunkAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        string writeTableSql,
        string columnListSql,
        string? upsertTailSql,
        IReadOnlyList<object?[]> rows,
        int startIndex,
        int count,
        int colCount,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var sql = new StringBuilder(256 + (count * colCount * 6));
        sql.Append("INSERT INTO ").Append(writeTableSql).Append(" (").Append(columnListSql).Append(") VALUES ");

        await using var cmd = new MySqlCommand { Connection = conn, Transaction = tx, CommandTimeout = timeoutSeconds };
        int paramIdx = 0;

        for (int r = 0; r < count; r++)
        {
            if (r > 0) sql.Append(", ");
            sql.Append('(');

            object?[] row = rows[startIndex + r];
            for (int c = 0; c < colCount; c++)
            {
                if (c > 0) sql.Append(',');
                string pName = $"@p{paramIdx++}";
                sql.Append(pName);
                cmd.Parameters.AddWithValue(pName, NormalizeMySqlCellValue(row[c]));
            }

            sql.Append(')');
        }

        if (!string.IsNullOrEmpty(upsertTailSql))
        {
            sql.Append(' ').Append(upsertTailSql);
        }

        sql.Append(';');
        cmd.CommandText = sql.ToString();
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string BuildUpsertClause(
        IReadOnlyList<ColumnSchema> batchColumns,
        SyncTableTask task,
        TableSchema targetSchema,
        bool supportsRowAlias)
    {
        var keySet = new HashSet<string>(targetSchema.PrimaryKeyColumns.Select(k => k.Name), StringComparer.OrdinalIgnoreCase);
        foreach (string logicalKey in task.LogicalKeyColumns)
        {
            keySet.Add(logicalKey);
            var mapped = task.ColumnMappings.FirstOrDefault(m =>
                m.IsIncluded && string.Equals(m.SourceColumn, logicalKey, StringComparison.OrdinalIgnoreCase));
            if (mapped is not null && !string.IsNullOrWhiteSpace(mapped.TargetColumn))
            {
                keySet.Add(mapped.TargetColumn);
            }
        }

        var updateCols = batchColumns.Where(c => !keySet.Contains(c.Name)).ToList();
        if (updateCols.Count == 0)
        {
            // 若全表均为联合主键列，使用首列幂等自赋值避免空 UPDATE 语法错误且不吞掉其它约束异常
            updateCols.Add(batchColumns[0]);
        }

        // MySQL 8.0.20+ 废弃了 VALUES(col) 函数，推荐使用 AS new_row 别名；MySQL 5.7 / MariaDB 回退使用 VALUES(col)
        if (supportsRowAlias)
        {
            string assignments = string.Join(", ", updateCols.Select(c =>
            {
                string q = QuoteIdentifier(c.Name);
                return $"{q} = new_row.{q}";
            }));
            return $"AS new_row ON DUPLICATE KEY UPDATE {assignments}";
        }
        else
        {
            string assignments = string.Join(", ", updateCols.Select(c =>
            {
                string q = QuoteIdentifier(c.Name);
                return $"{q} = VALUES({q})";
            }));
            return $"ON DUPLICATE KEY UPDATE {assignments}";
        }
    }

    private async Task<long?> CalibrateAutoIncrementAsync(
        MySqlConnection conn,
        string liveTableSql,
        TableSchema targetSchema,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var autoCol = targetSchema.AutoIncrementColumn;
        if (autoCol is null)
        {
            return null;
        }

        string maxSql = $"SELECT MAX({QuoteIdentifier(autoCol.Name)}) FROM {liveTableSql};";
        await using var maxCmd = new MySqlCommand(maxSql, conn) { CommandTimeout = timeoutSeconds };
        object? maxObj = await maxCmd.ExecuteScalarAsync(ct);

        // 空表重置为 1；存在 ID = 0 时重置为 1；存在正整数 ID = N 时重置为 N + 1
        long nextSeed = maxObj is null or DBNull
            ? 1L
            : Math.Max(1L, checked(Convert.ToInt64(maxObj, CultureInfo.InvariantCulture) + 1L));

        await ExecuteNonQueryAsync(conn, $"ALTER TABLE {liveTableSql} AUTO_INCREMENT = {nextSeed};", timeoutSeconds, ct);
        return nextSeed;
    }

    private async Task<CachedMySqlCapability> GetOrProbeCapabilityAsync(
        MySqlConnection conn,
        ResolvedConnectionContext target,
        CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        if (_capabilityCache.TryGetValue(target.DataSourceId, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached;
        }

        if (_capabilityCache.Count >= MaxCacheEntries)
        {
            foreach (var kvp in _capabilityCache)
            {
                if (kvp.Value.ExpiresAtUtc <= now)
                {
                    _capabilityCache.TryRemove(kvp.Key, out _);
                }
            }
        }

        bool localInfileOn = false;
        long maxPacket = DefaultMaxAllowedPacket;

        try
        {
            await using var cmd = new MySqlCommand("SELECT @@GLOBAL.local_infile, @@GLOBAL.max_allowed_packet;", conn)
            {
                CommandTimeout = target.EffectiveCommandTimeoutSeconds
            };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0))
                {
                    string rawFlag = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "0";
                    localInfileOn = rawFlag.Equals("1", StringComparison.OrdinalIgnoreCase)
                        || rawFlag.Equals("ON", StringComparison.OrdinalIgnoreCase)
                        || rawFlag.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
                }

                if (!reader.IsDBNull(1))
                {
                    long parsedPacket = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                    if (parsedPacket > 0) maxPacket = parsedPacket;
                }
            }
        }
        catch (MySqlException ex)
        {
            _logger.LogDebug(ex, "探测 MySQL 全局参数失败，将使用保守包大小与参数化多行写入。");
        }

        var probed = new CachedMySqlCapability(
            LocalInfileSupported: target.Options.TrustedForLocalInfile && localInfileOn,
            MaxAllowedPacket: maxPacket,
            SupportsInsertRowAlias: SupportsMySql8020RowAlias(conn.ServerVersion),
            ExpiresAtUtc: now.Add(CapabilityCacheTtl));

        _capabilityCache[target.DataSourceId] = probed;
        return probed;
    }

    private static bool SupportsMySql8020RowAlias(string serverVersion)
    {
        if (string.IsNullOrWhiteSpace(serverVersion) || serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int dashIdx = serverVersion.IndexOf('-');
        string cleanVer = dashIdx > 0 ? serverVersion[..dashIdx] : serverVersion;
        return Version.TryParse(cleanVer, out var parsed) && parsed >= new Version(8, 0, 20);
    }

    private static string ResolveInitialStrategyName(ResolvedConnectionContext target, SyncTableTask task, CachedMySqlCapability cap) =>
        task.SyncMode == SyncMode.IncrementalUpsert
            ? "MySqlMultiRowUpsert"
            : (target.Options.TrustedForLocalInfile && cap.LocalInfileSupported ? "MySqlBulkCopyLocalInfile" : "MySqlMultiRowInsert");

    private static async Task ExecuteNonQueryAsync(MySqlConnection conn, string sql, int timeoutSeconds, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static long EstimateRowPacketBytes(object?[] row)
    {
        long bytes = 16;
        for (int i = 0; i < row.Length; i++)
        {
            bytes += row[i] switch
            {
                null => 5,
                string s => 8 + (s.Length * 3L),
                byte[] b => 8 + (b.Length * 2L),
                _ => 24
            };
        }
        return bytes;
    }

    private static string ResolveDatabaseName(ResolvedConnectionContext target, string? schemaOverride)
    {
        string db = !string.IsNullOrWhiteSpace(schemaOverride)
            ? schemaOverride
            : (!string.IsNullOrWhiteSpace(target.DefaultSchema) ? target.DefaultSchema : target.DatabaseName);
        return db;
    }

    private static string FormatTable(string? dbName, string tableName) =>
        string.IsNullOrWhiteSpace(dbName)
            ? QuoteIdentifier(tableName)
            : $"{QuoteIdentifier(dbName)}.{QuoteIdentifier(tableName)}";

    private static string BuildBoundedTempTableName(string baseTableName, string infix) =>
        SqlDialectHelper.BuildBoundedTableName(baseTableName, infix, maxUtf8Bytes: 64);

    private static object NormalizeMySqlCellValue(object? raw) => raw switch
    {
        null or DBNull => DBNull.Value,
        DateTimeOffset dto => dto.UtcDateTime,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        TimeOnly t => t.ToTimeSpan(),
        _ => raw
    };

    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"非法的 MySQL 标识符: '{identifier}'。", nameof(identifier));
        }
        return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
    }

    private sealed record CachedMySqlCapability(
        bool LocalInfileSupported,
        long MaxAllowedPacket,
        bool SupportsInsertRowAlias,
        DateTime ExpiresAtUtc);

    /// <summary>
    /// 供 <see cref="MySqlBulkCopy"/> 零额外行分配流式读取 <see cref="RowBatch"/> 的轻量级内部只进读取器。
    /// 自动将 <see cref="DateTimeOffset"/> 归一化为 UTC <see cref="DateTime"/>，避免跨库写入 MySQL 时触发类型强转异常。
    /// </summary>
    internal sealed class RowBatchDbDataReader(RowBatch batch) : DbDataReader
    {
        private int _index = -1;
        private bool _closed;

        public override int FieldCount => batch.Columns.Count;
        public override bool HasRows => batch.RowCount > 0;
        public override bool IsClosed => _closed;
        public override int Depth => 0;
        public override int RecordsAffected => -1;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override bool Read() => ++_index < batch.RowCount;
        public override bool NextResult() => false;
        public override void Close() => _closed = true;

        public override object GetValue(int ordinal) => NormalizeMySqlCellValue(batch.Rows[_index][ordinal]);
        public override bool IsDBNull(int ordinal) => batch.Rows[_index][ordinal] is null or DBNull;
        public override string GetName(int ordinal) => batch.Columns[ordinal].Name;
        public override string GetDataTypeName(int ordinal) => batch.Columns[ordinal].NativeType;
        public override Type GetFieldType(int ordinal) => typeof(object);

        public override int GetOrdinal(string name)
        {
            for (int i = 0; i < batch.Columns.Count; i++)
            {
                if (string.Equals(batch.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            throw new IndexOutOfRangeException($"未找到列名 '{name}'。");
        }

        public override int GetValues(object[] values)
        {
            int copyCount = Math.Min(values.Length, FieldCount);
            for (int i = 0; i < copyCount; i++) values[i] = GetValue(i);
            return copyCount;
        }

        public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override DateTime GetDateTime(int ordinal) => GetValue(ordinal) switch
        {
            DateTime dt => dt,
            DateTimeOffset dto => dto.UtcDateTime,
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            var other => Convert.ToDateTime(other, CultureInfo.InvariantCulture)
        };
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override Guid GetGuid(int ordinal) => GetValue(ordinal) switch
        {
            Guid g => g,
            string s => Guid.Parse(s),
            var other => (Guid)other
        };
        public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override string GetString(int ordinal) => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);
    }
}
