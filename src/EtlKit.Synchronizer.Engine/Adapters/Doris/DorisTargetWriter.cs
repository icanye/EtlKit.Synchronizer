using System.Collections.Concurrent;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace EtlKit.Synchronizer.Engine.Adapters.Doris;

/// <summary>
/// Apache Doris 高吞吐批量目标写入器。
/// 优先通过 <see cref="DorisStreamLoadClient"/> 推送 NDJSON 微批次（严禁逐行小批 SQL 引发 BE <c>-235 Too many versions</c> 版本风暴）；
/// 当网络防火墙隔离 BE HTTP 端口（<c>:8040</c>）导致 Stream Load 直连与 <c>feHost</c> 回退均不可达时，
/// 自动降级为 FE MySQL 协议（<c>:9030</c>）大块多行 <c>INSERT INTO ... WITH LABEL ... VALUES</c> 批量写入并缓存 10 分钟；
/// <see cref="SyncMode.FullOverwrite"/> 先写入同结构影子表，全部完成后执行 <c>ALTER TABLE ... REPLACE WITH TABLE ... PROPERTIES('swap' = 'false')</c> 原子切换。
/// </summary>
public sealed class DorisTargetWriter : IDbTargetWriter
{
    private static readonly TimeSpan SqlFallbackCacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxFallbackCacheEntries = 1024;

    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly DorisStreamLoadClient _streamLoadClient;
    private readonly ILogger<DorisTargetWriter> _logger;
    private readonly ConcurrentDictionary<Guid, DateTime> _sqlFallbackUntilUtc = new();

    /// <summary>
    /// 初始化 <see cref="DorisTargetWriter"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">连接串安全构造卫士（用于 FE <c>:9030</c> 影子表 DDL 与原子置换）。</param>
    /// <param name="streamLoadClient">自适应 HTTP Stream Load 客户端。</param>
    /// <param name="logger">日志记录器。</param>
    public DorisTargetWriter(
        IConnectionStringGuard connectionStringGuard,
        DorisStreamLoadClient streamLoadClient,
        ILogger<DorisTargetWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(streamLoadClient);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _streamLoadClient = streamLoadClient;
        _logger = logger;
    }

    /// <summary>当前写入器对应的数据库引擎（<see cref="DbEngine.Doris"/>）。</summary>
    public DbEngine Engine => DbEngine.Doris;

    /// <summary>
    /// 将归一化后的 <see cref="RowBatch"/> 流通过 HTTP Stream Load 导入 Doris 目标表。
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
        Guid effectiveRunId = target.CorrelationRunId ?? Guid.NewGuid();

        string? stagingTableName = task.SyncMode == SyncMode.FullOverwrite
            ? SqlDialectHelper.BuildStagingTableName(targetSchema.TableName, maxIdentifierLength: 64)
            : null;
        string writeTableName = stagingTableName ?? targetSchema.TableName;

        // UNIQUE KEY 模型在 IncrementalUpsert 模式下发送 merge_type: APPEND（Doris UNIQUE KEY 表的 APPEND 即原生按主键幂等覆盖 Upsert）
        bool isUniqueKeyMerge = task.SyncMode == SyncMode.IncrementalUpsert
            && (targetSchema.HasPrimaryKey || task.LogicalKeyColumns.Count > 0);

        if (stagingTableName is not null)
        {
            await CreateStagingTableAsync(target, effectiveDb, targetSchema.TableName, stagingTableName, ct);
        }

        long totalRows = 0;
        int totalBatches = 0;
        bool useFeSqlFallback = IsSqlFallbackCached(target.DataSourceId);
        string strategyUsed = useFeSqlFallback ? "DorisFeSqlBatchFallback" : "DorisStreamLoad";
        var warnings = new List<string>();
        bool loggedRewriteWarning = false;
        bool loggedSqlFallbackWarning = false;
        MySqlConnection? fallbackConn = null;
        string writeQualifiedTable = FormatQualifiedTable(effectiveDb, writeTableName);
        // 两阶段提交（TwoPhaseCommit = true）模式下记录所有处于 PRECOMMITTED 状态的事务 ID，整表完成后统一提交，任一失败时中止未提交事务
        var pendingTwoPhaseTxnIds = new List<long>();

