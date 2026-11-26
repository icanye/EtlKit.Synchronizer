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

namespace EtlKit.Synchronizer.Engine.Adapters.Doris;

/// <summary>
/// Apache Doris 流式有界批次读取器（经 FE MySQL 协议端口 <c>:9030</c> 顺序读取）。
/// 针对 Doris <c>LARGEINT</c>（128 位整数）与 <c>DECIMALV3(38, s)</c> 自动投影为精确文本，避免 .NET 28 位 <see cref="decimal"/> 溢出。
/// </summary>
public sealed class DorisSourceReader : IDbSourceReader
{
    private static readonly Regex ForbiddenFilterPattern = new(
        @"(;|--|/\*|\*/|\b(?:DROP|DELETE|UPDATE|INSERT|TRUNCATE|ALTER|CREATE|GRANT|REVOKE|INTO\s+OUTFILE)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<DorisSourceReader> _logger;

    /// <summary>
    /// 初始化 <see cref="DorisSourceReader"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">连接串安全构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public DorisSourceReader(
        IConnectionStringGuard connectionStringGuard,
        ILogger<DorisSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前读取器对应的数据库引擎（<see cref="DbEngine.Doris"/>）。</summary>
    public DbEngine Engine => DbEngine.Doris;

    /// <summary>
    /// 按行数与内存字节上限从 Doris FE 节点流式读取 <see cref="RowBatch"/> 微批次序列。
    /// </summary>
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
            throw new InvalidOperationException($"Doris 源表 '{sourceSchema.TableName}' 没有可读取的包含列。");
        }

        int batchRowCap = task.BatchSize > 0 ? task.BatchSize : source.EffectiveBatchSize;
        long batchByteCap = task.MaxBatchBytes > 0 ? task.MaxBatchBytes : SyncTableTask.DefaultMaxBatchBytes;

        string connStr = _connectionStringGuard.BuildSafeConnectionString(source);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        await using var cmd = BuildSelectCommand(conn, source, task, sourceSchema, selectedColumns);
        _logger.LogDebug("开始经 Doris FE 读取表 {Table}（上限 {BatchSize} 行 / {MaxBytes} 字节）。",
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

                object val = ReadDorisValue(reader, i, selectedColumns[i]);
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
            string quoted = QuoteDorisIdentifier(col.Name);

            // Doris LARGEINT (128-bit) 与 DECIMALV3(38,s) 超出 C# decimal 28 位范围，使用 CAST(... AS STRING) 保真传输给 RowNormalizer
            bool requiresStringCast = col.CanonicalType == CanonicalDataType.Int128
                || (col.CanonicalType == CanonicalDataType.Decimal && (col.Precision ?? 0) > 28);

            projections[i] = requiresStringCast
                ? $"CAST({quoted} AS STRING) AS {quoted}"
                : quoted;
        }

        string effectiveDb = !string.IsNullOrWhiteSpace(task.SourceSchema)
            ? task.SourceSchema
            : (!string.IsNullOrWhiteSpace(sourceSchema.SchemaName) ? sourceSchema.SchemaName : source.DatabaseName);
        string formattedTable = string.IsNullOrWhiteSpace(effectiveDb)
            ? QuoteDorisIdentifier(sourceSchema.TableName)
            : $"{QuoteDorisIdentifier(effectiveDb)}.{QuoteDorisIdentifier(sourceSchema.TableName)}";

        var sql = new StringBuilder();
        sql.Append("SELECT ").Append(string.Join(", ", projections)).Append(" FROM ").Append(formattedTable);

        var cmd = new MySqlCommand { Connection = conn, CommandTimeout = source.EffectiveCommandTimeoutSeconds };
        var predicates = new List<string>(2);

        if (!string.IsNullOrWhiteSpace(task.ParameterizedFilterSql))
        {
            if (ForbiddenFilterPattern.IsMatch(task.ParameterizedFilterSql))
            {
                throw new ArgumentException("ParameterizedFilterSql 含有非法分号、注释或 DDL/DML 关键字。", nameof(task));
            }
            predicates.Add($"({task.ParameterizedFilterSql})");
        }

        ColumnSchema? watermarkCol = null;
        if (!string.IsNullOrWhiteSpace(task.WatermarkColumn))
        {
            watermarkCol = sourceSchema.Columns.FirstOrDefault(
                c => string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Doris 源表 '{sourceSchema.TableName}' 不存在水位线列 '{task.WatermarkColumn}'。");

            if (task.SyncMode != SyncMode.FullOverwrite && !string.IsNullOrWhiteSpace(task.LastWatermarkValue))
            {
                string quotedWm = QuoteDorisIdentifier(watermarkCol.Name);
                predicates.Add($"{quotedWm} > @watermark");
                cmd.Parameters.AddWithValue("@watermark", CoerceWatermarkParameter(task.LastWatermarkValue, watermarkCol.CanonicalType));
            }
        }

        if (predicates.Count > 0)
        {
            sql.Append(" WHERE ").Append(string.Join(" AND ", predicates));
        }

        if (watermarkCol is not null && task.SyncMode != SyncMode.FullOverwrite)
        {
            sql.Append(" ORDER BY ").Append(QuoteDorisIdentifier(watermarkCol.Name)).Append(" ASC");
        }

        sql.Append(';');
        cmd.CommandText = sql.ToString();
        return cmd;
    }

    private static object ReadDorisValue(MySqlDataReader reader, int ordinal, ColumnSchema column)
    {
        object raw = reader.GetValue(ordinal);
        return column.CanonicalType switch
        {
            CanonicalDataType.Boolean when raw is sbyte sb => sb != 0,
            CanonicalDataType.Boolean when raw is byte b => b != 0,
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
                throw new InvalidOperationException($"列映射源列 '{mapping.SourceColumn}' 在 Doris 表 '{sourceSchema.TableName}' 中不存在。");
            }
            if (seen.Add(schemaCol.Name))
            {
                selected.Add(schemaCol);
            }
        }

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

    private static string QuoteDorisIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"非法的 Doris 标识符: '{identifier}'。", nameof(identifier));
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
