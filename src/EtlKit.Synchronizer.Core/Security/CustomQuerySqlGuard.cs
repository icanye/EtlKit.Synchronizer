using System.Collections.Frozen;

namespace EtlKit.Synchronizer.Core.Security;

/// <summary>
/// 自定义只读 SQL 查询安全卫士（供 Core / Engine / Infrastructure / Api 全链路复用）：
/// 通过词法级扫描严格区分字符串字面量、引号标识符与标准 SQL 注释，强制仅放行单条以 <c>SELECT</c> 或 <c>WITH</c> 开头的只读查询，
/// 拦截所有 DDL/DML/管理命令、文件读写/延时/外带关键字、多语句分号、MySQL <c>#</c> 与可执行注释 <c>/*!</c>、未闭合引号及不平衡括号。
/// </summary>
public static class CustomQuerySqlGuard
{
    /// <summary>
    /// 自定义查询 SQL 允许的最大字符长度上限（16,384 字符）。
    /// </summary>
    public const int MaxQueryLength = 16_384;

    // 严禁出现在字符串、引用标识符与注释之外的写操作、DDL/DML、事务控制、权限管理、文件读写、跨库外带与延时盲注关键字。
    private static readonly FrozenSet<string> ForbiddenKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "REPLACE",
        "DROP", "ALTER", "CREATE", "TRUNCATE",
        "GRANT", "REVOKE",
        "EXEC", "EXECUTE", "CALL", "DO", "SET", "USE",
        "LOCK", "UNLOCK", "COMMIT", "ROLLBACK", "SAVEPOINT", "BEGIN", "DECLARE", "PREPARE", "DEALLOCATE",
        "COPY", "LOAD", "VACUUM", "ANALYZE", "SHUTDOWN", "KILL", "RECONFIGURE", "ATTACH", "DETACH",
        "INTO", "OUTFILE", "DUMPFILE", "LOAD_FILE",
        "OPENROWSET", "OPENDATASOURCE", "OPENQUERY",
        "XP_CMDSHELL", "SP_EXECUTESQL",
        "WAITFOR", "PG_SLEEP", "SLEEP", "BENCHMARK", "DBMS_LOCK",
        "UTL_HTTP", "UTL_FILE"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 校验自定义只读查询 SQL 并返回已去除首尾空白及至多一个末尾分号的规范化只读 SQL；不合法时抛出语义化中文 <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="rawSql">待校验的原始自定义查询 SQL。</param>
    /// <returns>规范化且通过只读安全检查的 SQL 文本。</returns>
    public static string ValidateReadOnlyQuery(string? rawSql)
    {
        if (!TryValidateReadOnlyQuery(rawSql, out string normalizedSql, out string? errorMessage))
        {
            throw new ArgumentException(errorMessage ?? "自定义查询 SQL 未通过只读安全校验。", nameof(rawSql));
        }

        return normalizedSql;
    }

