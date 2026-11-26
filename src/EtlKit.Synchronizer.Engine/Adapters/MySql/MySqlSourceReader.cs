using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace EtlKit.Synchronizer.Engine.Adapters.MySql;

/// <summary>
/// MySQL 流式有界批次数据读取器。
/// 每次读取独立创建并释放 <see cref="MySqlConnection"/>，通过 <see cref="CommandBehavior.SequentialAccess"/> 顺序拉取行数据，
/// 并按行数与字节预算双阈值切分 <see cref="RowBatch"/>。
/// </summary>
public sealed class MySqlSourceReader : IDbSourceReader
{
    private static readonly Regex ForbiddenFilterPattern = new(
        @"(;|--|/\*|\*/|\b(?:DROP|DELETE|UPDATE|INSERT|TRUNCATE|ALTER|CREATE|GRANT|REVOKE|INTO\s+OUTFILE|LOAD_FILE)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<MySqlSourceReader> _logger;

    /// <summary>
    /// 初始化 <see cref="MySqlSourceReader"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">连接串安全构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public MySqlSourceReader(
        IConnectionStringGuard connectionStringGuard,
        ILogger<MySqlSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前读取器对应的数据库引擎（<see cref="DbEngine.MySql"/>）。</summary>
    public DbEngine Engine => DbEngine.MySql;

    /// <summary>
    /// 按任务批次大小、内存字节上限与参数化增量水位线从 MySQL 源表流式读取 <see cref="RowBatch"/> 序列。
    /// </summary>
    /// <param name="source">源库安全连接上下文。</param>
    /// <param name="task">单表同步任务定义。</param>
    /// <param name="sourceSchema">已探查的源表结构元数据。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>异步流式批次序列。</returns>
    public async IAsyncEnumerable<RowBatch> ReadBatchesAsync(
        ResolvedConnectionContext source,
        SyncTableTask task,
        TableSchema sourceSchema,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(sourceSchema);

        var selectedColumns = ResolveSelectedColumns(task, sourceSchema);
        if (selectedColumns.Count == 0)
        {
            throw new InvalidOperationException($"源表 '{sourceSchema.TableName}' 没有可用于读取的包含列。");
        }

        int batchRowCap = task.BatchSize > 0 ? task.BatchSize : source.EffectiveBatchSize;
        long batchByteCap = task.MaxBatchBytes > 0 ? task.MaxBatchBytes : SyncTableTask.DefaultMaxBatchBytes;

        string connStr = _connectionStringGuard.BuildSafeConnectionString(source);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        await using var cmd = BuildSelectCommand(conn, source, task, sourceSchema, selectedColumns);
        _logger.LogDebug("开始流式读取 MySQL 源表 {Table}（批次上限 {BatchSize} 行 / {MaxBytes} 字节）。",
            sourceSchema.TableName, batchRowCap, batchByteCap);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);

        int fieldCount = selectedColumns.Count;
        var rows = new List<object?[]>(Math.Min(batchRowCap, 4096));
        long currentBytes = 0;
        long batchSeq = 0;

        while (await reader.ReadAsync(ct))
        {
            var row = new object?[fieldCount];
            long rowBytes = 24 + (fieldCount * 8L);

            for (int i = 0; i < fieldCount; i++)
            {
                if (await reader.IsDBNullAsync(i, ct))
                {
                    row[i] = null;
                    continue;
                }

                object val = ReadColumnValue(reader, i, selectedColumns[i]);
                row[i] = val;
                rowBytes += EstimateValueBytes(val);
            }

            rows.Add(row);
            currentBytes += rowBytes;

            if (rows.Count >= batchRowCap || currentBytes >= batchByteCap)
            {
                yield return new RowBatch(selectedColumns, rows, ++batchSeq, currentBytes);
                rows = new List<object?[]>(Math.Min(batchRowCap, 4096));
                currentBytes = 0;
            }
        }

        if (rows.Count > 0)
        {
            yield return new RowBatch(selectedColumns, rows, ++batchSeq, currentBytes);
        }
    }

