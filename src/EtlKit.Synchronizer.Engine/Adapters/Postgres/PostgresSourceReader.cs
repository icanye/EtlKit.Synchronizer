using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace EtlKit.Synchronizer.Engine.Adapters.Postgres;

/// <summary>
/// PostgreSQL 流式微批次源数据读取器：
/// 采用 <see cref="CommandBehavior.SequentialAccess"/> 顺序拉取，并对超 28 位无界/高精度 <c>NUMERIC</c> 自动投影为文本以避免二进制协议溢出。
/// </summary>
public sealed class PostgresSourceReader : IDbSourceReader
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<PostgresSourceReader> _logger;

    /// <summary>
    /// 初始化 <see cref="PostgresSourceReader"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public PostgresSourceReader(
        IConnectionStringGuard connectionStringGuard,
        ILogger<PostgresSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前读取器对应的数据库引擎（<see cref="DbEngine.Postgres"/>）。</summary>
    public DbEngine Engine => DbEngine.Postgres;

    /// <summary>
    /// 按参数化水位线与双阈值上限流式提取 PostgreSQL 源表微批次。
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

        var selectedColumns = SqlDialectHelper.ResolveSourceReadColumns(task, sourceSchema);

        // Npgsql 二进制协议在读取超过 28 位的 NUMERIC(38,10) 或无精度上限 NUMERIC 时，GetDecimal() 会抛 OverflowException 且不允许直接 GetString()；
        // 因此对潜在超 28 位的列在 SELECT 端显式 ::text 转换，交由下游 RowNormalizer 按策略保留文本或高精度舍入。
        var projectedExpressions = selectedColumns.Select(col =>
        {
            string quoted = PostgresSchemaProvider.QuotePostgresIdentifier(col.Name);
            return RequiresTextNumericCast(col) ? $"{quoted}::text AS {quoted}" : quoted;
        }).ToList();

        string selectSql;
        object? watermarkValue;
        string sourceLabel;
        if (task.SourceKind == SyncSourceKind.CustomSql)
        {
            sourceLabel = string.IsNullOrWhiteSpace(task.SourceTable) ? $"[SQL] {task.TargetTable}" : task.SourceTable;
            selectSql = SqlDialectHelper.BuildCustomQuerySelectSql(
                DbEngine.Postgres,
                task.SourceQuerySql ?? string.Empty,
                projectedExpressions,
                PostgresSchemaProvider.QuotePostgresIdentifier,
                task,
                sourceSchema,
                "@watermark",
                out watermarkValue);
        }
        else
        {
            string effectiveSchema = string.IsNullOrWhiteSpace(task.SourceSchema)
                ? (string.IsNullOrWhiteSpace(source.DefaultSchema) ? (sourceSchema.SchemaName ?? "public") : source.DefaultSchema)
                : task.SourceSchema;

            string qualifiedTable = $"{PostgresSchemaProvider.QuotePostgresIdentifier(effectiveSchema)}.{PostgresSchemaProvider.QuotePostgresIdentifier(sourceSchema.TableName)}";
            sourceLabel = qualifiedTable;
            selectSql = SqlDialectHelper.BuildParameterizedSelectSql(
                qualifiedTable,
                projectedExpressions,
                PostgresSchemaProvider.QuotePostgresIdentifier,
                task,
                sourceSchema,
                "@watermark",
                out watermarkValue);
        }

        int effectiveBatchSize = task.BatchSize > 0 ? task.BatchSize : source.EffectiveBatchSize;

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(source));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(selectSql, conn)
        {
            CommandTimeout = source.EffectiveCommandTimeoutSeconds
        };

        if (watermarkValue is not null)
        {
            var wmCol = sourceSchema.Columns.First(c =>
                string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase));
            BindWatermarkParameter(cmd, watermarkValue, wmCol);
        }

        _logger.LogDebug("开始流式读取 PostgreSQL 源 {Source}, BatchSize={BatchSize}", sourceLabel, effectiveBatchSize);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        await foreach (var batch in SqlDialectHelper.PackReaderBatchesAsync(
            reader,
            selectedColumns,
            ReadPostgresCellAsync,
            effectiveBatchSize,
            task.MaxBatchBytes,
            ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    internal static void BindWatermarkParameter(NpgsqlCommand cmd, object watermarkValue, ColumnSchema watermarkColumn)
    {
        switch (watermarkColumn.CanonicalType)
        {
            case CanonicalDataType.DateTimeUtc:
                DateTime utcDt = watermarkValue switch
                {
                    DateTimeOffset dto => dto.UtcDateTime,
                    DateTime dt => dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc),
                    _ => DateTimeOffset.Parse(Convert.ToString(watermarkValue, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).UtcDateTime
                };
                cmd.Parameters.Add("@watermark", NpgsqlDbType.TimestampTz).Value = utcDt;
                break;

            case CanonicalDataType.Int128:
                BigInteger bigInt = watermarkValue switch
                {
                    Int128 i128 => BigInteger.Parse(i128.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
                    BigInteger bi => bi,
                    _ => BigInteger.Parse(Convert.ToString(watermarkValue, CultureInfo.InvariantCulture)!.Trim(), CultureInfo.InvariantCulture)
                };
                cmd.Parameters.Add("@watermark", NpgsqlDbType.Numeric).Value = bigInt;
                break;

            default:
                cmd.Parameters.AddWithValue("@watermark", watermarkValue);
                break;
        }
    }

    private static bool RequiresTextNumericCast(ColumnSchema col) =>
        col.CanonicalType == CanonicalDataType.Int128 ||
        (col.CanonicalType == CanonicalDataType.Decimal && (col.Precision is null or > 28));

    internal static bool IsTimeWithTimeZone(ColumnSchema column) =>
        column.NativeType.StartsWith("timetz", StringComparison.OrdinalIgnoreCase) ||
        column.NativeType.Contains("with time zone", StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<object?> ReadPostgresCellAsync(
        DbDataReader baseReader,
        int ordinal,
        ColumnSchema column,
        CancellationToken ct)
    {
        if (await baseReader.IsDBNullAsync(ordinal, ct).ConfigureAwait(false))
        {
            return null;
        }

        var pgReader = (NpgsqlDataReader)baseReader;
        if (RequiresTextNumericCast(column))
        {
            return pgReader.GetString(ordinal);
        }

        // PostgreSQL timetz（time with time zone）在 Npgsql 中不支持 GetFieldValue<TimeOnly>，必须以 DateTimeOffset 读取
        if (column.CanonicalType == CanonicalDataType.TimeOnly && IsTimeWithTimeZone(column))
        {
            return pgReader.GetFieldValue<DateTimeOffset>(ordinal);
        }

        return column.CanonicalType switch
        {
            CanonicalDataType.DateOnly => pgReader.GetFieldValue<DateOnly>(ordinal),
            CanonicalDataType.TimeOnly => pgReader.GetFieldValue<TimeOnly>(ordinal),
            _ => pgReader.GetValue(ordinal)
        };
    }
}
