using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace EtlKit.Synchronizer.Engine.Adapters.Oracle;

/// <summary>
/// Oracle Database 流式微批次源数据读取器：
/// 开启 <c>BindByName = true</c> 与 <c>SuppressGetDecimalInvalidCastException = true</c>，
/// 并通过 <see cref="OracleDataReader.GetOracleDecimal"/> 安全提取 38 位 <c>NUMBER</c> 值以规避 .NET <see cref="decimal"/> 溢出。
/// </summary>
public sealed class OracleSourceReader : IDbSourceReader
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<OracleSourceReader> _logger;

    /// <summary>
    /// 初始化 <see cref="OracleSourceReader"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public OracleSourceReader(
        IConnectionStringGuard connectionStringGuard,
        ILogger<OracleSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前读取器负责的数据库引擎（<see cref="DbEngine.Oracle"/>）。</summary>
    public DbEngine Engine => DbEngine.Oracle;

    /// <summary>
    /// 按参数化水位线（<c>:watermark</c>）与双阈值上限流式提取 Oracle 源表微批次。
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
        string owner = OracleSchemaProvider.ResolveEffectiveOwner(source, task.SourceSchema ?? sourceSchema.SchemaName);
        string qualifiedTable = $"{OracleSchemaProvider.QuoteOracleIdentifier(owner)}.{OracleSchemaProvider.QuoteOracleIdentifier(sourceSchema.TableName)}";
        var projectedCols = selectedColumns.Select(c => OracleSchemaProvider.QuoteOracleIdentifier(c.Name)).ToList();

        string selectSql = SqlDialectHelper.BuildParameterizedSelectSql(
            qualifiedTable,
            projectedCols,
            OracleSchemaProvider.QuoteOracleIdentifier,
            task,
            sourceSchema,
            ":watermark",
            out object? watermarkValue);

        int effectiveBatchSize = task.BatchSize > 0 ? task.BatchSize : source.EffectiveBatchSize;

        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(source));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // ODP.NET 默认按位置绑定参数（BindByName = false），使用具名参数 :watermark 时必须显式开启 BindByName = true
        await using var cmd = new OracleCommand(selectSql, conn)
        {
            BindByName = true,
            CommandTimeout = source.EffectiveCommandTimeoutSeconds
        };

        if (watermarkValue is not null)
        {
            cmd.Parameters.Add(new OracleParameter("watermark", watermarkValue));
        }

        _logger.LogDebug("开始流式读取 Oracle 源表 {Table}, BatchSize={BatchSize}", qualifiedTable, effectiveBatchSize);

        await using var reader = (OracleDataReader)await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        reader.SuppressGetDecimalInvalidCastException = true;

        await foreach (var batch in SqlDialectHelper.PackReaderBatchesAsync(
            reader,
            selectedColumns,
            ReadOracleCellAsync,
            effectiveBatchSize,
            task.MaxBatchBytes,
            ct).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    private static async ValueTask<object?> ReadOracleCellAsync(
        DbDataReader baseReader,
        int ordinal,
        ColumnSchema column,
        CancellationToken ct)
    {
        if (await baseReader.IsDBNullAsync(ordinal, ct).ConfigureAwait(false))
        {
            return null;
        }

        var oraReader = (OracleDataReader)baseReader;

        // Oracle NUMBER 最高可达 38 位有效数字，超出 C# decimal 28 位时使用 GetOracleDecimal 转精确字符串交由 RowNormalizer 决策
        if (column.CanonicalType is CanonicalDataType.Decimal or CanonicalDataType.Int128)
        {
            OracleDecimal oraDec = oraReader.GetOracleDecimal(ordinal);
            try
            {
                return oraDec.Value;
            }
            catch (Exception ex) when (ex is OverflowException or InvalidCastException)
            {
                return oraDec.ToString();
            }
        }

        return column.CanonicalType switch
        {
            CanonicalDataType.Boolean => oraReader.GetDecimal(ordinal) != 0m,
            CanonicalDataType.Int16 => Convert.ToInt16(oraReader.GetDecimal(ordinal)),
            CanonicalDataType.Int32 => Convert.ToInt32(oraReader.GetDecimal(ordinal)),
            CanonicalDataType.Int64 => Convert.ToInt64(oraReader.GetDecimal(ordinal)),
            CanonicalDataType.DateTimeUtc => oraReader.GetDateTimeOffset(ordinal),
            _ => oraReader.GetValue(ordinal)
        };
    }
}
