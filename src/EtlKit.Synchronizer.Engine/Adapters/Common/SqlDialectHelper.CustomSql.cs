using System.Data.Common;
using System.Text;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;

namespace EtlKit.Synchronizer.Engine.Adapters.Common;

/// <summary>
/// <see cref="SqlDialectHelper"/> 的自定义 SQL 查询扩展部分：
/// 负责 5 库自定义只读 SQL 的零包装直通/派生表包装/SQL Server CTE 改写，以及基于 <see cref="DbColumn"/> 的结果集结构推断。
/// </summary>
public static partial class SqlDialectHelper
{
    private const string CustomQueryAliasName = "_etl_src";

    /// <summary>
    /// 为 <see cref="SyncSourceKind.CustomSql"/> 任务构造最终发往源库执行的查询 SQL：
    /// 当无需外层 <c>WHERE</c>、无需外层水位线 <c>ORDER BY</c> 且列投影与结果集完全一致时直接返回原 SQL（零包装开销）；
    /// 否则按目标引擎方言规则安全包装为派生表或改写为 SQL Server 追加 CTE。
    /// </summary>
    /// <param name="engine">源数据库引擎。</param>
    /// <param name="validatedQuerySql">用户配置的自定义只读查询 SQL。</param>
    /// <param name="projectedExpressions">外层读取列投影表达式列表（可能含精度文本转换或裁剪列）。</param>
    /// <param name="quoteIdentifier">源引擎方言标识符转义委托。</param>
    /// <param name="task">表级同步任务配置。</param>
    /// <param name="sourceSchema">由 <c>InspectQuerySchemaAsync</c> 探查出的结果集列元数据。</param>
    /// <param name="watermarkParamToken">水位线参数占位符（如 <c>@watermark</c> 或 <c>:watermark</c>）。</param>
    /// <param name="watermarkValue">输出已解析类型的水位线参数值（无需绑定时为 <see langword="null"/>）。</param>
    /// <returns>可直接交付源库执行的完整只读查询 SQL。</returns>
    public static string BuildCustomQuerySelectSql(
        DbEngine engine,
        string validatedQuerySql,
        IReadOnlyList<string> projectedExpressions,
        Func<string, string> quoteIdentifier,
        SyncTableTask task,
        TableSchema sourceSchema,
        string watermarkParamToken,
        out object? watermarkValue)
    {
        ArgumentNullException.ThrowIfNull(projectedExpressions);
        ArgumentNullException.ThrowIfNull(quoteIdentifier);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(sourceSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(watermarkParamToken);

        string normalizedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(validatedQuerySql);
        watermarkValue = null;

        var predicates = new List<string>(2);
        string? quotedWatermarkCol = null;

        // 增量模式且配置了水位线列时，通过外层参数化 WHERE 与 ASC 排序保障高水位单调推进
        if (task.SyncMode != SyncMode.FullOverwrite && !string.IsNullOrWhiteSpace(task.WatermarkColumn))
        {
            var wmCol = sourceSchema.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, task.WatermarkColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"增量水位线列 '{task.WatermarkColumn}' 在自定义查询结果集 '{sourceSchema.TableName}' 中不存在。");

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

        // 快速直通路径：无需外层过滤、无需水位线排序、且读取投影与结果集全列顺序及表达式完全一致时直接执行原 SQL，
        // 避免派生表包装开销并天然兼容各库顶层 ORDER BY、CTE 与窗口函数。
        bool canPassThroughDirectly = predicates.Count == 0 &&
                                      quotedWatermarkCol is null &&
                                      IsFullUnmodifiedProjection(projectedExpressions, sourceSchema, quoteIdentifier);
        if (canPassThroughDirectly)
        {
            return normalizedSql;
        }

        string quotedAlias = quoteIdentifier(CustomQueryAliasName);
        string projectionList = string.Join(", ", projectedExpressions);
        string suffixClause = BuildOuterWhereAndOrderByClause(predicates, quotedWatermarkCol);

        // SQL Server 不允许在派生表子查询内部出现 WITH CTE；通过词法定位顶层主查询起点，将主查询追加为末尾 CTE [_etl_src]。
        if (engine == DbEngine.SqlServer && StartsWithCteKeyword(normalizedSql))
        {
            int mainSelectIdx = FindTopLevelMainSelectIndex(normalizedSql);
            if (mainSelectIdx < 0)
            {
                throw new ArgumentException("SQL Server 自定义 WITH 查询缺少顶层主 SELECT 语句，无法进行外层过滤或排序包装。", nameof(validatedQuerySql));
            }

            string cteHeader = normalizedSql[..mainSelectIdx].TrimEnd();
            string finalSelect = normalizedSql[mainSelectIdx..].Trim();
            if (ContainsTopLevelOrderByWithoutTopOrOffset(finalSelect))
            {
                throw new ArgumentException(
                    "SQL Server 自定义查询在需要外层过滤、水位线排序或列投影包装时，不允许顶层主查询包含未配合 TOP/OFFSET 的 ORDER BY 子句；请移除顶层 ORDER BY 后重试。",
                    nameof(validatedQuerySql));
            }

            return $"{cteHeader},\n{quotedAlias} AS (\n{finalSelect}\n)\nSELECT {projectionList} FROM {quotedAlias}{suffixClause}";
        }

        if (engine == DbEngine.SqlServer && ContainsTopLevelOrderByWithoutTopOrOffset(normalizedSql))
        {
            throw new ArgumentException(
                "SQL Server 自定义查询在需要外层过滤、水位线排序或列投影包装时，不允许顶层包含未配合 TOP/OFFSET 的 ORDER BY 子句；请移除顶层 ORDER BY 后重试。",
                nameof(validatedQuerySql));
        }

        // Oracle 语法严禁在派生表别名前写 AS 关键字（否则报 ORA-00933）；其余 4 库统一使用 AS 别名。
        string aliasClause = engine == DbEngine.Oracle ? quotedAlias : $"AS {quotedAlias}";
        return $"SELECT {projectionList} FROM (\n{normalizedSql}\n) {aliasClause}{suffixClause}";
    }

    /// <summary>
    /// 基于 ADO.NET <see cref="DbColumn"/> 集合构建自定义查询结果集的虚拟 <see cref="TableSchema"/>，
    /// 强制校验至少包含 1 列、无空列名、无大小写重复列名，并统一置空主键与自增标记。
    /// </summary>
    /// <param name="engine">源数据库引擎。</param>
    /// <param name="dbColumns">数据库驱动通过 <c>GetColumnSchemaAsync</c> 返回的列元数据集合。</param>
    /// <param name="virtualTableName">虚拟结果集表名标识（为空时默认 <c>custom_query</c>）。</param>
    /// <param name="mapColumn">各引擎将单个 <see cref="DbColumn"/> 映射为 <see cref="ColumnSchema"/> 的委托。</param>
    /// <returns>校验通过的自定义查询结果集 <see cref="TableSchema"/>。</returns>
    public static TableSchema BuildSchemaFromDbColumns(
        DbEngine engine,
        IReadOnlyList<DbColumn> dbColumns,
        string virtualTableName,
        Func<DbColumn, ColumnSchema> mapColumn)
    {
        ArgumentNullException.ThrowIfNull(dbColumns);
        ArgumentNullException.ThrowIfNull(mapColumn);

        if (dbColumns.Count == 0)
        {
            throw new ArgumentException("自定义查询未返回任何输出列，请检查 SQL 语句是否包含有效结果集。", nameof(dbColumns));
        }

        var columns = new List<ColumnSchema>(dbColumns.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < dbColumns.Count; i++)
        {
            ColumnSchema mapped = mapColumn(dbColumns[i])
                ?? throw new InvalidOperationException($"列映射委托在第 {i + 1} 列返回了空结果。");

            string colName = (mapped.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(colName))
            {
                throw new ArgumentException(
                    $"自定义查询第 {i + 1} 列缺少有效列名（常见于未命名的计算表达式或聚合列），请使用 AS 为其指定明确列名。",
                    nameof(dbColumns));
            }

            ValidateIdentifier(colName, nameof(dbColumns));

            if (!seenNames.Add(colName))
            {
                throw new ArgumentException(
                    $"自定义查询结果集中存在大小写重复的列名 '{colName}'，请使用 AS 为重复列指定唯一别名。",
                    nameof(dbColumns));
            }

            // 自定义 SQL 结果集属于动态投影，不存在物理主键与自增序列语义，统一归零以确保下游校验与异构建表行为一致。
            mapped.Name = colName;
            mapped.Ordinal = i + 1;
            mapped.IsPrimaryKey = false;
            mapped.PrimaryKeyOrdinal = null;
            mapped.IsAutoIncrement = false;
            mapped.IsIdentityAlways = false;
            columns.Add(mapped);
        }

        string effectiveTableName = string.IsNullOrWhiteSpace(virtualTableName) ? "custom_query" : virtualTableName.Trim();
        return new TableSchema
        {
            Engine = engine,
            SourceEngine = engine,
            SchemaName = null,
            TableName = effectiveTableName,
            Columns = columns
        };
    }

    /// <summary>
    /// 当数据库驱动在 <c>SchemaOnly</c> 模式下未返回具体原生类型名（如计算常量列）时，按 .NET CLR 类型兜底映射为标准中间类型。
    /// </summary>
    /// <param name="clrType">列对应的 .NET 类型。</param>
    /// <returns>标准中间数据类型。</returns>
    internal static CanonicalDataType MapClrTypeToCanonicalType(Type? clrType)
    {
        if (clrType is null)
        {
            return CanonicalDataType.String;
        }

        Type underlying = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (underlying == typeof(bool)) return CanonicalDataType.Boolean;
        if (underlying == typeof(byte) || underlying == typeof(sbyte) || underlying == typeof(short)) return CanonicalDataType.Int16;
        if (underlying == typeof(ushort) || underlying == typeof(int)) return CanonicalDataType.Int32;
        if (underlying == typeof(uint) || underlying == typeof(long)) return CanonicalDataType.Int64;
        if (underlying == typeof(ulong) || underlying == typeof(Int128)) return CanonicalDataType.Int128;
        if (underlying == typeof(float)) return CanonicalDataType.Float;
        if (underlying == typeof(double)) return CanonicalDataType.Double;
        if (underlying == typeof(decimal)) return CanonicalDataType.Decimal;
        if (underlying == typeof(DateOnly)) return CanonicalDataType.DateOnly;
        if (underlying == typeof(TimeOnly) || underlying == typeof(TimeSpan)) return CanonicalDataType.TimeOnly;
        if (underlying == typeof(DateTimeOffset)) return CanonicalDataType.DateTimeUtc;
        if (underlying == typeof(DateTime)) return CanonicalDataType.DateTimeUnspecified;
        if (underlying == typeof(Guid)) return CanonicalDataType.Guid;
        if (underlying == typeof(byte[])) return CanonicalDataType.Bytes;
        return CanonicalDataType.String;
    }

    private static bool IsFullUnmodifiedProjection(
        IReadOnlyList<string> projectedExpressions,
        TableSchema sourceSchema,
        Func<string, string> quoteIdentifier)
    {
        var orderedCols = sourceSchema.Columns.OrderBy(c => c.Ordinal).ToList();
        if (projectedExpressions.Count != orderedCols.Count)
        {
            return false;
        }

        for (int i = 0; i < orderedCols.Count; i++)
        {
            if (!string.Equals(projectedExpressions[i], quoteIdentifier(orderedCols[i].Name), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildOuterWhereAndOrderByClause(List<string> predicates, string? quotedWatermarkCol)
    {
        var sb = new StringBuilder(128);
        if (predicates.Count > 0)
        {
            sb.Append(" WHERE ").Append(string.Join(" AND ", predicates));
        }

        if (quotedWatermarkCol is not null)
        {
            sb.Append(" ORDER BY ").Append(quotedWatermarkCol).Append(" ASC");
        }

        return sb.ToString();
    }

    private static bool StartsWithCteKeyword(string sql)
    {
        foreach (SqlWordToken token in EnumerateTopLevelWords(sql))
        {
            return token.Word.Equals("WITH", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static int FindTopLevelMainSelectIndex(string sql)
    {
        // 在 WITH cte1 AS (...), cte2 AS (...) SELECT ... 结构中，所有 CTE 体内的 SELECT 均位于括号深度 >= 1 处，
        // 第一个括号深度为 0 的 SELECT 即为外层主查询（含后续可能连接的 UNION/EXCEPT/INTERSECT）的精确起点。
        foreach (SqlWordToken token in EnumerateTopLevelWords(sql))
        {
            if (token.Word.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                return token.StartIndex;
            }
        }

        return -1;
    }

    private static bool ContainsTopLevelOrderByWithoutTopOrOffset(string sql)
    {
        bool hasTopOrOffset = false;
        bool hasOrderBy = false;
        string? prevWord = null;

        foreach (SqlWordToken token in EnumerateTopLevelWords(sql))
        {
            if (token.Word.Equals("TOP", StringComparison.OrdinalIgnoreCase) ||
                token.Word.Equals("OFFSET", StringComparison.OrdinalIgnoreCase))
            {
                hasTopOrOffset = true;
            }

            if (prevWord is not null &&
                prevWord.Equals("ORDER", StringComparison.OrdinalIgnoreCase) &&
                token.Word.Equals("BY", StringComparison.OrdinalIgnoreCase))
            {
                hasOrderBy = true;
            }

            prevWord = token.Word;
        }

        return hasOrderBy && !hasTopOrOffset;
    }

    private static IEnumerable<SqlWordToken> EnumerateTopLevelWords(string sql)
    {
        int i = 0;
        int len = sql.Length;
        int depth = 0;

        while (i < len)
        {
            char ch = sql[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n') i++;
                continue;
            }

            if (ch == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                i = Math.Min(len, i + 2);
                continue;
            }

            if (ch is '\'' or '"' or '`' or '[')
            {
                char closeChar = ch == '[' ? ']' : ch;
                i++;
                while (i < len)
                {
                    if (sql[i] == closeChar)
                    {
                        if (i + 1 < len && sql[i + 1] == closeChar)
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                depth = Math.Max(0, depth - 1);
                i++;
                continue;
            }

            if ((ch is >= 'A' and <= 'Z') || (ch is >= 'a' and <= 'z') || ch == '_')
            {
                int start = i;
                i++;
                while (i < len && ((sql[i] is >= 'A' and <= 'Z') || (sql[i] is >= 'a' and <= 'z') || (sql[i] is >= '0' and <= '9') || sql[i] == '_'))
                {
                    i++;
                }

                if (depth == 0)
                {
                    yield return new SqlWordToken(sql[start..i], start);
                }

                continue;
            }

            i++;
        }
    }

    private readonly record struct SqlWordToken(string Word, int StartIndex);
}