        try
        {
            await foreach (var batch in batches.WithCancellation(ct))
            {
                if (batch.RowCount == 0)
                {
                    continue;
                }

                string label = DorisStreamLoadClient.BuildDeterministicLabel(task.Id, effectiveRunId, batch.BatchSequence);

                if (!useFeSqlFallback)
                {
                    try
                    {
                        var result = await _streamLoadClient.SendBatchAsync(
                            target,
                            effectiveDb,
                            writeTableName,
                            batch,
                            label,
                            isUniqueKeyMerge,
                            ct);

                        if (result.IsPreCommitted)
                        {
                            if (result.TxnId is not > 0)
                            {
                                throw new DorisStreamLoadException(
                                    $"Doris 启用了 TwoPhaseCommit，但批次 #{batch.BatchSequence} (label={label}) 响应未返回有效 TxnId，无法完成事务提交。",
                                    status: "MissingTxnId",
                                    label: label,
                                    errorUrl: null,
                                    diagnosticExcerpt: null);
                            }

                            pendingTwoPhaseTxnIds.Add(result.TxnId.Value);
                        }

                        strategyUsed = result.RouteStrategyUsed;
                        if (!loggedRewriteWarning && string.Equals(result.RouteStrategyUsed, "DorisStreamLoad:FeHostRewrite", StringComparison.Ordinal))
                        {
                            warnings.Add("检测到 Doris BE 容器内网地址不可直连，已自动回退改写至 feHost 端口完成 Stream Load。");
                            loggedRewriteWarning = true;
                        }

                        if (result.IsIdempotentReplay)
                        {
                            warnings.Add($"批次 #{batch.BatchSequence} (label={label}) 命中 Doris 幂等已完成状态，跳过重复落盘。");
                        }
                    }
                    catch (DorisBeUnreachableException ex)
                    {
                        // 防火墙未暴露 Doris BE HTTP 端口（:8040）时，缓存降级决策 10 分钟并当场将当前内存批次切换至 FE :9030 大批量 INSERT 落盘。
                        useFeSqlFallback = true;
                        CacheSqlFallback(target.DataSourceId);
                        strategyUsed = "DorisFeSqlBatchFallback";
                        _logger.LogWarning(
                            ex,
                            "Doris 数据源 {DataSource} 的 BE HTTP 端口不可达，已自动降级为 FE MySQL 协议大批量多行 INSERT 通道（缓存 10 分钟）。",
                            target);
                    }
                }

                if (useFeSqlFallback)
                {
                    if (!loggedSqlFallbackWarning)
                    {
                        warnings.Add("检测到 Doris BE HTTP 端口不可达，已自动降级为 FE MySQL 协议（:9030）大批量多行 INSERT WITH LABEL 写入。");
                        loggedSqlFallbackWarning = true;
                    }

                    fallbackConn ??= await OpenFeConnectionAsync(target, ct);
                    await DorisSqlBatchFallbackWriter.WriteBatchAsync(
                        fallbackConn,
                        writeQualifiedTable,
                        batch,
                        label,
                        target.EffectiveCommandTimeoutSeconds,
                        ct);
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

            // 整表所有批次成功预提交后，必须在影子表原子置换之前逐一提交所有 2PC 事务，确保数据对查询与 REPLACE TABLE 可见
            while (pendingTwoPhaseTxnIds.Count > 0)
            {
                long txnId = pendingTwoPhaseTxnIds[0];
                await _streamLoadClient.CommitTransactionAsync(target, effectiveDb, writeTableName, txnId, ct);
                pendingTwoPhaseTxnIds.RemoveAt(0);
            }

            if (stagingTableName is not null)
            {
                await ReplaceTargetWithStagingTableAsync(target, effectiveDb, targetSchema.TableName, stagingTableName, ct);
            }

            return new TargetWriteSummary
            {
                RowsWritten = totalRows,
                BatchesProcessed = totalBatches,
                // Doris 不支持 ALTER TABLE 重置自增计数器，起始种子已在建表 DDL 中通过 AUTO_INCREMENT(seed) 预置
                AutoIncrementReseededTo = null,
                AdaptiveStrategyUsed = strategyUsed,
                Warnings = warnings
            };
        }
        catch
        {
            if (pendingTwoPhaseTxnIds.Count > 0)
            {
                await TryAbortPendingTransactionsQuietlyAsync(target, effectiveDb, writeTableName, pendingTwoPhaseTxnIds);
            }

            if (stagingTableName is not null)
            {
                await TryDropStagingTableQuietlyAsync(target, effectiveDb, stagingTableName);
            }
            throw;
        }
        finally
        {
            if (fallbackConn is not null)
            {
                await fallbackConn.DisposeAsync();
            }
        }
    }

    private async Task TryAbortPendingTransactionsQuietlyAsync(
        ResolvedConnectionContext target,
        string dbName,
        string tableName,
        IReadOnlyList<long> pendingTxnIds)
    {
        foreach (long txnId in pendingTxnIds)
        {
            try
            {
                await _streamLoadClient.AbortTransactionAsync(target, dbName, tableName, txnId, CancellationToken.None);
            }
            catch (Exception abortEx)
            {
                _logger.LogWarning(abortEx, "中止 Doris 2PC 预提交事务 (txn_id={TxnId}, table={Table}) 时发生非致命异常。", txnId, tableName);
            }
        }
    }

    private bool IsSqlFallbackCached(Guid dataSourceId) =>
        dataSourceId != Guid.Empty
        && _sqlFallbackUntilUtc.TryGetValue(dataSourceId, out DateTime expiresAt)
        && expiresAt > DateTime.UtcNow;

    private void CacheSqlFallback(Guid dataSourceId)
    {
        if (dataSourceId == Guid.Empty)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (_sqlFallbackUntilUtc.Count >= MaxFallbackCacheEntries)
        {
            foreach (var kv in _sqlFallbackUntilUtc)
            {
                if (kv.Value <= now)
                {
                    _sqlFallbackUntilUtc.TryRemove(kv.Key, out _);
                }
            }
        }

        _sqlFallbackUntilUtc[dataSourceId] = now.Add(SqlFallbackCacheTtl);
    }

    private async Task<MySqlConnection> OpenFeConnectionAsync(ResolvedConnectionContext target, CancellationToken ct)
    {
        string connStr = _connectionStringGuard.BuildSafeConnectionString(target);
        var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);
        return conn;
    }

