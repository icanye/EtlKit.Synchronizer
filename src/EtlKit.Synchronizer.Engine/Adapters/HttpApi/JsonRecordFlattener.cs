using System.Globalization;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Engine.Adapters.HttpApi;

/// <summary>
/// JSON 深度节点提取与嵌套数组一维化展平引擎：
/// <list type="bullet">
///   <item>支持按点路径（如 <c>data.result.items</c>、<c>一级属性.二级属性.三级属性</c>、<c>items[0].sku</c>）精准定位数据集合与字段；</item>
///   <item>支持按 <see cref="HttpApiSourceConfig.UnwindArrayPaths"/> 将“一级对象 + 二级/多级嵌套数组”展开为扁平一维行数据，同时继承父节点属性；</item>
///   <item>支持从展平样本自动推断 <see cref="TableSchema"/> 并输出与目标列严格对齐的 <c>object?[]</c> 行数组。</item>
/// </list>
/// </summary>
public static class JsonRecordFlattener
{
    /// <summary>
    /// 按点号与可选数组下标路径（如 <c>data.result.items</c>、<c>orders[0].customer.name</c>）从 JSON 根节点读取子元素。
    /// </summary>
    /// <param name="root">JSON 根节点。</param>
    /// <param name="path">深度属性路径（为空时直接返回 <paramref name="root"/>）。</param>
    /// <param name="found">命中时输出的 <see cref="JsonElement"/>。</param>
    /// <returns>命中返回 <see langword="true"/>，路径不存在或类型不匹配返回 <see langword="false"/>。</returns>
    public static bool TrySelectPath(JsonElement root, string? path, out JsonElement found)
    {
        found = root;
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string normalized = path.Trim();
        if (normalized.StartsWith("$.", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        else if (normalized == "$")
        {
            return true;
        }

        JsonElement current = root;
        foreach (string rawSegment in normalized.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            string segment = rawSegment.Trim();
            int bracketIdx = segment.IndexOf('[');
            string propName = bracketIdx >= 0 ? segment[..bracketIdx] : segment;

            if (!string.IsNullOrEmpty(propName))
            {
                if (current.ValueKind != JsonValueKind.Object ||
                    !TryGetPropertyCaseInsensitive(current, propName, out current))
                {
                    found = default;
                    return false;
                }
            }

            // 支持连续数组下标访问，如 matrix[0][1]
            int pos = bracketIdx;
            while (pos >= 0 && pos < segment.Length)
            {
                int closeIdx = segment.IndexOf(']', pos + 1);
                if (closeIdx < 0)
                {
                    found = default;
                    return false;
                }

                string idxText = segment[(pos + 1)..closeIdx].Trim();
                if (!int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int arrayIdx) ||
                    arrayIdx < 0 ||
                    current.ValueKind != JsonValueKind.Array ||
                    arrayIdx >= current.GetArrayLength())
                {
                    found = default;
                    return false;
                }

                current = current[arrayIdx];
                pos = segment.IndexOf('[', closeIdx + 1);
            }
        }

        found = current;
        return true;
    }

    /// <summary>
    /// 将深度路径命中的标量 JSON 元素转换为字符串（常用于提取认证令牌、分页游标、下一页 URL）。
    /// </summary>
    public static string? ExtractScalarString(JsonElement root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !TrySelectPath(root, path, out JsonElement el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.GetRawText()
        };
    }

    /// <summary>
    /// 从 API 响应 JSON 中提取并展平一维行字典列表，同时返回展开前的原始顶层条数（供分页终止条件准确判断 <c>rawCount &lt; pageSize</c>）。
    /// </summary>
    /// <param name="responseRoot">完整响应 JSON 根节点。</param>
    /// <param name="config">HTTP API 源配置（包含 <c>DataPath</c>、<c>UnwindArrayPaths</c>、<c>FieldMappings</c> 等）。</param>
    /// <param name="rawItemCount">输出展开前目标节点中的原始记录条数。</param>
    /// <returns>展平后的扁平一维行字典列表（每行键为规范化后的源列名，值为 .NET 标量或 JSON 文本）。</returns>
    public static List<Dictionary<string, object?>> ExtractFlattenedRows(
        JsonElement responseRoot,
        HttpApiSourceConfig config,
        out int rawItemCount)
    {
        ArgumentNullException.ThrowIfNull(config);
        rawItemCount = 0;

        if (!TrySelectPath(responseRoot, config.DataPath, out JsonElement dataNode) ||
            dataNode.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return [];
        }

        // 若目标深度节点为数组则逐项处理；若为单个对象则自动包装为 1 条记录
        var rawItems = new List<JsonElement>();
        if (dataNode.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in dataNode.EnumerateArray())
            {
                rawItems.Add(item);
            }
        }
        else if (dataNode.ValueKind == JsonValueKind.Object)
        {
            rawItems.Add(dataNode);
        }
        else
        {
            return [];
        }

        rawItemCount = rawItems.Count;
        if (rawItemCount == 0)
        {
            return [];
        }

        string sep = string.IsNullOrEmpty(config.ColumnNameSeparator) ? "_" : config.ColumnNameSeparator;
        List<string> unwindPaths = config.UnwindArrayPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .ToList();

        var flattenedRows = new List<Dictionary<string, object?>>(rawItemCount);

        foreach (JsonElement item in rawItems)
        {
            // 先执行多级数组展开（若未配置 UnwindArrayPaths，则保持原始 1 条记录上下文）
            List<Dictionary<string, JsonElement>> contexts = ExpandContexts(item, unwindPaths, config.PreserveEmptyUnwindParent);

            foreach (Dictionary<string, JsonElement> ctx in contexts)
            {
                Dictionary<string, object?> row = config.FieldMappings.Count > 0
                    ? ProjectExplicitMappings(ctx, config.FieldMappings, sep)
                    : FlattenContextAuto(ctx, config.FlattenNestedObjects, sep);

                if (row.Count > 0)
                {
                    flattenedRows.Add(row);
                }
            }
        }

        return flattenedRows;
    }

