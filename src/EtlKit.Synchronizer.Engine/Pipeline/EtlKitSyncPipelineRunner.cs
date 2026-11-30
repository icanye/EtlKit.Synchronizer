using System.Globalization;
using System.Threading.Channels;
using System.Threading.Tasks.Dataflow;
using EtlKit.Common.DataFlow;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using EtlKit.Synchronizer.Engine.Adapters.HttpApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Pipeline;

/// <summary>
/// 基于 <c>EtlKit 2.1.0</c> TPL Dataflow 组件实现的单表流式同步管道执行器：
/// 串联源表元数据校验、目标表结构同步、源端定界 <see cref="RowBatch"/> 流式拉取、
/// <c>RowTransformation&lt;RowBatch&gt;</c> 跨库归一化与高水位追踪，以及有界背压信道至 <see cref="IDbTargetWriter"/> 落盘。
/// </summary>
public sealed class EtlKitSyncPipelineRunner : ISyncPipelineRunner
{
    private const int MaxInFlightBatches = 3;

    private readonly IServiceProvider _serviceProvider;
    private readonly ISchemaSynchronizer _schemaSynchronizer;
    private readonly RowNormalizer _rowNormalizer;
    private readonly ILogger<EtlKitSyncPipelineRunner> _logger;

    /// <summary>
    /// 初始化 <see cref="EtlKitSyncPipelineRunner"/> 实例。
    /// </summary>
    /// <param name="serviceProvider">用于按 <c>DbEngine</c> 解析键控读写器与方言提供程序的服务容器。</param>
    /// <param name="schemaSynchronizer">目标表结构校验与安全演进同步器。</param>
    /// <param name="rowNormalizer">跨库行数据归一化器。</param>
    /// <param name="logger">日志记录器。</param>
    public EtlKitSyncPipelineRunner(
        IServiceProvider serviceProvider,
        ISchemaSynchronizer schemaSynchronizer,
        RowNormalizer rowNormalizer,
        ILogger<EtlKitSyncPipelineRunner> logger)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(schemaSynchronizer);
        ArgumentNullException.ThrowIfNull(rowNormalizer);
        ArgumentNullException.ThrowIfNull(logger);

