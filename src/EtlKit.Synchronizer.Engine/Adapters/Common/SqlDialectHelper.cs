using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Engine.Adapters.Common;

/// <summary>
/// 提供跨关系型数据库适配器复用的 SQL 标识符安全校验、参数化增量查询构造、影子表命名、结构差异比对与双阈值微批次封包辅助方法。
/// </summary>
public static partial class SqlDialectHelper
{
    [GeneratedRegex(
        @"\b(DROP|ALTER|TRUNCATE|DELETE|INSERT|UPDATE|MERGE|EXEC|EXECUTE|CREATE|GRANT|REVOKE|INTO|COPY|CALL)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousSqlKeywordRegex();

    /// <summary>
    /// 校验数据库标识符（库名、Schema 名、表名、列名）合法性，拒绝空串、超长名称及任何控制字符（如空字节 <c>\0</c> 或换行符）。
    /// </summary>
    /// <param name="identifier">待校验的原始未加引号标识符。</param>
    /// <param name="paramName">参数名。</param>
    /// <returns>通过校验的原始标识符。</returns>
    public static string ValidateIdentifier(string identifier, string paramName = "identifier")
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("SQL 标识符不能为空或仅包含空白字符。", paramName);
        }

        if (identifier.Length > 128)
        {
            throw new ArgumentException($"SQL 标识符 '{identifier}' 长度超出 128 字符安全上限。", paramName);
        }

        // 逐字符拦截控制字符与空字节，杜绝注释截断或底层驱动 C 字符串截断注入
        foreach (char ch in identifier)
        {
            if (ch == '\0' || char.IsControl(ch))
            {
                throw new ArgumentException($"SQL 标识符 '{identifier}' 包含非法控制字符。", paramName);
            }
        }

        return identifier;
    }

    /// <summary>
    /// 校验任务可选的 <see cref="SyncTableTask.ParameterizedFilterSql"/> 片段，拦截多语句分号、SQL 注释及危险 DDL/DML 关键字。
    /// </summary>
    /// <param name="filterSql">不含前导 <c>WHERE</c> 的过滤表达式。</param>
    /// <returns>安全过滤表达式；为空时返回 <see langword="null"/>。</returns>
    public static string? ValidateParameterizedFilterSql(string? filterSql)
    {
        if (string.IsNullOrWhiteSpace(filterSql))
        {
            return null;
        }

        string trimmed = filterSql.Trim();
        if (trimmed.Contains(';') ||
            trimmed.Contains("--", StringComparison.Ordinal) ||
            trimmed.Contains("/*", StringComparison.Ordinal) ||
            trimmed.Contains("*/", StringComparison.Ordinal) ||
            trimmed.Contains('\0'))
        {
            throw new ArgumentException(
                "ParameterizedFilterSql 严禁包含分号多语句、SQL 注释符（-- 或 /* */）以及空字节。",
                nameof(filterSql));
        }

        if (DangerousSqlKeywordRegex().IsMatch(trimmed))
        {
            throw new ArgumentException(
                "ParameterizedFilterSql 检测到被禁止的 DDL/DML/执行类 SQL 关键字。",
                nameof(filterSql));
        }

        return trimmed;
    }

    /// <summary>
    /// 生成全量覆盖（<see cref="SyncMode.FullOverwrite"/>）专用的影子临时表名，格式为 <c>{target}__stg_{8位随机十六进制}</c>。
    /// </summary>
    /// <param name="targetTableName">正式目标表名称。</param>
    /// <param name="maxIdentifierLength">目标引擎标识符最大字符长度（如 PostgreSQL 为 63）。</param>
    /// <returns>符合引擎长度限制的唯一影子表名。</returns>
    public static string BuildStagingTableName(string targetTableName, int maxIdentifierLength = 63)
    {
        ValidateIdentifier(targetTableName, nameof(targetTableName));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIdentifierLength, 20);

        string suffix = $"__stg_{Guid.NewGuid().ToString("N")[..8]}";
        int maxPrefixLength = maxIdentifierLength - suffix.Length;
        string safePrefix = targetTableName.Length <= maxPrefixLength
            ? targetTableName
            : targetTableName[..maxPrefixLength];

