using System.Globalization;
using System.Numerics;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;

namespace EtlKit.Synchronizer.Engine.Pipeline;

/// <summary>
/// 统一跨库行数据归一化器，在数据流经 <c>EtlKit</c> 管道进入目标写入器之前，
/// 集中完成列映射投影、默认值填充、PostgreSQL 空字节剥离与时区对齐、Oracle 空字符串策略以及超 28 位高精度数值处理。
/// </summary>
public sealed class RowNormalizer
{
    private const int MaxDecimalSignificantDigits = 28;
    private static readonly BigInteger MaxDecimalUnscaled = new(decimal.MaxValue);

    /// <summary>初始化无状态的 <see cref="RowNormalizer"/> 实例。</summary>
    public RowNormalizer()
    {
    }

    /// <summary>根据源表结构、任务列映射、逻辑主键与目标引擎特性推导期望的目标表结构定义。</summary>
    public TableSchema ProjectTargetSchema(
        TableSchema sourceSchema,
        SyncTableTask task,
        DbEngine targetEngine,
        string? targetSchemaName)
    {
        ArgumentNullException.ThrowIfNull(sourceSchema);
        ArgumentNullException.ThrowIfNull(task);

        var orderedSource = sourceSchema.Columns.OrderBy(c => c.Ordinal).ToList();
        var activeMappings = task.ColumnMappings.Where(m => m.IsIncluded).ToList();
        bool hasExplicitMappings = task.ColumnMappings.Count > 0;

        var projectedColumns = new List<ColumnSchema>(hasExplicitMappings ? activeMappings.Count : orderedSource.Count);
        int ordinal = 0;

        if (!hasExplicitMappings)
        {
            foreach (var srcCol in orderedSource)
            {
                projectedColumns.Add(CloneAndAdaptColumn(srcCol, srcCol.Name, null, ordinal++, task, sourceSchema, targetEngine));
            }
        }
        else
        {
            foreach (var mapping in activeMappings)
            {
                var srcCol = orderedSource.FirstOrDefault(c =>
                    string.Equals(c.Name, mapping.SourceColumn, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"列映射引用的源列 '{mapping.SourceColumn}' 在源表 '{sourceSchema.TableName}' 中不存在。");

                string targetName = string.IsNullOrWhiteSpace(mapping.TargetColumn) ? srcCol.Name : mapping.TargetColumn;
                projectedColumns.Add(CloneAndAdaptColumn(srcCol, targetName, mapping.TargetTypeOverride, ordinal++, task, sourceSchema, targetEngine));
            }
        }

        return new TableSchema
        {
            Engine = targetEngine,
            SourceEngine = sourceSchema.Engine,
            SchemaName = targetSchemaName,
            TableName = task.TargetTable,
            Comment = sourceSchema.Comment,
            Columns = projectedColumns
        };
    }

    /// <summary>对单个微批次执行列投影、空值回退及跨库边界数据清洗，返回可直接交付 <c>IDbTargetWriter</c> 的新 <see cref="RowBatch"/>。</summary>
    public RowBatch NormalizeBatch(
        RowBatch sourceBatch,
        SyncTableTask task,
        DbEngine targetEngine,
        TableSchema effectiveTargetSchema)
    {
        ArgumentNullException.ThrowIfNull(sourceBatch);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(effectiveTargetSchema);

        var bindings = BuildColumnBindings(sourceBatch.Columns, task, effectiveTargetSchema);
        var targetColumns = bindings.Select(b => b.TargetColumn).ToList();
        var normalizedRows = new List<object?[]>(sourceBatch.RowCount);
        long estimatedBytes = 0;

        for (int r = 0; r < sourceBatch.RowCount; r++)
        {
            object?[] srcRow = sourceBatch.Rows[r];
            var dstRow = new object?[bindings.Count];
            for (int c = 0; c < bindings.Count; c++)
            {
                dstRow[c] = NormalizeCellValue(srcRow[bindings[c].SourceOrdinal], bindings[c], task, targetEngine);
            }

            normalizedRows.Add(dstRow);
            estimatedBytes += SqlDialectHelper.EstimateRowBytes(dstRow);
        }

        return new RowBatch(targetColumns, normalizedRows, sourceBatch.BatchSequence, estimatedBytes);
    }

    private static ColumnSchema CloneAndAdaptColumn(
        ColumnSchema srcCol,
        string targetColumnName,
        CanonicalDataType? typeOverride,
        int ordinal,
        SyncTableTask task,
        TableSchema sourceSchema,
        DbEngine targetEngine)
    {
        CanonicalDataType effectiveCanonical = typeOverride ?? srcCol.CanonicalType;
        bool isPk = srcCol.IsPrimaryKey;
        int? pkOrdinal = srcCol.PrimaryKeyOrdinal;

        // 当源表没有物理主键但用户配置了 LogicalKeyColumns 时，自动建表阶段将逻辑键提升为主键以支撑 Upsert
        if (!sourceSchema.HasPrimaryKey && task.LogicalKeyColumns.Count > 0)
        {
            int logicalIdx = task.LogicalKeyColumns.FindIndex(k => string.Equals(k, srcCol.Name, StringComparison.OrdinalIgnoreCase));
            if (logicalIdx >= 0)
            {
                isPk = true;
                pkOrdinal = logicalIdx + 1;
            }
        }

        bool isNullable = !isPk && srcCol.IsNullable;

        // Oracle 视空字符串 "" 为 SQL NULL：默认策略在异构自动建表时将非主键文本列放宽为可空，防止源端 "" 触发 ORA-01400
        if (targetEngine == DbEngine.Oracle && sourceSchema.Engine != DbEngine.Oracle &&
            task.OracleEmptyStringPolicy == OracleEmptyStringPolicy.RelaxColumnNullability &&
            !isPk && effectiveCanonical is CanonicalDataType.String or CanonicalDataType.Json)
        {
            isNullable = true;
        }

        return new ColumnSchema
        {
            Name = targetColumnName,
            Ordinal = ordinal,
            NativeType = typeOverride is null && sourceSchema.Engine == targetEngine ? srcCol.NativeType : string.Empty,
            CanonicalType = effectiveCanonical,
            MaxLength = srcCol.MaxLength,
            Precision = srcCol.Precision,
            Scale = srcCol.Scale,
            IsNullable = isNullable,
            IsPrimaryKey = isPk,
            PrimaryKeyOrdinal = pkOrdinal,
            IsAutoIncrement = srcCol.IsAutoIncrement,
            IsIdentityAlways = false,
            DefaultExpression = sourceSchema.Engine == targetEngine ? srcCol.DefaultExpression : null,
            Comment = srcCol.Comment
        };
    }

    private static List<ColumnBinding> BuildColumnBindings(
        IReadOnlyList<ColumnSchema> sourceBatchColumns,
        SyncTableTask task,
        TableSchema effectiveTargetSchema)
    {
        var sourceIndexByName = new Dictionary<string, int>(sourceBatchColumns.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < sourceBatchColumns.Count; i++)
        {
            sourceIndexByName.TryAdd(sourceBatchColumns[i].Name, i);
        }

        var targetByName = effectiveTargetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var bindings = new List<ColumnBinding>(sourceBatchColumns.Count);

        if (task.ColumnMappings.Count == 0)
        {
            foreach (var srcCol in sourceBatchColumns)
            {
                if (targetByName.TryGetValue(srcCol.Name, out var targetCol))
                {
                    bindings.Add(new ColumnBinding(sourceIndexByName[srcCol.Name], targetCol, null, false));
                }
            }
        }
        else
        {
            foreach (var mapping in task.ColumnMappings.Where(m => m.IsIncluded))
            {
                if (!sourceIndexByName.TryGetValue(mapping.SourceColumn, out int srcOrdinal))
                {
                    throw new InvalidOperationException($"源微批次缺少映射所需的源列 '{mapping.SourceColumn}'。");
                }

                string desiredTarget = string.IsNullOrWhiteSpace(mapping.TargetColumn) ? mapping.SourceColumn : mapping.TargetColumn;
                if (!targetByName.TryGetValue(desiredTarget, out var targetCol))
                {
                    throw new InvalidOperationException($"目标表 '{effectiveTargetSchema.TableName}' 缺少映射目标列 '{desiredTarget}'。");
                }

                bindings.Add(new ColumnBinding(srcOrdinal, targetCol, mapping.DefaultValueWhenNull, mapping.TargetTypeOverride.HasValue));
            }
        }

        if (bindings.Count == 0)
        {
            throw new InvalidOperationException($"源表 '{task.SourceTable}' 与目标表 '{effectiveTargetSchema.TableName}' 之间无有效映射列。");
        }

        return bindings;
    }

    private static object? NormalizeCellValue(object? rawValue, ColumnBinding binding, SyncTableTask task, DbEngine targetEngine)
    {
        var targetCol = binding.TargetColumn;
        if (rawValue is null or DBNull)
        {
            if (binding.DefaultValueWhenNull is null)
            {
                return null;
            }

            rawValue = CoerceFromText(binding.DefaultValueWhenNull, targetCol.CanonicalType);
        }

        if (targetCol.CanonicalType is CanonicalDataType.Decimal or CanonicalDataType.Int128)
        {
            rawValue = NormalizeHighPrecisionNumeric(rawValue, targetCol, task.HighPrecisionNumericPolicy, targetEngine);
        }
        else if (binding.HasTypeOverride)
        {
            rawValue = CoerceToCanonicalType(rawValue, targetCol.CanonicalType);
        }

        // PostgreSQL 专属防御：剥离字符串中的 \0 字节（防止 UTF8 22021 报错），并对齐 DateTimeKind
        if (targetEngine == DbEngine.Postgres)
        {
            if (rawValue is string pgStr && pgStr.Contains('\0'))
            {
                rawValue = pgStr.Replace("\0", string.Empty, StringComparison.Ordinal);
            }
            else if (targetCol.CanonicalType == CanonicalDataType.DateTimeUtc)
            {
                rawValue = NormalizeDateTimeUtc(rawValue);
            }
            else if (targetCol.CanonicalType == CanonicalDataType.DateTimeUnspecified)
            {
                rawValue = NormalizeDateTimeUnspecified(rawValue);
            }
        }

        // MySQL 专属防御：将来自 SQL Server DATETIMEOFFSET / Oracle TIMESTAMP WITH TIME ZONE 的 DateTimeOffset 统一转为 UTC DateTime，防止 MySqlBulkCopy 强转崩溃
        if (targetEngine == DbEngine.MySql && rawValue is DateTimeOffset mysqlDto)
        {
            rawValue = mysqlDto.UtcDateTime;
        }

        // Oracle 专属防御：按策略处理非空目标列中的空字符串 ""
        if (targetEngine == DbEngine.Oracle && rawValue is string { Length: 0 } oraStr && !targetCol.IsNullable)
        {
            return task.OracleEmptyStringPolicy switch
            {
                OracleEmptyStringPolicy.ReplaceWithSingleSpace => " ",
                OracleEmptyStringPolicy.FailOnEmpty => throw new InvalidOperationException(
                    $"目标 Oracle 表非空列 '{targetCol.Name}' 遇到空字符串 \"\"，策略 FailOnEmpty 拒绝写入。"),
                _ => oraStr
            };
        }

        return rawValue;
    }

    private static object NormalizeHighPrecisionNumeric(
        object value,
        ColumnSchema targetCol,
        HighPrecisionNumericPolicy policy,
        DbEngine targetEngine)
    {
        if (value is decimal dec)
        {
            return dec;
        }

        string numericText = value switch
        {
            string s => s.Trim(),
            Int128 i128 => i128.ToString(CultureInfo.InvariantCulture),
            BigInteger bi => bi.ToString(CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0"
        };

        // 必须同时校验有效数字 <= 28 且非零小数位 <= 28，否则 decimal.TryParse 会对 scale > 28 的极小数静默归零，导致 FailOnOverflow 失效
        if (CountSignificantDigits(numericText) <= MaxDecimalSignificantDigits &&
            CountEffectiveFractionalDigits(numericText) <= MaxDecimalSignificantDigits &&
            decimal.TryParse(numericText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal exactDecimal))
        {
            return exactDecimal;
        }

        return policy switch
        {
            HighPrecisionNumericPolicy.FailOnOverflow => throw new OverflowException(
                $"列 '{targetCol.Name}' 的高精度数值 '{numericText}' 超出 .NET decimal 28 位有效数字或小数位精度上限。"),
            HighPrecisionNumericPolicy.RoundToDecimal28 => RoundNumericTextToDecimal28(numericText, targetCol.Name),
            HighPrecisionNumericPolicy.PassThroughAsStringOrRound =>
                targetEngine is DbEngine.Doris or DbEngine.Oracle or DbEngine.MySql
                    ? numericText
                    : RoundNumericTextToDecimal28(numericText, targetCol.Name),
            _ => RoundNumericTextToDecimal28(numericText, targetCol.Name)
        };
    }

    private static decimal RoundNumericTextToDecimal28(string text, string columnName)
    {
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        bool isNegative = false;
        if (span.Length > 0 && (span[0] == '-' || span[0] == '+'))
        {
            isNegative = span[0] == '-';
            span = span[1..];
        }

        int dotIndex = span.IndexOf('.');
        string digitsOnly = dotIndex < 0 ? span.ToString() : string.Concat(span[..dotIndex], span[(dotIndex + 1)..]);
        int scale = dotIndex < 0 ? 0 : span.Length - dotIndex - 1;

        if (!BigInteger.TryParse(digitsOnly, NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger unscaled))
        {
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsed)
                ? parsed
                : throw new FormatException($"列 '{columnName}' 包含非法数值格式 '{text}'。");
        }

        if (BigInteger.Abs(unscaled).ToString(CultureInfo.InvariantCulture).Length - scale > MaxDecimalSignificantDigits + 1)
        {
            throw new OverflowException($"列 '{columnName}' 的数值 '{text}' 整数部分超出 .NET decimal 最大表示范围。");
        }

        // 采用 AwayFromZero 逐位裁剪多余小数位：同时约束 scale <= 28、有效位数 <= 28 及 96-bit 上限，防止高小数位极小数漏出循环误抛 OverflowException
        while (scale > 0 && (scale > 28 || unscaled > MaxDecimalUnscaled || CountDigits(unscaled) > MaxDecimalSignificantDigits))
        {
            BigInteger quotient = BigInteger.DivRem(unscaled, 10, out BigInteger remainder);
            unscaled = remainder >= 5 ? quotient + BigInteger.One : quotient;
            scale--;
        }

        if (unscaled > MaxDecimalUnscaled || scale > 28)
        {
            throw new OverflowException($"列 '{columnName}' 的数值 '{text}' 超出 .NET decimal 容量上限。");
        }

        return new decimal(
            (int)(unscaled & 0xFFFFFFFF),
            (int)((unscaled >> 32) & 0xFFFFFFFF),
            (int)((unscaled >> 64) & 0xFFFFFFFF),
            isNegative && unscaled != BigInteger.Zero,
            (byte)scale);
    }

    private static int CountEffectiveFractionalDigits(string numericText)
    {
        if (numericText.IndexOfAny(['e', 'E']) >= 0)
        {
            return MaxDecimalSignificantDigits + 1;
        }

        int dotIndex = numericText.IndexOf('.');
        if (dotIndex < 0)
        {
            return 0;
        }

        ReadOnlySpan<char> frac = numericText.AsSpan(dotIndex + 1).TrimEnd('0');
        int count = 0;
        foreach (char ch in frac)
        {
            if (char.IsAsciiDigit(ch))
            {
                count++;
            }
        }

        return count;
    }

    private static int CountDigits(BigInteger nonNegative) =>
        nonNegative.IsZero ? 1 : nonNegative.ToString(CultureInfo.InvariantCulture).Length;

    private static int CountSignificantDigits(string numericText)
    {
        int count = 0;
        bool seenNonZero = false;
        foreach (char ch in numericText)
        {
            if (ch is 'e' or 'E')
            {
                return MaxDecimalSignificantDigits + 1;
            }

            if (char.IsAsciiDigit(ch))
            {
                if (ch != '0')
                {
                    seenNonZero = true;
                }

                if (seenNonZero)
                {
                    count++;
                }
            }
        }

        return count == 0 ? 1 : count;
    }

    private static DateTime NormalizeDateTimeUtc(object value) => value switch
    {
        DateTime dt => dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
        },
        DateTimeOffset dto => dto.UtcDateTime,
        DateOnly d => new DateTime(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Utc),
        string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime,
        _ => DateTime.SpecifyKind(Convert.ToDateTime(value, CultureInfo.InvariantCulture), DateTimeKind.Utc)
    };

