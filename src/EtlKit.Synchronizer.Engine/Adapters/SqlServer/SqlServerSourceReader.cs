using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Adapters.SqlServer;

/// <summary>
/// Microsoft SQL Server 流式微批次源数据读取器：
/// 采用 <see cref="CommandBehavior.SequentialAccess"/> 顺序流式拉取，并通过 <see cref="SqlDataReader.GetSqlDecimal"/> 防止 38 位高精度小数溢出。
/// </summary>
public sealed class SqlServerSourceReader : IDbSourceReader
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<SqlServerSourceReader> _logger;

    /// <summary>
    /// 初始化 <see cref="SqlServerSourceReader"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public SqlServerSourceReader(
        IConnectionStringGuard connectionStringGuard,
        ILogger<SqlServerSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前读取器负责的数据库引擎（<see cref="DbEngine.SqlServer"/>）。</summary>
    public DbEngine Engine => DbEngine.SqlServer;

    /// <summary>
    /// 从 SQL Server 源表按参数化水位线流式提取 <see cref="RowBatch"/> 微批次。
    /// </summary>
    /// <param name="source">源库安全连接上下文。</param>
    /// <param name="task">表级同步任务配置。</param>
    /// <param name="sourceSchema">源表结构元数据。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>异步流式产出的微批次序列。</returns>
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
        var projectedCols = selectedColumns
            .Select(c => SqlServerSchemaProvider.QuoteSqlServerIdentifier(c.Name))
            .ToList();

        string selectSql;
        object? watermarkValue;
        string sourceLabel;
        if (task.SourceKind == SyncSourceKind.CustomSql)
        {
            sourceLabel = string.IsNullOrWhiteSpace(task.SourceTable) ? $"[SQL] {task.TargetTable}" : task.SourceTable;
            selectSql = SqlDialectHelper.BuildCustomQuerySelectSql(
                DbEngine.SqlServer,
                task.SourceQuerySql ?? string.Empty,
                projectedCols,
                SqlServerSchemaProvider.QuoteSqlServerIdentifier,
                task,
                sourceSchema,
                "@watermark",
                out watermarkValue);
        }
        else
        {
            string effectiveSchema = string.IsNullOrWhiteSpace(task.SourceSchema)
                ? (string.IsNullOrWhiteSpace(source.DefaultSchema) ? (sourceSchema.SchemaName ?? "dbo") : source.DefaultSchema)
                : task.SourceSchema;

            string qualifiedTable = $"{SqlServerSchemaProvider.QuoteSqlServerIdentifier(effectiveSchema)}.{SqlServerSchemaProvider.QuoteSqlServerIdentifier(sourceSchema.TableName)}";
            sourceLabel = qualifiedTable;
            selectSql = SqlDialectHelper.BuildParameterizedSelectSql(
                qualifiedTable,
                projectedCols,
                SqlServerSchemaProvider.QuoteSqlServerIdentifier,
                task,
                sourceSchema,
                "@watermark",
                out watermarkValue);
        }

        int effectiveBatchSize = task.BatchSize > 0 ? task.BatchSize : source.EffectiveBatchSize;

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(source));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = new SqlCommand(selectSql, conn)
        {
            CommandTimeout = source.EffectiveCommandTimeoutSeconds
        };

        if (watermarkValue is not null)
        {
            var wmCol = sourceSchema.Columns.First(c =>
                string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase));
            BindWatermarkParameter(cmd, watermarkValue, wmCol);
        }

        _logger.LogDebug("开始流式读取 SQL Server 源 {Source}, BatchSize={BatchSize}", sourceLabel, effectiveBatchSize);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        await foreach (var batch in SqlDialectHelper.PackReaderBatchesAsync(
            reader,
            selectedColumns,
            ReadSqlServerCellAsync,
            effectiveBatchSize,
            task.MaxBatchBytes,
            ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <summary>
    /// 按源列精确类型显式绑定 SQL Server <c>@watermark</c> 参数：
    /// 严禁对 <c>DATETIME2</c>/<c>DATETIMEOFFSET</c>/<c>DATE</c> 使用 <c>AddWithValue(DateTime)</c>（其默认推断为 3.33ms 精度的 <see cref="SqlDbType.DateTime"/>，会引发重复拉取或永久漏数）。
    /// </summary>
    internal static void BindWatermarkParameter(SqlCommand cmd, object watermarkValue, ColumnSchema watermarkColumn)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(watermarkValue);
        ArgumentNullException.ThrowIfNull(watermarkColumn);

        string native = watermarkColumn.NativeType.ToLowerInvariant();
        switch (watermarkColumn.CanonicalType)
        {
            case CanonicalDataType.DateTimeUtc:
                DateTimeOffset dtoVal = watermarkValue switch
                {
                    DateTimeOffset dto => dto,
                    DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                    _ => DateTimeOffset.Parse(Convert.ToString(watermarkValue, System.Globalization.CultureInfo.InvariantCulture)!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal)
                };
                cmd.Parameters.Add("@watermark", SqlDbType.DateTimeOffset).Value = dtoVal;
                break;

            case CanonicalDataType.DateTimeUnspecified:
                SqlDbType dtType = native == "smalldatetime"
                    ? SqlDbType.SmallDateTime
                    : (native == "datetime" ? SqlDbType.DateTime : SqlDbType.DateTime2);
                cmd.Parameters.Add("@watermark", dtType).Value = watermarkValue is DateTimeOffset uDto ? uDto.UtcDateTime : watermarkValue;
                break;

            case CanonicalDataType.DateOnly:
                cmd.Parameters.Add("@watermark", SqlDbType.Date).Value = watermarkValue is DateOnly dOnly
                    ? dOnly.ToDateTime(TimeOnly.MinValue)
                    : watermarkValue;
                break;

            case CanonicalDataType.Int128:
                cmd.Parameters.Add("@watermark", SqlDbType.Decimal).Value = SqlDecimal.Parse(
                    Convert.ToString(watermarkValue, System.Globalization.CultureInfo.InvariantCulture)!.Trim());
                break;

            case CanonicalDataType.Decimal when watermarkValue is string decStr:
                cmd.Parameters.Add("@watermark", SqlDbType.Decimal).Value = SqlDecimal.Parse(decStr.Trim());
                break;

            default:
                cmd.Parameters.AddWithValue("@watermark", watermarkValue);
                break;
        }
    }

    private static async ValueTask<object?> ReadSqlServerCellAsync(
        DbDataReader baseReader,
        int ordinal,
        ColumnSchema column,
        CancellationToken ct)
    {
        if (await baseReader.IsDBNullAsync(ordinal, ct).ConfigureAwait(false))
        {
            return null;
        }

        var sqlReader = (SqlDataReader)baseReader;

        // SQL Server DECIMAL(38, s) 最大支持 38 位精度，直接调用 GetDecimal() 超过 28 位会立即抛出 OverflowException；
        // 因此先通过 GetSqlDecimal 无损提取，超限时保留精确数字字符串交由下游 RowNormalizer 按策略处理。
        if (column.CanonicalType is CanonicalDataType.Decimal or CanonicalDataType.Int128)
        {
            SqlDecimal sqlDec = sqlReader.GetSqlDecimal(ordinal);
            try
            {
                return sqlDec.Value;
            }
            catch (OverflowException)
            {
                return sqlDec.ToString();
            }
        }

        return column.CanonicalType switch
        {
            CanonicalDataType.DateOnly => DateOnly.FromDateTime(sqlReader.GetDateTime(ordinal)),
            CanonicalDataType.TimeOnly => sqlReader.GetValue(ordinal) switch
            {
                TimeSpan ts => TimeOnly.FromTimeSpan(ts),
                TimeOnly to => to,
                var other => other
            },
            _ => sqlReader.GetValue(ordinal)
        };
    }
}
