using System.Globalization;
using System.Numerics;
using System.Text;
using EtlKit.Synchronizer.Core.Models;
using MySqlConnector;

namespace EtlKit.Synchronizer.Engine.Adapters.Doris;

/// <summary>
/// Apache Doris FE MySQL 协议（<c>:9030</c>）大批量多行 <c>INSERT INTO ... WITH LABEL ... VALUES</c> 自适应回退写入辅助类。
/// 仅在目标网络防火墙未暴露 BE HTTP 端口（<c>:8040</c>）导致 HTTP Stream Load 无法直连或回退连接时启用；
/// 通过将每个微批次打包为大块多行语句（默认每条最多 5,000 行且不超过 2 MiB），避免逐行写入触发 BE <c>-235 Too many versions</c> 版本风暴，
/// 并借助 <c>WITH LABEL</c> 保持确定性幂等与强一致同步提交。
/// </summary>
internal static class DorisSqlBatchFallbackWriter
{
    private const int MaxRowsPerInsertUpperBound = 5_000;
    private const int MaxParametersPerStatement = 60_000;
    private const long MaxEstimatedStatementBytes = 2L * 1024 * 1024;

    /// <summary>
    /// 将单个 <see cref="RowBatch"/> 按安全行数与包体字节上限分片，通过 FE MySQL 协议批量写入 Doris 目标表。
    /// </summary>
    /// <param name="conn">已打开的 Doris FE <see cref="MySqlConnection"/> 连接。</param>
    /// <param name="qualifiedTable">已反引号转义的完整目标表名（如 <c>`target`.`Data`</c>）。</param>
    /// <param name="batch">待写入的归一化行批次。</param>
    /// <param name="batchLabel">当前批次的确定性幂等基础标签。</param>
    /// <param name="commandTimeoutSeconds">单条 SQL 命令超时秒数。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task WriteBatchAsync(
        MySqlConnection conn,
        string qualifiedTable,
        RowBatch batch,
        string batchLabel,
        int commandTimeoutSeconds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedTable);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchLabel);

        int colCount = batch.Columns.Count;
        if (colCount == 0)
        {
            throw new InvalidOperationException("批次列定义为空，无法生成 Doris FE 批量 INSERT 语句。");
        }

        // 每条 INSERT 最多 5,000 行且受 60,000 / 列数与 2 MiB 报文体双重限制，兼顾 Doris FE Nereids 解析性能与低 Rowset 版本数。
        int maxRowsPerStmt = Math.Max(1, Math.Min(batch.RowCount, Math.Min(MaxRowsPerInsertUpperBound, MaxParametersPerStatement / colCount)));
        string columnListSql = string.Join(", ", batch.Columns.Select(c => QuoteIdentifier(c.Name)));

        int rowIndex = 0;
        int chunkIndex = 0;

        while (rowIndex < batch.RowCount)
        {
            int chunkStart = rowIndex;
            long chunkBytes = 256;

            while (rowIndex < batch.RowCount && (rowIndex - chunkStart) < maxRowsPerStmt)
            {
                long rowBytes = EstimateRowSqlBytes(batch.Rows[rowIndex]);
                if (rowIndex > chunkStart && chunkBytes + rowBytes > MaxEstimatedStatementBytes)
                {
                    break;
                }

                chunkBytes += rowBytes;
                rowIndex++;
            }

            chunkIndex++;
            string chunkLabel = BuildChunkLabel(batchLabel, chunkIndex);
            await ExecuteChunkAsync(
                conn,
                qualifiedTable,
                columnListSql,
                chunkLabel,
                batch.Rows,
                chunkStart,
                rowIndex - chunkStart,
                colCount,
                commandTimeoutSeconds,
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 构造单分片的带 <c>WITH LABEL</c> 多行参数化 <c>INSERT INTO</c> 语句（供单元测试与执行复用）。
    /// </summary>
    internal static (string Sql, List<(string Name, object Value)> Parameters) BuildMultiRowInsertCommand(
        string qualifiedTable,
        string columnListSql,
        string chunkLabel,
        IReadOnlyList<object?[]> rows,
        int startIndex,
        int count,
        int colCount)
    {
        var sql = new StringBuilder(256 + (count * colCount * 6));
        sql.Append("INSERT INTO ")
            .Append(qualifiedTable)
            .Append(" WITH LABEL ")
            .Append(QuoteIdentifier(chunkLabel))
            .Append(" (")
            .Append(columnListSql)
            .Append(") VALUES ");

        var parameters = new List<(string Name, object Value)>(count * colCount);
        int paramIdx = 0;

        for (int r = 0; r < count; r++)
        {
            if (r > 0)
            {
                sql.Append(',');
            }

            sql.Append('(');
            object?[] row = rows[startIndex + r];
            for (int c = 0; c < colCount; c++)
            {
                if (c > 0)
                {
                    sql.Append(',');
                }

                string pName = $"@p{paramIdx++}";
                sql.Append(pName);
                parameters.Add((pName, NormalizeValueForDorisSql(row[c])));
            }

            sql.Append(')');
        }

        sql.Append(';');
        return (sql.ToString(), parameters);
    }

    private static async Task ExecuteChunkAsync(
        MySqlConnection conn,
        string qualifiedTable,
        string columnListSql,
        string chunkLabel,
        IReadOnlyList<object?[]> rows,
        int startIndex,
        int count,
        int colCount,
        int commandTimeoutSeconds,
        CancellationToken ct)
    {
        var (sql, parameters) = BuildMultiRowInsertCommand(
            qualifiedTable,
            columnListSql,
            chunkLabel,
            rows,
            startIndex,
            count,
            colCount);

        await using var cmd = new MySqlCommand(sql, conn)
        {
            CommandTimeout = commandTimeoutSeconds
        };

        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        try
        {
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (MySqlException ex) when (IsAlreadyFinishedLabelError(ex))
        {
            // 与 Stream Load 一致：若重试命中已完成的确定性标签，视为幂等成功跳过。
        }
    }

    private static object NormalizeValueForDorisSql(object? value) => value switch
    {
        null or DBNull => DBNull.Value,
        DateOnly dateOnly => dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly timeOnly => timeOnly.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.UtcDateTime,
        BigInteger bi => bi.ToString(CultureInfo.InvariantCulture),
        Guid guid => guid.ToString("D"),
        byte[] bytes => Convert.ToBase64String(bytes),
        _ => value
    };

    private static bool IsAlreadyFinishedLabelError(MySqlException ex) =>
        ex.Message.Contains("Label", StringComparison.OrdinalIgnoreCase) &&
        ex.Message.Contains("has already been used", StringComparison.OrdinalIgnoreCase);

    private static string BuildChunkLabel(string batchLabel, int chunkIndex)
    {
        string suffix = $"_c{chunkIndex}";
        int maxBase = 128 - suffix.Length;
        string trimmedBase = batchLabel.Length <= maxBase ? batchLabel : batchLabel[..maxBase];
        return string.Concat(trimmedBase, suffix);
    }

    private static long EstimateRowSqlBytes(object?[] row)
    {
        long bytes = 16;
        for (int i = 0; i < row.Length; i++)
        {
            bytes += row[i] switch
            {
                null or DBNull => 5,
                string s => 8 + (s.Length * 3L),
                byte[] b => 8 + (b.Length * 2L),
                _ => 24
            };
        }

        return bytes;
    }

    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"非法的 Doris 标识符: '{identifier}'。", nameof(identifier));
        }

        return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
    }
}