    private static MySqlCommand BuildSelectCommand(
        MySqlConnection conn,
        ResolvedConnectionContext source,
        SyncTableTask task,
        TableSchema sourceSchema,
        IReadOnlyList<ColumnSchema> selectedColumns)
    {
        var projections = new string[selectedColumns.Count];
        for (int i = 0; i < selectedColumns.Count; i++)
        {
            var col = selectedColumns[i];
            string quoted = QuoteMySqlIdentifier(col.Name);

            // 超出 .NET decimal 28 位精度上限的 DECIMAL(65,s) 或 BIGINT UNSIGNED 转为文本投影，防止驱动在 GetDecimal 时抛出溢出异常
            bool requiresTextCast = col.CanonicalType == CanonicalDataType.Int128
                || (col.CanonicalType == CanonicalDataType.Decimal && (col.Precision ?? 0) > 28);

            projections[i] = requiresTextCast
                ? $"CAST({quoted} AS CHAR) AS {quoted}"
                : quoted;
        }

        string effectiveDb = !string.IsNullOrWhiteSpace(task.SourceSchema)
            ? task.SourceSchema
            : (!string.IsNullOrWhiteSpace(sourceSchema.SchemaName) ? sourceSchema.SchemaName : source.DatabaseName);
        string formattedTable = string.IsNullOrWhiteSpace(effectiveDb)
            ? QuoteMySqlIdentifier(sourceSchema.TableName)
            : $"{QuoteMySqlIdentifier(effectiveDb)}.{QuoteMySqlIdentifier(sourceSchema.TableName)}";

        var sql = new StringBuilder();
        sql.Append("SELECT ").Append(string.Join(", ", projections)).Append(" FROM ").Append(formattedTable);

        var cmd = new MySqlCommand { Connection = conn, CommandTimeout = source.EffectiveCommandTimeoutSeconds };
        var predicates = new List<string>(2);

        if (!string.IsNullOrWhiteSpace(task.ParameterizedFilterSql))
        {
            ValidateFilterSql(task.ParameterizedFilterSql);
            predicates.Add($"({task.ParameterizedFilterSql})");
        }

        ColumnSchema? watermarkCol = null;
        if (!string.IsNullOrWhiteSpace(task.WatermarkColumn))
        {
            watermarkCol = sourceSchema.Columns.FirstOrDefault(
                c => string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"源表 '{sourceSchema.TableName}' 不存在水位线列 '{task.WatermarkColumn}'。");

            if (task.SyncMode != SyncMode.FullOverwrite && !string.IsNullOrWhiteSpace(task.LastWatermarkValue))
            {
                string quotedWatermark = QuoteMySqlIdentifier(watermarkCol.Name);
                predicates.Add($"{quotedWatermark} > @watermark");
                cmd.Parameters.AddWithValue("@watermark", CoerceWatermarkParameter(task.LastWatermarkValue, watermarkCol.CanonicalType));
            }
        }

        if (predicates.Count > 0)
        {
            sql.Append(" WHERE ").Append(string.Join(" AND ", predicates));
        }

        if (watermarkCol is not null && task.SyncMode != SyncMode.FullOverwrite)
        {
            sql.Append(" ORDER BY ").Append(QuoteMySqlIdentifier(watermarkCol.Name)).Append(" ASC");
        }

        sql.Append(';');
        cmd.CommandText = sql.ToString();
        return cmd;
    }

    private static object ReadColumnValue(MySqlDataReader reader, int ordinal, ColumnSchema column)
    {
        // SequentialAccess 模式下每列仅顺序读取一次
        object raw = reader.GetValue(ordinal);
        return column.CanonicalType switch
        {
            CanonicalDataType.Boolean when raw is sbyte sb => sb != 0,
            CanonicalDataType.Boolean when raw is byte b => b != 0,
            CanonicalDataType.Boolean when raw is ulong ul => ul != 0,
            CanonicalDataType.TimeOnly when raw is TimeSpan ts => TimeOnly.FromTimeSpan(ts),
            CanonicalDataType.DateOnly when raw is DateTime dt => DateOnly.FromDateTime(dt),
            _ => raw
        };
    }

    private static IReadOnlyList<ColumnSchema> ResolveSelectedColumns(SyncTableTask task, TableSchema sourceSchema)
    {
        if (task.ColumnMappings.Count == 0)
        {
            return sourceSchema.Columns;
        }

        var colMap = sourceSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var selected = new List<ColumnSchema>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mapping in task.ColumnMappings.Where(m => m.IsIncluded))
        {
            if (!colMap.TryGetValue(mapping.SourceColumn, out var schemaCol))
            {
                throw new InvalidOperationException($"列映射指定的源列 '{mapping.SourceColumn}' 在表 '{sourceSchema.TableName}' 中不存在。");
            }

            if (seen.Add(schemaCol.Name))
            {
                selected.Add(schemaCol);
            }
        }

        // 若增量任务配置了水位线列但未显式勾选在映射中，仍须从源端读取以便管道追踪高水位（RowNormalizer 会在写入前过滤未包含列）
        if (!string.IsNullOrWhiteSpace(task.WatermarkColumn)
            && colMap.TryGetValue(task.WatermarkColumn, out var wmCol)
            && seen.Add(wmCol.Name))
        {
            selected.Add(wmCol);
        }

        return selected;
    }

    private static object CoerceWatermarkParameter(string rawValue, CanonicalDataType canonicalType) => canonicalType switch
    {
        CanonicalDataType.Int16 => short.Parse(rawValue, CultureInfo.InvariantCulture),
        CanonicalDataType.Int32 => int.Parse(rawValue, CultureInfo.InvariantCulture),
        CanonicalDataType.Int64 => long.Parse(rawValue, CultureInfo.InvariantCulture),
        CanonicalDataType.Decimal => decimal.Parse(rawValue, CultureInfo.InvariantCulture),
        CanonicalDataType.DateOnly => DateOnly.Parse(rawValue, CultureInfo.InvariantCulture),
        CanonicalDataType.DateTimeUnspecified or CanonicalDataType.DateTimeUtc =>
            DateTime.Parse(rawValue, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        _ => rawValue
    };

    private static void ValidateFilterSql(string filterSql)
    {
        if (ForbiddenFilterPattern.IsMatch(filterSql))
        {
            throw new ArgumentException("ParameterizedFilterSql 包含多语句分号、注释符号或高危 DDL/DML 关键字，已被安全护栏拦截。", nameof(filterSql));
        }
    }

    private static string QuoteMySqlIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"非法的 MySQL 标识符: '{identifier}'。", nameof(identifier));
        }
        return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
    }

    private static long EstimateValueBytes(object value) => value switch
    {
        string s => 24 + (s.Length * 2L),
        byte[] b => 24 + b.Length,
        decimal or Guid or DateTimeOffset => 16,
        _ => 8
    };
}