    /// <summary>
    /// 基于展平后的样本行推断跨库标准 <see cref="TableSchema"/>（供自动建表、列映射预览与管道归一化使用）。
    /// </summary>
    public static TableSchema InferTableSchema(
        IReadOnlyList<Dictionary<string, object?>> sampleRows,
        HttpApiSourceConfig config,
        string virtualTableName)
    {
        ArgumentNullException.ThrowIfNull(config);

        var columns = new List<ColumnSchema>();
        string sep = string.IsNullOrEmpty(config.ColumnNameSeparator) ? "_" : config.ColumnNameSeparator;

        if (config.FieldMappings.Count > 0)
        {
            for (int i = 0; i < config.FieldMappings.Count; i++)
            {
                ApiFieldMapping mapping = config.FieldMappings[i];
                string colName = ResolveMappedColumnName(mapping, sep);
                (CanonicalDataType inferredType, int? maxLen, bool hasNull) =
                    InferColumnStats(sampleRows, colName, mapping.CanonicalType);

                columns.Add(new ColumnSchema
                {
                    Name = colName,
                    Ordinal = i,
                    NativeType = inferredType.ToString().ToLowerInvariant(),
                    CanonicalType = inferredType,
                    MaxLength = maxLen,
                    Precision = inferredType == CanonicalDataType.Decimal ? 28 : null,
                    Scale = inferredType == CanonicalDataType.Decimal ? 6 : null,
                    IsNullable = mapping.IsNullable || hasNull,
                    IsPrimaryKey = false,
                    IsAutoIncrement = false
                });
            }
        }
        else
        {
            var orderedNames = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Dictionary<string, object?> row in sampleRows)
            {
                foreach (string key in row.Keys)
                {
                    if (seen.Add(key))
                    {
                        orderedNames.Add(key);
                    }
                }
            }

            for (int i = 0; i < orderedNames.Count; i++)
            {
                string colName = orderedNames[i];
                (CanonicalDataType inferredType, int? maxLen, bool hasNull) =
                    InferColumnStats(sampleRows, colName, null);

                columns.Add(new ColumnSchema
                {
                    Name = colName,
                    Ordinal = i,
                    NativeType = inferredType.ToString().ToLowerInvariant(),
                    CanonicalType = inferredType,
                    MaxLength = maxLen,
                    Precision = inferredType == CanonicalDataType.Decimal ? 28 : null,
                    Scale = inferredType == CanonicalDataType.Decimal ? 6 : null,
                    IsNullable = true || hasNull,
                    IsPrimaryKey = false,
                    IsAutoIncrement = false
                });
            }
        }

