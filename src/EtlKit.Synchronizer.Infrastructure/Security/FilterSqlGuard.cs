using System.Text.RegularExpressions;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 同步任务过滤谓词（<c>ParameterizedFilterSql</c>）统一安全校验卫士：
/// 在 API 保存阶段与运行期 SQL 拼接前双重执行，拦截多语句、注释截断、高危关键字及圆括号逃逸攻击。
/// </summary>
public static partial class FilterSqlGuard
{
    // 封禁所有 DDL/DML、跨表联合查询（UNION/SELECT）、存储过程调用、文件读写（OUTFILE/DUMPFILE/LOAD_FILE）以及时间盲注/服务端控制关键字。
    [GeneratedRegex(
        @"\b(DROP|DELETE|UPDATE|INSERT|ALTER|TRUNCATE|CREATE|EXEC|EXECUTE|MERGE|GRANT|REVOKE|UNION|SELECT|CALL|INTO|OUTFILE|DUMPFILE|LOAD_FILE|REPLACE|SET|DECLARE|OPENROWSET|WAITFOR|SLEEP|BENCHMARK|SHUTDOWN)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenFilterSqlKeywordsRegex();

    /// <summary>
    /// 校验用户配置的可选过滤 SQL 片段是否符合只读安全谓词要求。
    /// </summary>
    /// <param name="filterSql">待校验的过滤谓词片段（不含前导 <c>WHERE</c>）。</param>
    /// <returns>违规原因描述；安全或为空时返回 <see langword="null"/>。</returns>
    public static string? Validate(string? filterSql)
    {
        if (string.IsNullOrWhiteSpace(filterSql))
        {
            return null;
        }

        // 拦截分号多语句、标准 SQL 注释（-- / /* */）、MySQL/Doris 单行注释（#）与空字节，防止注释掉外层括号及水位线条件。
        if (filterSql.Contains(';', StringComparison.Ordinal) ||
            filterSql.Contains("--", StringComparison.Ordinal) ||
            filterSql.Contains("/*", StringComparison.Ordinal) ||
            filterSql.Contains("*/", StringComparison.Ordinal) ||
            filterSql.Contains('#', StringComparison.Ordinal) ||
            filterSql.Contains('\0', StringComparison.Ordinal))
        {
            return "ParameterizedFilterSql must not contain semicolons, SQL comment sequences (--, /* */, #), or null characters.";
        }

        if (ForbiddenFilterSqlKeywordsRegex().IsMatch(filterSql))
        {
            return "ParameterizedFilterSql must be a pure read-only predicate and cannot contain DDL/DML/UNION/SELECT/CALL/file-IO or control keywords.";
        }

        return ValidateParenthesesAndQuotes(filterSql);
    }

    /// <summary>
    /// 校验字符串字面量外的圆括号严格配平且嵌套深度始终非负，防止通过提前闭合 <c>)</c> 逃逸外层 <c>WHERE (&lt;filter&gt;)</c> 包装。
    /// </summary>
    private static string? ValidateParenthesesAndQuotes(string filterSql)
    {
        bool inSingleQuote = false;
        int depth = 0;

        for (int i = 0; i < filterSql.Length; i++)
        {
            char c = filterSql[i];
            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    // SQL 标准使用双写单引号 '' 表示字面量内部的单引号字符，需跳过成对转义。
                    if (i + 1 < filterSql.Length && filterSql[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth < 0)
                {
                    return "ParameterizedFilterSql contains an unmatched closing parenthesis that could escape the surrounding WHERE clause.";
                }
            }
        }

        if (inSingleQuote)
        {
            return "ParameterizedFilterSql contains an unclosed string literal.";
        }

        if (depth != 0)
        {
            return "ParameterizedFilterSql contains unbalanced parentheses.";
        }

        return null;
    }
}