        return string.Concat(safePrefix, suffix);
    }

    /// <summary>
    /// 解析源表在本次同步任务中需要提取的有序物理列清单（确保增量水位线列始终包含在读取投影中以便追踪高水位）。
    /// </summary>
    public static IReadOnlyList<ColumnSchema> ResolveSourceReadColumns(SyncTableTask task, TableSchema sourceSchema)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(sourceSchema);

        var orderedSource = sourceSchema.Columns.OrderBy(c => c.Ordinal).ToList();
        var includedMappings = task.ColumnMappings.Where(m => m.IsIncluded).ToList();
        if (includedMappings.Count == 0 && task.ColumnMappings.Count == 0)
        {
            return orderedSource;
        }

        var selected = new List<ColumnSchema>(includedMappings.Count + 1);
        foreach (var mapping in includedMappings)
        {
            var col = orderedSource.FirstOrDefault(c =>
                string.Equals(c.Name, mapping.SourceColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"列映射配置的源列 '{mapping.SourceColumn}' 在源表 '{sourceSchema.TableName}' 中不存在。");
            selected.Add(col);
        }

        if (!string.IsNullOrWhiteSpace(task.WatermarkColumn) &&
            !selected.Any(c => string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase)))
        {
            var wmCol = orderedSource.FirstOrDefault(c =>
                string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase));
            if (wmCol is not null)
            {
                selected.Add(wmCol);
            }
        }

        return selected;
    }

    /// <summary>
    /// 构造安全转义且参数化绑定增量水位线的源端查询 SQL。
    /// </summary>
    public static string BuildParameterizedSelectSql(
        string qualifiedTableName,
        IReadOnlyList<string> projectedExpressions,
        Func<string, string> quoteIdentifier,
        SyncTableTask task,
        TableSchema sourceSchema,
        string watermarkParamToken,
        out object? watermarkValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedTableName);
        ArgumentNullException.ThrowIfNull(projectedExpressions);
        ArgumentNullException.ThrowIfNull(quoteIdentifier);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(sourceSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(watermarkParamToken);

        watermarkValue = null;
        var sql = new StringBuilder(256)
            .Append("SELECT ").Append(string.Join(", ", projectedExpressions))
            .Append(" FROM ").Append(qualifiedTableName);

        var predicates = new List<string>(2);
        string? quotedWatermarkCol = null;

        // 非全量覆盖且指定了水位线列时，强制参数化绑定水位线并升序排列以保证高水位单调推进
        if (task.SyncMode != SyncMode.FullOverwrite && !string.IsNullOrWhiteSpace(task.WatermarkColumn))
        {
            var wmCol = sourceSchema.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"增量水位线列 '{task.WatermarkColumn}' 在源表 '{sourceSchema.TableName}' 中不存在。");

            quotedWatermarkCol = quoteIdentifier(wmCol.Name);
            if (!string.IsNullOrWhiteSpace(task.LastWatermarkValue))
            {
                watermarkValue = ParseWatermarkValue(task.LastWatermarkValue, wmCol.CanonicalType);
                predicates.Add($"{quotedWatermarkCol} > {watermarkParamToken}");
            }
        }

        if (ValidateParameterizedFilterSql(task.ParameterizedFilterSql) is { } safeFilter)
        {
            predicates.Add($"({safeFilter})");
        }

        if (predicates.Count > 0)
        {
            sql.Append(" WHERE ").Append(string.Join(" AND ", predicates));
        }

        if (quotedWatermarkCol is not null)
        {
            sql.Append(" ORDER BY ").Append(quotedWatermarkCol).Append(" ASC");
        }

        return sql.ToString();
    }

    /// <summary>
    /// 将持久化的字符串水位线还原为对应 <see cref="CanonicalDataType"/> 的强类型参数值。
    /// </summary>
    public static object ParseWatermarkValue(string rawWatermark, CanonicalDataType canonicalType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawWatermark);
        return canonicalType switch
        {
            CanonicalDataType.Int16 => short.Parse(rawWatermark, CultureInfo.InvariantCulture),
            CanonicalDataType.Int32 => int.Parse(rawWatermark, CultureInfo.InvariantCulture),
            CanonicalDataType.Int64 => long.Parse(rawWatermark, CultureInfo.InvariantCulture),
            CanonicalDataType.Decimal or CanonicalDataType.Int128 => decimal.Parse(rawWatermark, CultureInfo.InvariantCulture),
            CanonicalDataType.Float => float.Parse(rawWatermark, CultureInfo.InvariantCulture),
            CanonicalDataType.Double => double.Parse(rawWatermark, CultureInfo.InvariantCulture),
            CanonicalDataType.DateOnly => DateOnly.Parse(rawWatermark, CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue),
            CanonicalDataType.DateTimeUtc => DateTimeOffset.Parse(rawWatermark, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime,
            CanonicalDataType.DateTimeUnspecified => DateTime.Parse(rawWatermark, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            CanonicalDataType.Guid => Guid.Parse(rawWatermark),
            _ => rawWatermark
        };
    }

    /// <summary>
    /// 解析目标表在增量 Upsert 时使用的有效唯一键列名（优先取目标表物理主键，否则映射 <see cref="SyncTableTask.LogicalKeyColumns"/>）。
    /// </summary>
    public static IReadOnlyList<string> ResolveEffectiveTargetKeyColumns(SyncTableTask task, TableSchema targetSchema)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(targetSchema);

        if (targetSchema.HasPrimaryKey)
        {
            return targetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        }

        var keys = new List<string>(task.LogicalKeyColumns.Count);
        foreach (string logicalSourceKey in task.LogicalKeyColumns)
        {
            var mapping = task.ColumnMappings.FirstOrDefault(m =>
                m.IsIncluded && string.Equals(m.SourceColumn, logicalSourceKey, StringComparison.OrdinalIgnoreCase));
            string desiredTargetName = mapping is not null && !string.IsNullOrWhiteSpace(mapping.TargetColumn)
                ? mapping.TargetColumn
                : logicalSourceKey;

            var targetCol = targetSchema.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, desiredTargetName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"逻辑主键列 '{desiredTargetName}' 在目标表 '{targetSchema.TableName}' 中不存在。");
            keys.Add(targetCol.Name);
        }

        if (keys.Count == 0)
        {
            throw new InvalidOperationException($"目标表 '{targetSchema.TableName}' 缺少物理主键或有效逻辑键，无法执行 Upsert。");
        }

        return keys;
    }

    /// <summary>
    /// 判断源端期望的标准类型能否无损写入既有目标列的标准类型。
    /// </summary>
    public static bool AreCanonicalTypesCompatible(CanonicalDataType desired, CanonicalDataType existing, DbEngine targetEngine)
    {
        if (desired == existing)
        {
            return true;
        }

        if (desired == CanonicalDataType.Json && existing == CanonicalDataType.String)
        {
            return true;
        }

        if (targetEngine == DbEngine.Oracle &&
            desired is CanonicalDataType.Guid or CanonicalDataType.TimeOnly &&
            existing == CanonicalDataType.String)
        {
            return true;
        }

        return (desired, existing) switch
        {
            (CanonicalDataType.Boolean, CanonicalDataType.Int16 or CanonicalDataType.Int32 or CanonicalDataType.Decimal) when targetEngine == DbEngine.Oracle => true,
            (CanonicalDataType.Int16, CanonicalDataType.Int32 or CanonicalDataType.Int64 or CanonicalDataType.Decimal) => true,
            (CanonicalDataType.Int32, CanonicalDataType.Int64 or CanonicalDataType.Decimal) => true,
            (CanonicalDataType.Int64, CanonicalDataType.Decimal) => true,
            (CanonicalDataType.Float, CanonicalDataType.Double) => true,
            (CanonicalDataType.DateOnly, CanonicalDataType.DateTimeUnspecified or CanonicalDataType.DateTimeUtc) => true,
            _ => false
        };
    }

    /// <summary>
    /// 对比期望结构与既有目标结构，统一检测主键变更、多余列（禁止删列）、新增列、字符串扩宽与精度缩窄。
    /// </summary>
    public static List<SchemaDiffItem> BuildRelationalSchemaDiffs(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema,
        DbEngine targetEngine,
        Func<ColumnSchema, string> buildAddColumnSql,
        Func<ColumnSchema, int, string?> tryBuildWidenStringSql)
    {
        ArgumentNullException.ThrowIfNull(desiredTargetSchema);
        ArgumentNullException.ThrowIfNull(existingTargetSchema);

        var diffs = new List<SchemaDiffItem>();
        var desiredPks = desiredTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        var existingPks = existingTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        if (desiredPks.Count > 0 && !desiredPks.SequenceEqual(existingPks, StringComparer.OrdinalIgnoreCase))
        {
            diffs.Add(new SchemaDiffItem
            {
                DiffType = SchemaDiffType.PrimaryKeyMismatch,
                IsDestructive = true,
                Description = $"目标表主键列 ({string.Join(", ", existingPks)}) 与源期望主键 ({string.Join(", ", desiredPks)}) 不一致。"
            });
        }

        var existingByName = existingTargetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var desiredByName = desiredTargetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var extraCol in existingTargetSchema.Columns.Where(c => !desiredByName.ContainsKey(c.Name)))
        {
            diffs.Add(new SchemaDiffItem
            {
                DiffType = SchemaDiffType.DropColumn,
                ColumnName = extraCol.Name,
                IsDestructive = true,
                Description = $"目标表包含源端未映射的多余列 '{extraCol.Name}'，系统拒绝自动执行删列。"
            });
        }

        foreach (var desiredCol in desiredTargetSchema.Columns)
        {
            if (!existingByName.TryGetValue(desiredCol.Name, out var existingCol))
            {
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.AddColumn,
                    ColumnName = desiredCol.Name,
                    IsDestructive = false,
                    Description = $"在目标表新增可空列 '{desiredCol.Name}'。",
                    SqlStatement = buildAddColumnSql(desiredCol)
                });
                continue;
            }

            if (desiredCol.CanonicalType == CanonicalDataType.String && existingCol.CanonicalType == CanonicalDataType.String)
            {
                int existingCap = existingCol.MaxLength is null or <= 0 ? int.MaxValue : existingCol.MaxLength.Value;
                int desiredCap = desiredCol.MaxLength is null or <= 0 ? int.MaxValue : desiredCol.MaxLength.Value;
                if (desiredCap > existingCap)
                {
                    if (existingCol.IsPrimaryKey)
                    {
                        diffs.Add(new SchemaDiffItem
                        {
                            DiffType = SchemaDiffType.KeyColumnAlteration,
                            ColumnName = existingCol.Name,
                            IsDestructive = true,
                            Description = $"主键列 '{existingCol.Name}' 长度不足，禁止自动修改主键索引列定义。"
                        });
                    }
                    else if (tryBuildWidenStringSql(existingCol, desiredCap) is { } widenSql)
                    {
                        diffs.Add(new SchemaDiffItem
                        {
                            DiffType = SchemaDiffType.WidenColumn,
                            ColumnName = existingCol.Name,
                            IsDestructive = false,
                            Description = $"将非主键字符串列 '{existingCol.Name}' 安全扩宽。",
                            SqlStatement = widenSql
                        });
                    }
                }

                continue;
            }

            bool decimalNarrowed = desiredCol.CanonicalType == CanonicalDataType.Decimal &&
                                   existingCol.CanonicalType == CanonicalDataType.Decimal &&
                                   existingCol.Precision.HasValue &&
                                   desiredCol.Precision.HasValue &&
                                   (existingCol.Precision.Value < desiredCol.Precision.Value ||
                                    (existingCol.Scale ?? 0) < (desiredCol.Scale ?? 0));

            if (decimalNarrowed || !AreCanonicalTypesCompatible(desiredCol.CanonicalType, existingCol.CanonicalType, targetEngine))
            {
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.TypeNarrowingOrMismatch,
                    ColumnName = existingCol.Name,
                    IsDestructive = true,
                    Description = $"列 '{existingCol.Name}' 目标类型 ({existingCol.NativeType}) 窄于源类型或存在不兼容风险。"
                });
            }
        }

        return diffs;
    }

    /// <summary>估算单行对象数组在内存中的近似字节数。</summary>
    public static long EstimateRowBytes(object?[] row)
    {
        ArgumentNullException.ThrowIfNull(row);
        long bytes = 24L + (row.Length * 8L);
        for (int i = 0; i < row.Length; i++)
        {
            bytes += row[i] switch
            {
                null or DBNull => 0L,
                string s => 24L + ((long)s.Length * sizeof(char)),
                byte[] b => 24L + b.LongLength,
                decimal or Guid or DateTimeOffset => 16L,
                _ => 8L
            };
        }

        return bytes;
    }

    /// <summary>
    /// 从顺序流式 <see cref="DbDataReader"/> 中读取记录，并按行数与字节双阈值实时封包产出 <see cref="RowBatch"/>。
    /// </summary>
    public static async IAsyncEnumerable<RowBatch> PackReaderBatchesAsync(
        DbDataReader reader,
        IReadOnlyList<ColumnSchema> columns,
        Func<DbDataReader, int, ColumnSchema, CancellationToken, ValueTask<object?>> readCellAsync,
        int batchSize,
        long maxBatchBytes,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(readCellAsync);

        int effectiveBatchSize = Math.Max(1, batchSize);
        long effectiveMaxBytes = Math.Max(4096L, maxBatchBytes);
        int fieldCount = columns.Count;

        var rows = new List<object?[]>(Math.Min(effectiveBatchSize, 4096));
        long currentBytes = 0;
        long batchSequence = 0;

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new object?[fieldCount];
            for (int i = 0; i < fieldCount; i++)
            {
                row[i] = await readCellAsync(reader, i, columns[i], ct).ConfigureAwait(false);
            }

            rows.Add(row);
            currentBytes += EstimateRowBytes(row);

            if (rows.Count >= effectiveBatchSize || currentBytes >= effectiveMaxBytes)
            {
                batchSequence++;
                yield return new RowBatch(columns, rows, batchSequence, currentBytes);
                rows = new List<object?[]>(Math.Min(effectiveBatchSize, 4096));
                currentBytes = 0;
            }
        }

        if (rows.Count > 0)
        {
            batchSequence++;
            yield return new RowBatch(columns, rows, batchSequence, currentBytes);
        }
    }
}