    private static DateTime NormalizeDateTimeUnspecified(object value) => value switch
    {
        DateTime dt => dt.Kind == DateTimeKind.Unspecified ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Unspecified),
        DateTimeOffset dto => DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Unspecified),
        DateOnly d => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified),
        string s => DateTime.SpecifyKind(DateTime.Parse(s, CultureInfo.InvariantCulture), DateTimeKind.Unspecified),
        _ => DateTime.SpecifyKind(Convert.ToDateTime(value, CultureInfo.InvariantCulture), DateTimeKind.Unspecified)
    };

    private static object CoerceFromText(string text, CanonicalDataType canonicalType) => canonicalType switch
    {
        CanonicalDataType.Boolean => bool.TryParse(text, out bool b) ? b : text != "0",
        CanonicalDataType.Int16 => short.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.Int32 => int.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.Int64 => long.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.Float => float.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.Double => double.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.Decimal or CanonicalDataType.Int128 => text,
        CanonicalDataType.DateOnly => DateOnly.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.TimeOnly => TimeOnly.Parse(text, CultureInfo.InvariantCulture),
        CanonicalDataType.DateTimeUtc => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime,
        CanonicalDataType.DateTimeUnspecified => DateTime.SpecifyKind(DateTime.Parse(text, CultureInfo.InvariantCulture), DateTimeKind.Unspecified),
        CanonicalDataType.Guid => Guid.Parse(text),
        CanonicalDataType.Bytes => Convert.FromBase64String(text),
        _ => text
    };

    private static object CoerceToCanonicalType(object value, CanonicalDataType canonicalType) => canonicalType switch
    {
        CanonicalDataType.String or CanonicalDataType.Json => value switch
        {
            string s => s,
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        },
        CanonicalDataType.Boolean => value is bool b ? b : Convert.ToBoolean(value, CultureInfo.InvariantCulture),
        CanonicalDataType.Int16 => value is short s16 ? s16 : Convert.ToInt16(value, CultureInfo.InvariantCulture),
        CanonicalDataType.Int32 => value is int i32 ? i32 : Convert.ToInt32(value, CultureInfo.InvariantCulture),
        CanonicalDataType.Int64 => value is long i64 ? i64 : Convert.ToInt64(value, CultureInfo.InvariantCulture),
        CanonicalDataType.Float => value is float f32 ? f32 : Convert.ToSingle(value, CultureInfo.InvariantCulture),
        CanonicalDataType.Double => value is double f64 ? f64 : Convert.ToDouble(value, CultureInfo.InvariantCulture),
        CanonicalDataType.Guid => value is Guid g ? g : Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!),
        _ => value
    };

    private sealed record ColumnBinding(int SourceOrdinal, ColumnSchema TargetColumn, string? DefaultValueWhenNull, bool HasTypeOverride);
}