    /// <summary>
    /// 尝试校验自定义只读查询 SQL，并在成功时输出规范化 SQL，失败时输出可读的中文错误原因。
    /// </summary>
    /// <param name="rawSql">待校验的原始自定义查询 SQL。</param>
    /// <param name="normalizedSql">校验成功时输出已 Trim 且剥离末尾至多一个分号的 SQL；失败时为空字符串。</param>
    /// <param name="errorMessage">校验失败时的语义化中文错误信息；成功时为 <see langword="null"/>。</param>
    /// <returns>通过安全校验返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool TryValidateReadOnlyQuery(
        string? rawSql,
        out string normalizedSql,
        out string? errorMessage)
    {
        normalizedSql = string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawSql))
        {
            errorMessage = "自定义查询 SQL 不能为空。";
            return false;
        }

        string trimmed = rawSql.Trim();
        if (trimmed.Length > MaxQueryLength)
        {
            errorMessage = $"自定义查询 SQL 长度（{trimmed.Length}）超出 {MaxQueryLength} 字符安全上限。";
            return false;
        }

        if (trimmed.Contains('\0', StringComparison.Ordinal))
        {
            errorMessage = "自定义查询 SQL 严禁包含空字节控制字符。";
            return false;
        }

        // 允许用户在编辑器习惯性保留末尾单个分号，剥离至多 1 个尾部 ';' 后再做全量词法扫描；
        // 若存在 "SELECT 1;;" 或多语句 "SELECT 1; SELECT 2"，残留的分号将在下方词法扫描中被严格拦截。
        if (trimmed.EndsWith(';'))
        {
            trimmed = trimmed[..^1].TrimEnd();
            if (trimmed.Length == 0)
            {
                errorMessage = "自定义查询 SQL 不能为空。";
                return false;
            }
        }

        if (!ScanAndValidateTokens(trimmed, out errorMessage))
        {
            return false;
        }

        normalizedSql = trimmed;
        return true;
    }

    private static bool ScanAndValidateTokens(string sql, out string? errorMessage)
    {
        errorMessage = null;
        int i = 0;
        int len = sql.Length;
        int parenDepth = 0;
        bool seenFirstToken = false;

        while (i < len)
        {
            char ch = sql[i];

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            // 标准 SQL 单行注释：-- ... \n
            if (ch == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            // 标准块注释 /* ... */；严禁 MySQL 条件可执行注释 /*! ... */（可绕过关键字检测并在 MySQL 中实际执行写操作）
            if (ch == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                if (i + 2 < len && sql[i + 2] == '!')
                {
                    errorMessage = "自定义查询 SQL 严禁包含 MySQL 可执行注释（/*! ... */）。";
                    return false;
                }

                i += 2;
                bool closed = false;
                while (i + 1 < len)
                {
                    if (sql[i] == '*' && sql[i + 1] == '/')
                    {
                        i += 2;
                        closed = true;
                        break;
                    }

                    i++;
                }

                if (!closed)
                {
                    errorMessage = "自定义查询 SQL 存在未闭合的块注释（/* ... */）。";
                    return false;
                }

                continue;
            }

            // 孤立的块注释结束符 */ 拦截
            if (ch == '*' && i + 1 < len && sql[i + 1] == '/')
            {
                errorMessage = "自定义查询 SQL 存在未匹配的块注释结束符（*/）。";
                return false;
            }

            // 禁止 MySQL/Doris 非标准 '#' 行注释，避免跨引擎词法分歧绕过安全校验
            if (ch == '#')
            {
                errorMessage = "自定义查询 SQL 严禁使用 MySQL '#' 注释符，请改用标准 '--' 或 '/* */' 注释。";
                return false;
            }

            // 单引号字符串字面量（标准 SQL 使用 '' 转义内部单引号）
            if (ch == '\'')
            {
                if (!seenFirstToken)
                {
                    errorMessage = "自定义查询 SQL 必须以 SELECT 或 WITH 开头。";
                    return false;
                }

                if (!SkipQuotedSpan(sql, ref i, '\'', '\''))
                {
                    errorMessage = "自定义查询 SQL 存在未闭合的单引号字符串字面量。";
                    return false;
                }

                continue;
            }

            // 双引号标识符 "..."（Oracle / PostgreSQL / ANSI SQL，内部 "" 转义）
            if (ch == '"')
            {
                if (!seenFirstToken)
                {
                    errorMessage = "自定义查询 SQL 必须以 SELECT 或 WITH 开头。";
                    return false;
                }

                if (!SkipQuotedSpan(sql, ref i, '"', '"'))
                {
                    errorMessage = "自定义查询 SQL 存在未闭合的双引号标识符。";
                    return false;
                }

                continue;
            }

            // 反引号标识符 `...`（MySQL / Apache Doris，内部 `` 转义）
            if (ch == '`')
            {
                if (!seenFirstToken)
                {
                    errorMessage = "自定义查询 SQL 必须以 SELECT 或 WITH 开头。";
                    return false;
                }

                if (!SkipQuotedSpan(sql, ref i, '`', '`'))
                {
                    errorMessage = "自定义查询 SQL 存在未闭合的反引号标识符。";
                    return false;
                }

                continue;
            }

            // 方括号标识符 [...]（SQL Server，内部 ]] 转义）
            if (ch == '[')
            {
                if (!seenFirstToken)
                {
                    errorMessage = "自定义查询 SQL 必须以 SELECT 或 WITH 开头。";
                    return false;
                }

                if (!SkipQuotedSpan(sql, ref i, '[', ']'))
                {
                    errorMessage = "自定义查询 SQL 存在未闭合的方括号标识符。";
                    return false;
                }

                continue;
            }

            // 残留分号拦截（多语句注入或重复末尾分号）
            if (ch == ';')
            {
                errorMessage = "自定义查询 SQL 仅允许单条查询语句，严禁包含多语句分号（;）。";
                return false;
            }

            if (ch == '(')
            {
                if (!seenFirstToken)
                {
                    errorMessage = "自定义查询 SQL 必须以 SELECT 或 WITH 开头。";
                    return false;
                }

                parenDepth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                parenDepth--;
                if (parenDepth < 0)
                {
                    errorMessage = "自定义查询 SQL 存在多余或未匹配的右括号（)）。";
                    return false;
                }

                i++;
                continue;
            }

            // 扫描未加引号的独立词元（SQL 关键字或普通标识符）
            if (IsWordStart(ch))
            {
                int start = i;
                i++;
                while (i < len && IsWordPart(sql[i]))
                {
                    i++;
                }

                string word = sql[start..i];
                if (!seenFirstToken)
                {
                    seenFirstToken = true;
                    if (!word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
                        !word.Equals("WITH", StringComparison.OrdinalIgnoreCase))
                    {
                        errorMessage = $"自定义查询 SQL 必须以 SELECT 或 WITH 开头（检测到非法起始关键字 '{word}'）。";
                        return false;
                    }

                    continue;
                }

                if (ForbiddenKeywords.Contains(word))
                {
                    errorMessage = $"自定义查询 SQL 仅允许只读查询，检测到被禁止的关键字 '{word.ToUpperInvariant()}'。";
                    return false;
                }

                continue;
            }

            if (!seenFirstToken)
            {
                errorMessage = "自定义查询 SQL 必须以 SELECT 或 WITH 开头。";
                return false;
            }

            i++;
        }

        if (!seenFirstToken)
        {
            errorMessage = "自定义查询 SQL 不能为空或仅包含注释。";
            return false;
        }

        if (parenDepth != 0)
        {
            errorMessage = "自定义查询 SQL 中的圆括号未正确配平。";
            return false;
        }

        return true;
    }

    private static bool SkipQuotedSpan(string sql, ref int index, char openChar, char closeChar)
    {
        int len = sql.Length;
        index++; // 跳过起始引号或左方括号
        while (index < len)
        {
            if (sql[index] == closeChar)
            {
                // 双写闭合符（'' / "" / `` / ]]）代表字面量内部字符，继续扫描
                if (index + 1 < len && sql[index + 1] == closeChar)
                {
                    index += 2;
                    continue;
                }

                index++;
                return true;
            }

            index++;
        }

        _ = openChar;
        return false;
    }

    private static bool IsWordStart(char ch) =>
        (ch is >= 'A' and <= 'Z') || (ch is >= 'a' and <= 'z') || ch == '_';

    private static bool IsWordPart(char ch) =>
        IsWordStart(ch) || (ch is >= '0' and <= '9');
}