        _serviceProvider = serviceProvider;
        _schemaSynchronizer = schemaSynchronizer;
        _rowNormalizer = rowNormalizer;
        _logger = logger;
    }

    /// <summary>
    /// 执行单张表从源端到目标端的完整结构同步与有界流式微批次传输。
    /// </summary>
    /// <param name="source">源库已解析的安全连接上下文。</param>
    /// <param name="target">目标库已解析的安全连接上下文。</param>
    /// <param name="task">表级同步任务定义。</param>
    /// <param name="onProgress">每个批次提交后的可选心跳与进度回调。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>包含读写行数、新水位线、序列校准值与诊断摘要的执行结果。</returns>
    public async Task<TableSyncResult> ExecuteTableSyncAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        Action<SyncBatchProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(task);

        var sourceDialect = _serviceProvider.GetRequiredKeyedService<IDbDialectSchemaProvider>(source.Engine);
        var sourceReader = _serviceProvider.GetRequiredKeyedService<IDbSourceReader>(source.Engine);
        var targetWriter = _serviceProvider.GetRequiredKeyedService<IDbTargetWriter>(target.Engine);

        TableSchema sourceSchema;
        if (task.SourceKind == SyncSourceKind.HttpApi)
        {
            if (sourceDialect is not HttpApiSchemaProvider apiSchemaProvider)
            {
                throw new InvalidOperationException($"源数据源 '{source.DataSourceName}' 引擎为 '{source.Engine}'，不支持 HttpApi 同步模式。");
            }

            HttpApiSourceConfig apiConfig = task.SourceApiConfig
                ?? throw new InvalidOperationException($"任务 '{task.TargetTable}' 为 HttpApi 模式，但缺少 SourceApiConfig 配置。");

            ApiSchemaProbeResult probe = await apiSchemaProvider
                .InspectApiSchemaAsync(source, apiConfig, task.TargetTable, task.LastWatermarkValue, ct)
                .ConfigureAwait(false);
            sourceSchema = probe.Schema;
        }
        else if (task.SourceKind == SyncSourceKind.CustomSql)
        {
            string validatedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(task.SourceQuerySql);
            sourceSchema = await sourceDialect
                .InspectQuerySchemaAsync(source, validatedSql, task.TargetTable, ct)
                .ConfigureAwait(false);
        }
        else
        {
            string? sourceSchemaName = string.IsNullOrWhiteSpace(task.SourceSchema) ? source.DefaultSchema : task.SourceSchema;
            sourceSchema = await sourceDialect
                .InspectTableSchemaAsync(source, sourceSchemaName, task.SourceTable, ct)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"源表 '{sourceDialect.FormatTableName(sourceSchemaName, task.SourceTable)}' 在数据源 '{source.DataSourceName}' 中不存在。");
        }

        // 执行领域不变量与过滤条件安全门控校验，在触碰目标库之前快速拦截非法任务配置
        var validationErrors = task.ValidateAgainstSourceSchema(sourceSchema);
        if (validationErrors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", validationErrors));
        }

        if (task.SourceKind != SyncSourceKind.HttpApi)
        {
            _ = SqlDialectHelper.ValidateParameterizedFilterSql(task.ParameterizedFilterSql);
        }

        var schemaPlan = await _schemaSynchronizer
            .EnsureTargetSchemaAsync(source, target, task, sourceSchema, ct)
            .ConfigureAwait(false);

        var effectiveTargetSchema = schemaPlan.EffectiveTargetSchema;
        var watermarkColSchema = string.IsNullOrWhiteSpace(task.WatermarkColumn)
            ? null
            : sourceSchema.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase));
        var watermarkTracker = new WatermarkHighWaterTracker(
            task.WatermarkColumn,
            watermarkColSchema?.CanonicalType,
            task.LastWatermarkValue);
        long rowsRead = 0;

        // 通过信号量限制管道内最多同时驻留 MaxInFlightBatches 个微批次：
        // 既避免 EtlKit 内部 TransformBlock 默认无界缓冲导致源端超前拉取引发 OOM，
        // 又保证 CustomDestination 写入有界 Channel 时永远立即可写、绝不在同步委托中阻塞线程池线程。
        using var inFlightPermits = new SemaphoreSlim(MaxInFlightBatches, MaxInFlightBatches);
        var batchChannel = Channel.CreateBounded<RowBatch>(new BoundedChannelOptions(MaxInFlightBatches + 1)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        // 严禁读写 EtlKit 遗留全局静态 ControlFlow.DefaultDbConnection；每次同步独立构造无全局日志副作用的局部 DataFlow 块
        var normalizeBlock = new RowTransformation<RowBatch>(rawBatch =>
        {
            Interlocked.Add(ref rowsRead, rawBatch.RowCount);
            watermarkTracker.ObserveBatch(rawBatch);
            return _rowNormalizer.NormalizeBatch(rawBatch, task, target.Engine, effectiveTargetSchema);
        })
        {
            DisableLogging = true
        };

        var bridgeDestination = new CustomDestination<RowBatch>(normalizedBatch =>
        {
            if (!batchChannel.Writer.TryWrite(normalizedBatch))
            {
                throw new InvalidOperationException("EtlKit 批次桥接信道写入失败：背压许可计数异常。");
            }
        })
        {
            DisableLogging = true
        };

        normalizeBlock.LinkTo(bridgeDestination);

        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken linkedCt = pipelineCts.Token;

        Task producerTask = PumpSourceThroughEtlKitAsync(
            sourceReader,
            source,
            task,
            sourceSchema,
            normalizeBlock,
            bridgeDestination,
            batchChannel.Writer,
            inFlightPermits,
            linkedCt);

        TargetWriteSummary writeSummary;
        try
        {
            writeSummary = await targetWriter.WriteBatchesAsync(
                target,
                task,
                effectiveTargetSchema,
                ConsumeChannelWithPermitReleaseAsync(batchChannel.Reader, inFlightPermits, linkedCt),
                onProgress,
                linkedCt).ConfigureAwait(false);
        }
        catch
        {
            // 若目标库写入中途抛错，立即取消上游拉取协程以释放源库连接与背压信号量
            await pipelineCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await producerTask.ConfigureAwait(false);
            }
            catch
            {
                // 优先保留目标写入器或管道根因异常
            }

            throw;
        }

        await producerTask.ConfigureAwait(false);

        string? diagnostic = BuildDiagnosticExcerpt(schemaPlan, writeSummary);
        _logger.LogInformation(
            "表同步完成 [{SourceTable} -> {TargetTable}]: 读取 {RowsRead} 行, 写入 {RowsWritten} 行, 批次 {Batches}, 新水位线 {Watermark}",
            task.SourceTable,
            task.TargetTable,
            rowsRead,
            writeSummary.RowsWritten,
            writeSummary.BatchesProcessed,
            watermarkTracker.CurrentFormattedWatermark ?? "(none)");

        return new TableSyncResult
        {
            RowsRead = rowsRead,
            RowsWritten = writeSummary.RowsWritten,
            BatchesProcessed = writeSummary.BatchesProcessed,
            NewWatermarkValue = watermarkTracker.CurrentFormattedWatermark,
            AutoIncrementReseededTo = writeSummary.AutoIncrementReseededTo,
            SchemaPlan = schemaPlan,
            DiagnosticExcerpt = diagnostic
        };
    }

    private static async Task PumpSourceThroughEtlKitAsync(
        IDbSourceReader sourceReader,
        ResolvedConnectionContext source,
        SyncTableTask task,
        TableSchema sourceSchema,
        RowTransformation<RowBatch> normalizeBlock,
        CustomDestination<RowBatch> bridgeDestination,
        ChannelWriter<RowBatch> channelWriter,
        SemaphoreSlim inFlightPermits,
        CancellationToken ct)
    {
        try
        {
            await foreach (var rawBatch in sourceReader.ReadBatchesAsync(source, task, sourceSchema, ct).ConfigureAwait(false))
            {
                await inFlightPermits.WaitAsync(ct).ConfigureAwait(false);
                bool accepted = await normalizeBlock.TargetBlock.SendAsync(rawBatch, ct).ConfigureAwait(false);
                if (!accepted)
                {
                    inFlightPermits.Release();
                    // 下游转换块已因归一化异常提前故障，等待 Completion 抛出真实根因异常
                    await bridgeDestination.Completion.ConfigureAwait(false);
                    throw new InvalidOperationException("EtlKit RowTransformation 拒绝接收批次。");
                }
            }

            normalizeBlock.TargetBlock.Complete();
            await bridgeDestination.Completion.ConfigureAwait(false);
            channelWriter.TryComplete();
        }
        catch (Exception ex)
        {
            normalizeBlock.TargetBlock.Fault(ex);
            channelWriter.TryComplete(ex);
            throw;
        }
    }

    private static async IAsyncEnumerable<RowBatch> ConsumeChannelWithPermitReleaseAsync(
        ChannelReader<RowBatch> reader,
        SemaphoreSlim inFlightPermits,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (reader.TryRead(out var batch))
            {
                try
                {
                    yield return batch;
                }
                finally
                {
                    inFlightPermits.Release();
                }
            }
        }
    }

    private static string? BuildDiagnosticExcerpt(SchemaSyncPlan schemaPlan, TargetWriteSummary writeSummary)
    {
        var notes = new List<string>(4);
        if (schemaPlan.SafeActions.Count > 0)
        {
            notes.Add($"DDLApplied={schemaPlan.SafeActions.Count}");
        }

        if (!string.IsNullOrWhiteSpace(writeSummary.AdaptiveStrategyUsed))
        {
            notes.Add($"Strategy={writeSummary.AdaptiveStrategyUsed}");
        }

        foreach (string warning in schemaPlan.Warnings.Concat(writeSummary.Warnings))
        {
            if (!string.IsNullOrWhiteSpace(warning))
            {
                notes.Add(warning);
            }
        }

        return notes.Count == 0 ? null : string.Join("; ", notes);
    }

    /// <summary>
    /// 跨批次单调追踪最高水位线值，仅在整表全部批次提交成功后由管道返回给编排器持久化。
    /// 初始化时将既有高水位解析为可比较基准值，防止批次中出现低于旧水位线的记录导致高水位向后回退。
    /// </summary>
    internal sealed class WatermarkHighWaterTracker
    {
        private readonly string? _watermarkColumn;
        private object? _maxComparable;
        private string? _formattedMax;

        public WatermarkHighWaterTracker(
            string? watermarkColumn,
            Core.Enums.CanonicalDataType? watermarkType,
            string? initialWatermark)
        {
            _watermarkColumn = string.IsNullOrWhiteSpace(watermarkColumn) ? null : watermarkColumn;
            _formattedMax = string.IsNullOrWhiteSpace(initialWatermark) ? null : initialWatermark;

            if (!string.IsNullOrWhiteSpace(initialWatermark))
            {
                _maxComparable = TryParseInitialWatermark(initialWatermark, watermarkType);
            }
        }

        public string? CurrentFormattedWatermark => _formattedMax;

        public void ObserveBatch(RowBatch batch)
        {
            if (_watermarkColumn is null || batch.RowCount == 0)
            {
                return;
            }

            int wmOrdinal = -1;
            for (int i = 0; i < batch.Columns.Count; i++)
            {
                if (string.Equals(batch.Columns[i].Name, _watermarkColumn, StringComparison.OrdinalIgnoreCase))
                {
                    wmOrdinal = i;
                    break;
                }
            }

            if (wmOrdinal < 0)
            {
                return;
            }

            for (int r = 0; r < batch.RowCount; r++)
            {
                object? candidate = batch.Rows[r][wmOrdinal];
                if (candidate is null or DBNull)
                {
                    continue;
                }

                if (_maxComparable is null || CompareWatermarkValues(candidate, _maxComparable) > 0)
                {
                    _maxComparable = candidate;
                    _formattedMax = FormatWatermarkValue(candidate);
                }
            }
        }

        private static object TryParseInitialWatermark(string initialWatermark, Core.Enums.CanonicalDataType? watermarkType)
        {
            if (watermarkType.HasValue)
            {
                try
                {
                    return SqlDialectHelper.ParseWatermarkValue(initialWatermark, watermarkType.Value);
                }
                catch
                {
                    // 若历史水位线格式与列类型不完全匹配，安全回退保留原始字符串以便后续按数值或时间尝试比对
                }
            }

            return initialWatermark;
        }

        private static int CompareWatermarkValues(object left, object right)
        {
            if (left.GetType() == right.GetType() && left is IComparable sameTyped)
            {
                return sameTyped.CompareTo(right);
            }

            if (TryToInt128(left, out Int128 i128Left) && TryToInt128(right, out Int128 i128Right))
            {
                return i128Left.CompareTo(i128Right);
            }

            if (TryToDecimal(left, out decimal decLeft) && TryToDecimal(right, out decimal decRight))
            {
                return decLeft.CompareTo(decRight);
            }

            if (TryToUtcTicks(left, out long ticksLeft) && TryToUtcTicks(right, out long ticksRight))
            {
                return ticksLeft.CompareTo(ticksRight);
            }

            return string.CompareOrdinal(FormatWatermarkValue(left), FormatWatermarkValue(right));
        }

        private static bool TryToInt128(object val, out Int128 result)
        {
            switch (val)
            {
                case Int128 i128:
                    result = i128;
                    return true;
                case long l:
                    result = l;
                    return true;
                case int i:
                    result = i;
                    return true;
                case short s:
                    result = s;
                    return true;
                case byte b:
                    result = b;
                    return true;
                case string str when Int128.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out Int128 parsed):
                    result = parsed;
                    return true;
                default:
                    result = default;
                    return false;
            }
        }

        private static bool TryToDecimal(object val, out decimal result)
        {
            switch (val)
            {
                case decimal d:
                    result = d;
                    return true;
                case long l:
                    result = l;
                    return true;
                case int i:
                    result = i;
                    return true;
                case short s:
                    result = s;
                    return true;
                case byte b:
                    result = b;
                    return true;
                case string str when decimal.TryParse(str, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed):
                    result = parsed;
                    return true;
                default:
                    result = default;
                    return false;
            }
        }

        private static bool TryToUtcTicks(object val, out long utcTicks)
        {
            switch (val)
            {
                case DateTimeOffset dto:
                    utcTicks = dto.UtcTicks;
                    return true;
                case DateTime dt:
                    utcTicks = (dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt).Ticks;
                    return true;
                case DateOnly d:
                    utcTicks = d.ToDateTime(TimeOnly.MinValue).Ticks;
                    return true;
                case string str when DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dtoParsed):
                    utcTicks = dtoParsed.UtcTicks;
                    return true;
                default:
                    utcTicks = 0;
                    return false;
            }
        }

        private static string FormatWatermarkValue(object value) => value switch
        {
            DateTimeOffset dto => dto.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };
    }
}