        return new TableSchema
        {
            Engine = DbEngine.HttpApi,
            SourceEngine = DbEngine.HttpApi,
            SchemaName = null,
            TableName = string.IsNullOrWhiteSpace(virtualTableName) ? "api_source" : virtualTableName.Trim(),
            Columns = columns
        };
    }

    /// <summary>
    /// 将单条展平字典严格按 <paramref name="columns"/> 顺序投影为 <c>object?[]</c> 行数组，同时返回估算字节数。
    /// </summary>
    public static object?[] ProjectRowValues(
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<ColumnSchema> columns,
        out long estimatedBytes)
    {
        var values = new object?[columns.Count];
        long bytes = 32;

        for (int i = 0; i < columns.Count; i++)
        {
            ColumnSchema col = columns[i];
            if (row.TryGetValue(col.Name, out object? rawVal) && rawVal is not null)
            {
                object? converted = CoerceToCanonical(rawVal, col.CanonicalType);
                values[i] = converted;
                bytes += EstimateValueBytes(converted);
            }
            else
            {
                values[i] = null;
                bytes += 8;
            }
        }

        estimatedBytes = bytes;
        return values;
    }

    /// <summary>
    /// 将单条原始 JSON 记录按 <paramref name="unwindPaths"/> 逐层笛卡尔展开为多个逻辑上下文：
    /// 键 <c>""</c> 存放根记录对象，每个展开路径（如 <c>"items"</c>）存放当前展开的子元素。
    /// </summary>
    private static List<Dictionary<string, JsonElement>> ExpandContexts(
        JsonElement rootItem,
        IReadOnlyList<string> unwindPaths,
        bool preserveEmptyParent)
    {
        var current = new List<Dictionary<string, JsonElement>>
        {
            new(StringComparer.OrdinalIgnoreCase) { [string.Empty] = rootItem }
        };

        foreach (string unwindPath in unwindPaths)
        {
            var next = new List<Dictionary<string, JsonElement>>();

            foreach (Dictionary<string, JsonElement> ctx in current)
            {
                if (TryResolveFromContext(ctx, unwindPath, out JsonElement targetArray) &&
                    targetArray.ValueKind == JsonValueKind.Array &&
                    targetArray.GetArrayLength() > 0)
                {
                    foreach (JsonElement child in targetArray.EnumerateArray())
                    {
                        var cloned = new Dictionary<string, JsonElement>(ctx, StringComparer.OrdinalIgnoreCase)
                        {
                            [unwindPath] = child
                        };
                        next.Add(cloned);
                    }
                }
                else if (preserveEmptyParent)
                {
                    // LEFT JOIN 语义：当二级数组为空或缺失时，保留外层父节点属性，子数组路径对应值为空
                    var cloned = new Dictionary<string, JsonElement>(ctx, StringComparer.OrdinalIgnoreCase);
                    next.Add(cloned);
                }
            }

            current = next;
            if (current.Count == 0)
            {
                break;
            }
        }

        return current;
    }

    /// <summary>
    /// 优先从已展开的子数组上下文前缀命中字段（如 <c>items.sku</c> 命中已展开的 <c>items</c> 子元素中的 <c>sku</c>），
    /// 否则回退到根对象按深度路径查找（如 <c>customer.profile.name</c>）。
    /// </summary>
    private static bool TryResolveFromContext(
        Dictionary<string, JsonElement> ctx,
        string path,
        out JsonElement found)
    {
        // 精确命中已展开的标量数组元素（如 tags = ["a", "b"] 展开后访问 tags）
        if (ctx.TryGetValue(path, out found))
        {
            return true;
        }

        // 按最长前缀匹配已展开的子数组节点，支持多级级联展开（如 departments -> departments.teams -> departments.teams.members）
        string? bestPrefix = null;
        foreach (string key in ctx.Keys)
        {
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            if (path.StartsWith(key + ".", StringComparison.OrdinalIgnoreCase) &&
                (bestPrefix is null || key.Length > bestPrefix.Length))
            {
                bestPrefix = key;
            }
        }

        if (bestPrefix is not null)
        {
            string relativePath = path[(bestPrefix.Length + 1)..];
            return TrySelectPath(ctx[bestPrefix], relativePath, out found);
        }

        return ctx.TryGetValue(string.Empty, out JsonElement root) &&
               TrySelectPath(root, path, out found);
    }

    private static Dictionary<string, object?> ProjectExplicitMappings(
        Dictionary<string, JsonElement> ctx,
        IReadOnlyList<ApiFieldMapping> mappings,
        string sep)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (ApiFieldMapping mapping in mappings)
        {
            string targetCol = ResolveMappedColumnName(mapping, sep);
            if (TryResolveFromContext(ctx, mapping.SourcePath.Trim(), out JsonElement el))
            {
                row[targetCol] = ExtractJsonValue(el);
            }
            else
            {
                row[targetCol] = null;
            }
        }

        return row;
    }

    private static Dictionary<string, object?> FlattenContextAuto(
        Dictionary<string, JsonElement> ctx,
        bool flattenNestedObjects,
        string sep)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var unwoundPaths = new HashSet<string>(
            ctx.Keys.Where(k => !string.IsNullOrEmpty(k)),
            StringComparer.OrdinalIgnoreCase);

        if (ctx.TryGetValue(string.Empty, out JsonElement root))
        {
            FlattenElement(root, prefix: string.Empty, dotPath: string.Empty, unwoundPaths, flattenNestedObjects, sep, row);
        }

        // 按路径深度升序展平已展开的子数组元素，确保子元素字段全部并入同一行一维字典
        foreach (string unwindKey in unwoundPaths.OrderBy(k => k.Length))
        {
            string colPrefix = NormalizePathToColumnName(unwindKey, sep);
            FlattenElement(ctx[unwindKey], colPrefix, unwindKey, unwoundPaths, flattenNestedObjects, sep, row);
        }

        return row;
    }

    private static void FlattenElement(
        JsonElement element,
        string prefix,
        string dotPath,
        HashSet<string> unwoundPaths,
        bool flattenNestedObjects,
        string sep,
        Dictionary<string, object?> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    string childDotPath = string.IsNullOrEmpty(dotPath) ? prop.Name : $"{dotPath}.{prop.Name}";
                    // 已纳入 UnwindArrayPaths 的嵌套数组节点跳过原始 JSON 序列化，改由展开后的子元素单独展平写入
                    if (unwoundPaths.Contains(childDotPath))
                    {
                        continue;
                    }

                    string childColName = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}{sep}{prop.Name}";

                    if (prop.Value.ValueKind == JsonValueKind.Object && flattenNestedObjects)
                    {
                        FlattenElement(prop.Value, childColName, childDotPath, unwoundPaths, flattenNestedObjects, sep, target);
                    }
                    else
                    {
                        target[childColName] = ExtractJsonValue(prop.Value);
                    }
                }

                break;

            default:
                if (!string.IsNullOrEmpty(prefix))
                {
                    target[prefix] = ExtractJsonValue(element);
                }

                break;
        }
    }

    private static object? ExtractJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => el.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => el.TryGetInt64(out long l)
            ? l
            : el.TryGetDecimal(out decimal d)
                ? d
                : el.GetDouble(),
        // 未展开的数组或对象以紧凑 JSON 字符串保存，匹配 CanonicalDataType.Json
        JsonValueKind.Array or JsonValueKind.Object => el.GetRawText(),
        _ => el.GetRawText()
    };

    private static (CanonicalDataType Type, int? MaxLength, bool HasNull) InferColumnStats(
        IReadOnlyList<Dictionary<string, object?>> sampleRows,
        string colName,
        CanonicalDataType? typeOverride)
    {
        bool hasNull = false;
        int maxStringLen = 0;
        bool sawBool = false;
        bool sawInt = false;
        bool sawDecimal = false;
        bool sawDouble = false;
        bool sawDateTime = false;
        bool sawJson = false;
        bool sawString = false;

        foreach (Dictionary<string, object?> row in sampleRows)
        {
            if (!row.TryGetValue(colName, out object? val) || val is null)
            {
                hasNull = true;
                continue;
            }

            switch (val)
            {
                case bool:
                    sawBool = true;
                    break;
                case long or int:
                    sawInt = true;
                    break;
                case decimal:
                    sawDecimal = true;
                    break;
                case double or float:
                    sawDouble = true;
                    break;
                case string s:
                    maxStringLen = Math.Max(maxStringLen, s.Length);
                    if (LooksLikeJsonContainer(s))
                    {
                        sawJson = true;
                    }
                    else if (LooksLikeIsoDateTime(s))
                    {
                        sawDateTime = true;
                    }
                    else
                    {
                        sawString = true;
                    }

                    break;
                default:
                    sawString = true;
                    break;
            }
        }

        if (typeOverride.HasValue)
        {
            int? overrideLen = typeOverride.Value == CanonicalDataType.String
                ? ComputeSafeVarcharLength(maxStringLen)
                : null;
            return (typeOverride.Value, overrideLen, hasNull);
        }

        // 类型合并升级规则：字符串兜底 > JSON > 浮点/小数 > 整数 > 布尔 > 时间
        if (sawString)
        {
            return (CanonicalDataType.String, ComputeSafeVarcharLength(maxStringLen), hasNull);
        }

        if (sawJson && !sawInt && !sawDecimal && !sawDouble && !sawBool && !sawDateTime)
        {
            return (CanonicalDataType.Json, null, hasNull);
        }

        if (sawDateTime && !sawInt && !sawDecimal && !sawDouble && !sawBool && !sawJson)
        {
            return (CanonicalDataType.DateTimeUnspecified, null, hasNull);
        }

        if (sawBool && !sawInt && !sawDecimal && !sawDouble && !sawDateTime && !sawJson)
        {
            return (CanonicalDataType.Boolean, null, hasNull);
        }

        if ((sawInt || sawDecimal || sawDouble) && !sawBool && !sawDateTime && !sawJson)
        {
            if (sawDouble)
            {
                return (CanonicalDataType.Double, null, hasNull);
            }

            if (sawDecimal)
            {
                return (CanonicalDataType.Decimal, null, hasNull);
            }

            return (CanonicalDataType.Int64, null, hasNull);
        }

        return (CanonicalDataType.String, ComputeSafeVarcharLength(maxStringLen), hasNull);
    }

    private static int? ComputeSafeVarcharLength(int observedMaxLen)
    {
        if (observedMaxLen <= 0)
        {
            return 255;
        }

        if (observedMaxLen <= 128)
        {
            return 255;
        }

        if (observedMaxLen <= 512)
        {
            return 1000;
        }

        if (observedMaxLen <= 2000)
        {
            return 4000;
        }

        // 超长文本回退为无界 TEXT/NVARCHAR(MAX)/NCLOB
        return null;
    }

    private static bool LooksLikeJsonContainer(string s)
    {
        string trimmed = s.Trim();
        return (trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
               (trimmed.StartsWith('[') && trimmed.EndsWith(']'));
    }

    private static bool LooksLikeIsoDateTime(string s)
    {
        // 仅对标准 ISO-8601 风格日期时间字符串自动推断为 DateTime（如 2026-11-30T12:00:00Z），避免普通数字串被误判为日期
        if (s.Length < 10 || s.Length > 35 || s[4] != '-' || s[7] != '-')
        {
            return false;
        }

        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
    }

    private static object? CoerceToCanonical(object rawVal, CanonicalDataType targetType)
    {
        try
        {
            return targetType switch
            {
                CanonicalDataType.String or CanonicalDataType.Json => rawVal is string s
                    ? s
                    : Convert.ToString(rawVal, CultureInfo.InvariantCulture),
                CanonicalDataType.Boolean => rawVal is bool b
                    ? b
                    : bool.TryParse(Convert.ToString(rawVal, CultureInfo.InvariantCulture), out bool parsedBool)
                        ? parsedBool
                        : Convert.ToBoolean(rawVal, CultureInfo.InvariantCulture),
                CanonicalDataType.Int64 => rawVal is long l
                    ? l
                    : Convert.ToInt64(rawVal, CultureInfo.InvariantCulture),
                CanonicalDataType.Int32 => Convert.ToInt32(rawVal, CultureInfo.InvariantCulture),
                CanonicalDataType.Decimal => rawVal is decimal d
                    ? d
                    : Convert.ToDecimal(rawVal, CultureInfo.InvariantCulture),
                CanonicalDataType.Double => rawVal is double dbl
                    ? dbl
                    : Convert.ToDouble(rawVal, CultureInfo.InvariantCulture),
                CanonicalDataType.DateTimeUnspecified => rawVal is DateTime dt
                    ? dt
                    : DateTimeOffset.TryParse(
                        Convert.ToString(rawVal, CultureInfo.InvariantCulture),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out DateTimeOffset dto)
                        ? dto.UtcDateTime
                        : rawVal,
                _ => rawVal
            };
        }
        catch
        {
            return rawVal;
        }
    }

    private static long EstimateValueBytes(object? value) => value switch
    {
        null => 8,
        string s => 24 + (s.Length * 2L),
        byte[] b => 24 + b.Length,
        _ => 16
    };

    private static string ResolveMappedColumnName(ApiFieldMapping mapping, string sep) =>
        string.IsNullOrWhiteSpace(mapping.TargetColumn)
            ? NormalizePathToColumnName(mapping.SourcePath, sep)
            : mapping.TargetColumn.Trim();

    private static string NormalizePathToColumnName(string path, string sep)
    {
        string cleaned = path.Trim()
            .Replace("$.", string.Empty, StringComparison.Ordinal)
            .Replace("[", sep, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace(".", sep, StringComparison.Ordinal);

        return string.IsNullOrWhiteSpace(cleaned) ? "value" : cleaned;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