    private async Task CreateStagingTableAsync(
        ResolvedConnectionContext target,
        string dbName,
        string liveTableName,
        string stagingTableName,
        CancellationToken ct)
    {
        string connStr = _connectionStringGuard.BuildSafeConnectionString(target);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        string liveQualified = FormatQualifiedTable(dbName, liveTableName);
        string stagingQualified = FormatQualifiedTable(dbName, stagingTableName);

        await ExecuteDdlAsync(conn, $"DROP TABLE IF EXISTS {stagingQualified};", target.EffectiveCommandTimeoutSeconds, ct);
        await ExecuteDdlAsync(conn, $"CREATE TABLE {stagingQualified} LIKE {liveQualified};", target.EffectiveCommandTimeoutSeconds, ct);
    }

    private async Task ReplaceTargetWithStagingTableAsync(
        ResolvedConnectionContext target,
        string dbName,
        string liveTableName,
        string stagingTableName,
        CancellationToken ct)
    {
        string connStr = _connectionStringGuard.BuildSafeConnectionString(target);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        string liveQualified = FormatQualifiedTable(dbName, liveTableName);
        string stagingUnqualified = QuoteIdentifier(stagingTableName);

        // Doris 语法要求 REPLACE WITH TABLE 右侧仅传同库未带库名前缀的表名；
        // 设置 'swap' = 'false' 后，FE 会在单个元数据原子事务内用影子表替换正式表并自动销毁影子表与旧表数据！
        string replaceSql = $"ALTER TABLE {liveQualified} REPLACE WITH TABLE {stagingUnqualified} PROPERTIES('swap' = 'false');";
        await ExecuteDdlAsync(conn, replaceSql, target.EffectiveCommandTimeoutSeconds, ct);
    }

    private async Task TryDropStagingTableQuietlyAsync(
        ResolvedConnectionContext target,
        string dbName,
        string stagingTableName)
    {
        try
        {
            string connStr = _connectionStringGuard.BuildSafeConnectionString(target);
            await using var conn = new MySqlConnection(connStr);
            await conn.OpenAsync(CancellationToken.None);

            string stagingQualified = FormatQualifiedTable(dbName, stagingTableName);
            await ExecuteDdlAsync(conn, $"DROP TABLE IF EXISTS {stagingQualified};", target.EffectiveCommandTimeoutSeconds, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理失败的 Doris 影子表 {StagingTable} 时发生非致命异常。", stagingTableName);
        }
    }

    private static async Task ExecuteDdlAsync(MySqlConnection conn, string sql, int timeoutSeconds, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ResolveDatabaseName(ResolvedConnectionContext target, string? schemaOverride)
    {
        string db = !string.IsNullOrWhiteSpace(schemaOverride)
            ? schemaOverride
            : (!string.IsNullOrWhiteSpace(target.DefaultSchema) ? target.DefaultSchema : target.DatabaseName);
        if (string.IsNullOrWhiteSpace(db))
        {
            throw new InvalidOperationException("Doris 目标写入必须指定有效的 DatabaseName。");
        }
        return db;
    }

    private static string FormatQualifiedTable(string dbName, string tableName) =>
        $"{QuoteIdentifier(dbName)}.{QuoteIdentifier(tableName)}";

    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"非法的 Doris 标识符: '{identifier}'。", nameof(identifier));
        }
        return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
    }
}
