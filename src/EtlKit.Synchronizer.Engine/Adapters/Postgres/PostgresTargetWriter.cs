using System.Globalization;
using System.Text;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace EtlKit.Synchronizer.Engine.Adapters.Postgres;

/// <summary>
/// PostgreSQL 高吞吐目标批量写入器：
/// 统一采用 <see cref="NpgsqlBinaryImporter"/>（<c>COPY ... FROM STDIN (FORMAT BINARY)</c>）强类型二进制流式导入，
/// 全量覆盖走影子表原子置换，增量 Upsert 走临时表 + <c>OVERRIDING SYSTEM VALUE ... ON CONFLICT DO UPDATE</c>，
/// 并在提交后使用三参数 <c>setval</c> 安全校准序列高水位。
/// </summary>
public sealed class PostgresTargetWriter : IDbTargetWriter
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<PostgresTargetWriter> _logger;

    /// <summary>
    /// 初始化 <see cref="PostgresTargetWriter"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public PostgresTargetWriter(
        IConnectionStringGuard connectionStringGuard,
        ILogger<PostgresTargetWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前写入器负责的数据库引擎（<see cref="DbEngine.Postgres"/>）。</summary>
    public DbEngine Engine => DbEngine.Postgres;

    /// <summary>将归一化后的微批次流写入 PostgreSQL 目标表，并在提交后校准序列高水位。</summary>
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
            ? (string.IsNullOrWhiteSpace(target.DefaultSchema) ? (targetSchema.SchemaName ?? "public") : target.DefaultSchema)
            : task.TargetSchema;

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(target));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        (long rowsWritten, int batchesProcessed, string strategy) = task.SyncMode switch
        {
            SyncMode.FullOverwrite => await WriteFullOverwriteViaStagingAsync(conn, target, schemaName, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            SyncMode.IncrementalAppend => await WriteIncrementalAppendAsync(conn, target, schemaName, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            SyncMode.IncrementalUpsert => await WriteIncrementalUpsertAsync(conn, target, task, schemaName, targetSchema, batches, onProgress, ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(task), task.SyncMode, "不支持的同步模式。")
        };

        long? reseededTo = await CalibrateSequenceAsync(conn, target, schemaName, targetSchema, ct).ConfigureAwait(false);

        return new TargetWriteSummary
        {
            RowsWritten = rowsWritten,
            BatchesProcessed = batchesProcessed,
            AutoIncrementReseededTo = reseededTo,
            AdaptiveStrategyUsed = strategy
        };
    }

    private async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteFullOverwriteViaStagingAsync(
        NpgsqlConnection conn,
        ResolvedConnectionContext target,
        string schemaName,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        // PostgreSQL NAMEDATALEN 默认上限为 63 字节，影子表名严格控制在 63 字符以内避免截断撞名
        string stagingName = SqlDialectHelper.BuildStagingTableName(targetSchema.TableName, maxIdentifierLength: 63);
        string quotedSchema = PostgresSchemaProvider.QuotePostgresIdentifier(schemaName);
        string qualifiedLive = $"{quotedSchema}.{PostgresSchemaProvider.QuotePostgresIdentifier(targetSchema.TableName)}";
        string qualifiedStaging = $"{quotedSchema}.{PostgresSchemaProvider.QuotePostgresIdentifier(stagingName)}";

        await ExecuteSqlAsync(
            conn,
            null,
            $"CREATE TABLE {qualifiedStaging} (LIKE {qualifiedLive} INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING IDENTITY INCLUDING INDEXES);",
            target.EffectiveCommandTimeoutSeconds,
            ct).ConfigureAwait(false);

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

                await BinaryCopyBatchAsync(conn, qualifiedStaging, batch, targetSchema, ct).ConfigureAwait(false);
                totalRows += batch.RowCount;
                batchCount++;
                ReportProgress(onProgress, batch, totalRows);
            }

            // PostgreSQL 支持完全事务化的 DDL：在单事务内转移旧 SERIAL 序列归属、删除旧表并原子重命名影子表上线
            await using var swapTx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (targetSchema.AutoIncrementColumn is { } idCol)
            {
                await ReassignOwnedSerialSequenceIfAnyAsync(conn, swapTx, qualifiedLive, qualifiedStaging, idCol.Name, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            }

            await ExecuteSqlAsync(conn, swapTx, $"DROP TABLE {qualifiedLive};", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            await ExecuteSqlAsync(conn, swapTx, $"ALTER TABLE {qualifiedStaging} RENAME TO {PostgresSchemaProvider.QuotePostgresIdentifier(targetSchema.TableName)};", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            await swapTx.CommitAsync(ct).ConfigureAwait(false);
            return (totalRows, batchCount, "NpgsqlBinaryCopy:StagingSwap");
        }
        catch
        {
            try
            {
                await ExecuteSqlAsync(conn, null, $"DROP TABLE IF EXISTS {qualifiedStaging};", 30, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "清理 PostgreSQL 失败影子表 {StagingTable} 时发生异常", qualifiedStaging);
            }

            throw;
        }
    }

    private static async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalAppendAsync(
        NpgsqlConnection conn,
        ResolvedConnectionContext target,
        string schemaName,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        string qualifiedLive = $"{PostgresSchemaProvider.QuotePostgresIdentifier(schemaName)}.{PostgresSchemaProvider.QuotePostgresIdentifier(targetSchema.TableName)}";
        long totalRows = 0;
        int batchCount = 0;

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var batch in batches.ConfigureAwait(false))
        {
            if (batch.RowCount == 0)
            {
                continue;
            }

            await BinaryCopyBatchAsync(conn, qualifiedLive, batch, targetSchema, ct).ConfigureAwait(false);
            totalRows += batch.RowCount;
            batchCount++;
            ReportProgress(onProgress, batch, totalRows);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (totalRows, batchCount, "NpgsqlBinaryCopy:Append");
    }

    private static async Task<(long RowsWritten, int BatchesProcessed, string Strategy)> WriteIncrementalUpsertAsync(
        NpgsqlConnection conn,
        ResolvedConnectionContext target,
        SyncTableTask task,
        string schemaName,
        TableSchema targetSchema,
        IAsyncEnumerable<RowBatch> batches,
        Action<SyncBatchProgress>? onProgress,
        CancellationToken ct)
    {
        var keyColumns = SqlDialectHelper.ResolveEffectiveTargetKeyColumns(task, targetSchema);
        string qualifiedLive = $"{PostgresSchemaProvider.QuotePostgresIdentifier(schemaName)}.{PostgresSchemaProvider.QuotePostgresIdentifier(targetSchema.TableName)}";
        string quotedTemp = PostgresSchemaProvider.QuotePostgresIdentifier($"stg_{Guid.NewGuid().ToString("N")[..8]}");

        long totalRows = 0;
        int batchCount = 0;
        bool tempInitialized = false;
        string? upsertSql = null;
        string? deleteByLogicalKeySql = null;

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await foreach (var batch in batches.ConfigureAwait(false))
        {
            if (batch.RowCount == 0)
            {
                continue;
            }

            if (!tempInitialized)
            {
                var exactMap = targetSchema.Columns.ToDictionary(c => c.Name, c => c.Name, StringComparer.OrdinalIgnoreCase);
                var batchColNames = batch.Columns.Select(c => exactMap.TryGetValue(c.Name, out string? actual) ? actual : c.Name).ToList();

                // 仅按映射列构造临时表（严禁使用 LIKE live 复制全部非空约束而遗漏 INCLUDING DEFAULTS，导致裁剪列时报错）
                await ExecuteSqlAsync(
                    conn,
                    tx,
                    BuildUpsertTempTableSql(qualifiedLive, quotedTemp, batchColNames),
                    target.EffectiveCommandTimeoutSeconds,
                    ct).ConfigureAwait(false);

                if (targetSchema.HasPrimaryKey)
                {
                    upsertSql = BuildOnConflictUpsertSql(qualifiedLive, quotedTemp, batchColNames, keyColumns);
                }
                else
                {
                    // 当既有目标表缺少物理唯一约束而使用 LogicalKeyColumns 时，避免 ON CONFLICT 报 42P10，改为集合式 DELETE + INSERT
                    (deleteByLogicalKeySql, upsertSql) = BuildLogicalKeyReplaceSql(qualifiedLive, quotedTemp, batchColNames, keyColumns);
                }

                tempInitialized = true;
            }
            else
            {
                await ExecuteSqlAsync(conn, tx, $"TRUNCATE TABLE {quotedTemp};", target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            }

            await BinaryCopyBatchAsync(conn, quotedTemp, batch, targetSchema, ct).ConfigureAwait(false);
            if (deleteByLogicalKeySql is not null)
            {
                await ExecuteSqlAsync(conn, tx, deleteByLogicalKeySql, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            }

            await ExecuteSqlAsync(conn, tx, upsertSql!, target.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
            totalRows += batch.RowCount;
            batchCount++;
            ReportProgress(onProgress, batch, totalRows);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (totalRows, batchCount, "NpgsqlBinaryCopy:TempTableUpsert");
    }

    private static async Task BinaryCopyBatchAsync(
        NpgsqlConnection conn,
        string qualifiedDestination,
        RowBatch batch,
        TableSchema targetSchema,
        CancellationToken ct)
    {
        var targetColByName = targetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var resolvedCols = batch.Columns.Select(c => targetColByName.TryGetValue(c.Name, out var tc) ? tc : c).ToArray();
        var npgsqlTypes = resolvedCols.Select(ResolveNpgsqlDbType).ToArray();
        string quotedCols = string.Join(", ", resolvedCols.Select(c => PostgresSchemaProvider.QuotePostgresIdentifier(c.Name)));

        // NpgsqlBinaryImporter 若未调用 CompleteAsync 即被 Dispose 会自动中止并回滚本次 COPY
        await using var importer = await conn.BeginBinaryImportAsync($"COPY {qualifiedDestination} ({quotedCols}) FROM STDIN (FORMAT BINARY)", ct).ConfigureAwait(false);
        for (int r = 0; r < batch.RowCount; r++)
        {
            await importer.StartRowAsync(ct).ConfigureAwait(false);
            object?[] row = batch.Rows[r];
            for (int c = 0; c < resolvedCols.Length; c++)
            {
                // 二进制 COPY 协议对空值必须显式调用 WriteNullAsync，否则传入 null 会报未知 OID 0 错误
                if (row[c] is null or DBNull)
                {
                    await importer.WriteNullAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await WriteTypedCellAsync(importer, row[c]!, npgsqlTypes[c], ct).ConfigureAwait(false);
                }
            }
        }

        await importer.CompleteAsync(ct).ConfigureAwait(false);
    }

    private static Task WriteTypedCellAsync(NpgsqlBinaryImporter importer, object value, NpgsqlDbType dbType, CancellationToken ct) => dbType switch
    {
        NpgsqlDbType.Boolean => importer.WriteAsync(value is bool b ? b : Convert.ToBoolean(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Smallint => importer.WriteAsync(value is short s ? s : Convert.ToInt16(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Integer => importer.WriteAsync(value is int i ? i : Convert.ToInt32(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Bigint => importer.WriteAsync(value is long l ? l : Convert.ToInt64(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Real => importer.WriteAsync(value is float f ? f : Convert.ToSingle(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Double => importer.WriteAsync(value is double d ? d : Convert.ToDouble(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Numeric => importer.WriteAsync(value is decimal dec ? dec : Convert.ToDecimal(value, CultureInfo.InvariantCulture), dbType, ct),
        NpgsqlDbType.Bytea => importer.WriteAsync(CoerceToByteArray(value), dbType, ct),
        NpgsqlDbType.Date => importer.WriteAsync(value is DateOnly dtOnly ? dtOnly : DateOnly.FromDateTime(Convert.ToDateTime(value, CultureInfo.InvariantCulture)), dbType, ct),
        NpgsqlDbType.Time => importer.WriteAsync(CoerceToTimeOnly(value), dbType, ct),
        NpgsqlDbType.TimeTz => importer.WriteAsync(CoerceToTimeTz(value), dbType, ct),
        NpgsqlDbType.Timestamp => importer.WriteAsync(EnsureDateTimeKind(value, DateTimeKind.Unspecified), dbType, ct),
        NpgsqlDbType.TimestampTz => importer.WriteAsync(EnsureDateTimeKind(value, DateTimeKind.Utc), dbType, ct),
        NpgsqlDbType.Uuid => importer.WriteAsync(value is Guid g ? g : Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!), dbType, ct),
        _ => importer.WriteAsync(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, dbType, ct)
    };

    /// <summary>
    /// 兼容二进制数组及来自 Doris/Oracle 文本通道的 Base64 / 十六进制字符串，转换为 PostgreSQL <c>BYTEA</c> 所需的 <see cref="byte"/>[]。
    /// </summary>
    internal static byte[] CoerceToByteArray(object value) => value switch
    {
        byte[] bytes => bytes,
        ReadOnlyMemory<byte> memory => memory.ToArray(),
        string s when s.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase) => Convert.FromHexString(s.Trim()[2..]),
        string s => Convert.FromBase64String(s.Trim()),
        _ => throw new InvalidCastException($"无法将类型 '{value.GetType().Name}' 转换为 PostgreSQL BYTEA 字节数组。")
    };

    /// <summary>
    /// 兼容 <see cref="TimeOnly"/>、<see cref="TimeSpan"/>、<see cref="DateTimeOffset"/> 及跨库文本时间格式，转换为 PostgreSQL <c>TIME</c> 所需的 <see cref="TimeOnly"/>。
    /// </summary>
    internal static TimeOnly CoerceToTimeOnly(object value) => value switch
    {
        TimeOnly tmOnly => tmOnly,
        TimeSpan ts => TimeOnly.FromTimeSpan(ts),
        DateTime dt => TimeOnly.FromDateTime(dt),
        DateTimeOffset dto => TimeOnly.FromDateTime(dto.UtcDateTime),
        string s => TimeOnly.TryParse(s.Trim(), CultureInfo.InvariantCulture, out TimeOnly parsed)
            ? parsed
            : TimeOnly.FromTimeSpan(TimeSpan.Parse(s.Trim(), CultureInfo.InvariantCulture)),
        _ => TimeOnly.FromTimeSpan((TimeSpan)value)
    };

    /// <summary>
    /// 兼容 <see cref="DateTimeOffset"/>、<see cref="TimeOnly"/>、<see cref="TimeSpan"/> 及字符串，转换为 PostgreSQL <c>TIMETZ</c> 所需的 <see cref="DateTimeOffset"/>。
    /// </summary>
    internal static DateTimeOffset CoerceToTimeTz(object value) => value switch
    {
        DateTimeOffset dto => dto,
        TimeOnly tmOnly => new DateTimeOffset(DateOnly.MinValue.ToDateTime(tmOnly, DateTimeKind.Utc)),
        TimeSpan ts => new DateTimeOffset(DateOnly.MinValue.ToDateTime(TimeOnly.FromTimeSpan(ts), DateTimeKind.Utc)),
        string s => DateTimeOffset.Parse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
        _ => new DateTimeOffset(EnsureDateTimeKind(value, DateTimeKind.Utc))
    };

    private static DateTime EnsureDateTimeKind(object value, DateTimeKind requiredKind)
    {
        DateTime dt = value switch
        {
            DateTime d => d,
            DateTimeOffset dto => dto.UtcDateTime,
            _ => Convert.ToDateTime(value, CultureInfo.InvariantCulture)
        };

        return dt.Kind == requiredKind
            ? dt
            : (requiredKind == DateTimeKind.Utc && dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, requiredKind));
    }

    private static NpgsqlDbType ResolveNpgsqlDbType(ColumnSchema col)
    {
        string native = col.NativeType.ToLowerInvariant();
        if (native.Contains("jsonb", StringComparison.Ordinal)) return NpgsqlDbType.Jsonb;
        if (native == "json") return NpgsqlDbType.Json;
        if (native.StartsWith("timetz", StringComparison.Ordinal) || native.Contains("time with time zone", StringComparison.Ordinal)) return NpgsqlDbType.TimeTz;
        if (native.StartsWith("character(", StringComparison.Ordinal) || native.StartsWith("char(", StringComparison.Ordinal)) return NpgsqlDbType.Char;
        if (native.StartsWith("character varying", StringComparison.Ordinal) || native.StartsWith("varchar", StringComparison.Ordinal)) return NpgsqlDbType.Varchar;

        return col.CanonicalType switch
        {
            CanonicalDataType.Boolean => NpgsqlDbType.Boolean,
            CanonicalDataType.Int16 => NpgsqlDbType.Smallint,
            CanonicalDataType.Int32 => NpgsqlDbType.Integer,
            CanonicalDataType.Int64 => NpgsqlDbType.Bigint,
            CanonicalDataType.Float => NpgsqlDbType.Real,
            CanonicalDataType.Double => NpgsqlDbType.Double,
            CanonicalDataType.Decimal or CanonicalDataType.Int128 => NpgsqlDbType.Numeric,
            CanonicalDataType.Bytes => NpgsqlDbType.Bytea,
            CanonicalDataType.DateOnly => NpgsqlDbType.Date,
            CanonicalDataType.TimeOnly => NpgsqlDbType.Time,
            CanonicalDataType.DateTimeUnspecified => NpgsqlDbType.Timestamp,
            CanonicalDataType.DateTimeUtc => NpgsqlDbType.TimestampTz,
            CanonicalDataType.Guid => NpgsqlDbType.Uuid,
            CanonicalDataType.Json => NpgsqlDbType.Jsonb,
            _ => NpgsqlDbType.Text
        };
    }

    /// <summary>
    /// 构造仅包含当前映射列的 PostgreSQL Upsert 会话临时表建表语句，避免复制未映射列的 <c>NOT NULL</c> 约束却缺失默认值。
    /// </summary>
    internal static string BuildUpsertTempTableSql(string qualifiedLive, string quotedTemp, IReadOnlyList<string> batchColumns)
    {
        string projectedCols = string.Join(", ", batchColumns.Select(PostgresSchemaProvider.QuotePostgresIdentifier));
        return $"CREATE TEMP TABLE {quotedTemp} ON COMMIT DROP AS SELECT {projectedCols} FROM {qualifiedLive} WHERE FALSE;";
    }

    private static string BuildOnConflictUpsertSql(string qualifiedLive, string quotedTemp, IReadOnlyList<string> batchColumns, IReadOnlyList<string> keyColumns)
    {
        var keySet = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        string colsList = string.Join(", ", batchColumns.Select(PostgresSchemaProvider.QuotePostgresIdentifier));
        string conflictKeys = string.Join(", ", keyColumns.Select(PostgresSchemaProvider.QuotePostgresIdentifier));
        var updatable = batchColumns.Where(c => !keySet.Contains(c)).ToList();

        // OVERRIDING SYSTEM VALUE 允许直接将显式主键值写入 GENERATED ALWAYS AS IDENTITY 目标表
        var sb = new StringBuilder(512).Append($"INSERT INTO {qualifiedLive} ({colsList}) OVERRIDING SYSTEM VALUE SELECT {colsList} FROM {quotedTemp} ");
        if (updatable.Count == 0)
        {
            return sb.Append($"ON CONFLICT ({conflictKeys}) DO NOTHING;").ToString();
        }

        string updateSet = string.Join(", ", updatable.Select(c =>
        {
            string q = PostgresSchemaProvider.QuotePostgresIdentifier(c);
            return $"{q} = EXCLUDED.{q}";
        }));
        return sb.Append($"ON CONFLICT ({conflictKeys}) DO UPDATE SET {updateSet};").ToString();
    }

    private static (string DeleteSql, string InsertSql) BuildLogicalKeyReplaceSql(string qualifiedLive, string quotedTemp, IReadOnlyList<string> batchColumns, IReadOnlyList<string> keyColumns)
    {
        string joinCond = string.Join(" AND ", keyColumns.Select(k =>
        {
            string q = PostgresSchemaProvider.QuotePostgresIdentifier(k);
            return $"T.{q} = S.{q}";
        }));
        string colsList = string.Join(", ", batchColumns.Select(PostgresSchemaProvider.QuotePostgresIdentifier));
        return (
            $"DELETE FROM {qualifiedLive} AS T USING {quotedTemp} AS S WHERE {joinCond};",
            $"INSERT INTO {qualifiedLive} ({colsList}) OVERRIDING SYSTEM VALUE SELECT {colsList} FROM {quotedTemp};");
    }

    /// <summary>
    /// 构造三参数 <c>setval</c> 序列校准 SQL：
    /// 仅当 <c>MAX(id) &gt;= 1</c> 时执行 <c>setval(seq, MAX(id), true)</c>；空表或仅含 <c>ID &lt;= 0</c> 时执行 <c>setval(seq, 1, false)</c>，
    /// 彻底杜绝 <c>ID = 0</c> 触发 PostgreSQL 默认序列 <c>MINVALUE 1</c> 的 <c>22023</c> 越界异常。
    /// </summary>
    internal static string BuildCalibrateSequenceSql(string qualifiedLive, string quotedId) => $"""
            SELECT
                CASE WHEN MAX({quotedId}) IS NOT NULL AND MAX({quotedId}) >= 1 THEN setval(seq.seq_name, MAX({quotedId})::bigint, true)
                     ELSE setval(seq.seq_name, 1, false)
                END,
                MAX({quotedId})::bigint
            FROM (SELECT pg_get_serial_sequence(@regTable, @attName) AS seq_name) seq
            LEFT JOIN {qualifiedLive} ON TRUE
            WHERE seq.seq_name IS NOT NULL
            GROUP BY seq.seq_name;
            """;

    private static async Task<long?> CalibrateSequenceAsync(
        NpgsqlConnection conn,
        ResolvedConnectionContext target,
        string schemaName,
        TableSchema targetSchema,
        CancellationToken ct)
    {
        if (targetSchema.AutoIncrementColumn is not { } idCol)
        {
            return null;
        }

        string qualifiedLive = $"{PostgresSchemaProvider.QuotePostgresIdentifier(schemaName)}.{PostgresSchemaProvider.QuotePostgresIdentifier(targetSchema.TableName)}";
        string quotedId = PostgresSchemaProvider.QuotePostgresIdentifier(idCol.Name);

        string sql = BuildCalibrateSequenceSql(qualifiedLive, quotedId);

        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = target.EffectiveCommandTimeoutSeconds };
        cmd.Parameters.AddWithValue("@regTable", qualifiedLive);
        cmd.Parameters.AddWithValue("@attName", idCol.Name);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && !await reader.IsDBNullAsync(1, ct).ConfigureAwait(false)
            ? reader.GetInt64(1)
            : null;
    }

    private static async Task ReassignOwnedSerialSequenceIfAnyAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string qualifiedLive,
        string qualifiedStaging,
        string columnName,
        int timeoutSeconds,
        CancellationToken ct)
    {
        const string checkSql = """
            SELECT pg_get_serial_sequence(@liveTable, @colName)
            WHERE EXISTS (
                SELECT 1 FROM pg_catalog.pg_attribute a
                WHERE a.attrelid = @liveTable::regclass AND a.attname = @colName AND a.attidentity = ''
            );
            """;

        await using var cmd = new NpgsqlCommand(checkSql, conn, tx) { CommandTimeout = timeoutSeconds };
        cmd.Parameters.AddWithValue("@liveTable", qualifiedLive);
        cmd.Parameters.AddWithValue("@colName", columnName);
        string? seqName = Convert.ToString(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(seqName))
        {
            await ExecuteSqlAsync(conn, tx, $"ALTER SEQUENCE {seqName} OWNED BY {qualifiedStaging}.{PostgresSchemaProvider.QuotePostgresIdentifier(columnName)};", timeoutSeconds, ct).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteSqlAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, int timeoutSeconds, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = timeoutSeconds };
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
