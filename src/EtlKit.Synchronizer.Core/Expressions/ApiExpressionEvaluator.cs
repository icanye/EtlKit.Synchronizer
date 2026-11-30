using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EtlKit.Synchronizer.Core.Expressions;

/// <summary>
/// 零反射、确定性、白名单受控的 HTTP API 参数与占位符求值器。
/// 支持 <c>${param}</c> 文本变量替换与 JS/TS 风格常用内置函数占位符（如 <c>DateNow()</c>、<c>DateUTCNow()</c>、
/// <c>DateAddDays(-1, 'yyyy-MM-dd')</c>、<c>Timestamp()</c>、<c>TimestampMs()</c>、<c>Guid()</c>、<c>Watermark()</c> 等），
/// 严禁任何动态代码编译或任意脚本求值。
/// </summary>
public static class ApiExpressionEvaluator
{
    /// <summary>
    /// 一次性解析命名参数字典：每个参数值既可为纯静态文本，也可直接书写 JS/TS 风格函数调用（如 <c>DateNow('yyyy-MM-dd')</c>）或包含 <c>${...}</c> 模板。
    /// 解析后的参数值自动并入返回字典，供后续 URL、查询参数、请求头与请求体中的 <c>${param}</c> 占位符引用。
    /// </summary>
    /// <param name="parameters">用户配置的命名参数字典。</param>
    /// <param name="baseVariables">基础上下文变量字典（环境变量、认证变量、分页变量、水位线等）。</param>
    /// <param name="clock">可选基准时间（用于保证同一次请求内所有时间函数一致及单元测试确定性）。</param>
    /// <returns>合并基础变量与已求值命名参数的完整变量字典。</returns>
    public static Dictionary<string, string> ResolveParameters(
        IReadOnlyDictionary<string, string>? parameters,
        IReadOnlyDictionary<string, string>? baseVariables = null,
        DateTimeOffset? clock = null)
    {
        DateTimeOffset now = clock ?? DateTimeOffset.Now;
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (baseVariables is not null)
        {
            foreach (var (k, v) in baseVariables)
            {
                resolved[k] = v;
            }
        }

        if (parameters is null || parameters.Count == 0)
        {
            return resolved;
        }

        foreach (var (paramName, rawExpr) in parameters)
        {
            if (string.IsNullOrWhiteSpace(paramName))
            {
                continue;
            }

            resolved[paramName.Trim()] = EvaluateValueOrTemplate(rawExpr, resolved, now);
        }

        return resolved;
    }

    /// <summary>
    /// 对单个参数值或模板求值：
    /// 若输入本身形如受支持的内置函数调用（例如 <c>DateNow()</c> 或 <c>DateUTCNow('yyyy-MM-dd')</c>），直接求值；
    /// 否则作为模板展开其中所有 <c>${...}</c> 占位符；普通文本原样返回。
    /// </summary>
    /// <param name="rawValue">原始参数值或模板字符串。</param>
    /// <param name="variables">可用变量字典。</param>
    /// <param name="clock">可选基准时间。</param>
    /// <returns>求值后的结果文本。</returns>
    public static string EvaluateValueOrTemplate(
        string? rawValue,
        IReadOnlyDictionary<string, string>? variables = null,
        DateTimeOffset? clock = null)
    {
        if (string.IsNullOrEmpty(rawValue))
        {
            return string.Empty;
        }

        DateTimeOffset now = clock ?? DateTimeOffset.Now;
        string trimmed = rawValue.Trim();

        // 允许用户在参数值框中直接填写函数占位（如 DateNow() 或 DateUTCNow('yyyy-MM-dd')），无需外层再包 ${...}
        if (!trimmed.Contains("${", StringComparison.Ordinal) && LooksLikeFunctionCall(trimmed))
        {
            if (TryEvaluateFunctionCall(trimmed, variables, now, out string? fnResult, out string? error))
            {
                return fnResult ?? string.Empty;
            }

            if (error is not null)
            {
                throw new InvalidOperationException(error);
            }
        }

        return EvaluateTemplate(rawValue, variables, now);
    }

    /// <summary>
    /// 展开字符串模板中的所有 <c>${...}</c> 占位符（支持嵌套括号参数，如 <c>${UrlEncode(DateUTCNow('yyyy-MM-ddTHH:mm:ssZ'))}</c>）。
    /// </summary>
    /// <param name="template">包含零个或多个 <c>${...}</c> 的模板字符串。</param>
    /// <param name="variables">上下文变量字典。</param>
    /// <param name="clock">可选基准时间。</param>
    /// <returns>完成占位符替换后的字符串。</returns>
    public static string EvaluateTemplate(
        string? template,
        IReadOnlyDictionary<string, string>? variables = null,
        DateTimeOffset? clock = null)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("${", StringComparison.Ordinal))
        {
            return template ?? string.Empty;
        }

        DateTimeOffset now = clock ?? DateTimeOffset.Now;
        var sb = new StringBuilder(template.Length + 32);
        int i = 0;

        while (i < template.Length)
        {
            if (i + 1 < template.Length && template[i] == '$' && template[i + 1] == '{')
            {
                int exprStart = i + 2;
                int closeIdx = FindMatchingBrace(template, exprStart);
                if (closeIdx < 0)
                {
                    throw new InvalidOperationException($"模板中存在未闭合的占位符：'{template}'。");
                }

                string expr = template[exprStart..closeIdx].Trim();
                sb.Append(EvaluateExpression(expr, variables, now));
                i = closeIdx + 1;
            }
            else
            {
                sb.Append(template[i]);
                i++;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 判断模板中是否显式引用了指定名称的占位符（如 <c>${page}</c>、<c>${cursor}</c>）。
    /// </summary>
    public static bool ContainsPlaceholder(string? template, string variableName)
    {
        if (string.IsNullOrEmpty(template) || string.IsNullOrWhiteSpace(variableName))
        {
            return false;
        }

        return template.Contains($"${{{variableName}}}", StringComparison.OrdinalIgnoreCase);
    }

    private static string EvaluateExpression(
        string expr,
        IReadOnlyDictionary<string, string>? variables,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(expr))
        {
            throw new InvalidOperationException("占位符表达式不能为空：'${}'。");
        }

        if (LooksLikeFunctionCall(expr))
        {
            if (TryEvaluateFunctionCall(expr, variables, now, out string? fnResult, out string? error))
            {
                return fnResult ?? string.Empty;
            }

            throw new InvalidOperationException(error ?? $"不支持的占位符函数表达式：'{expr}'。");
        }

        if (variables is not null && variables.TryGetValue(expr, out string? value))
        {
            return value;
        }

        // 支持常见无括号内置别名（如 ${DateNow} / ${DateUTCNow} / ${Timestamp} / ${Guid}）
        if (TryEvaluateZeroArgBuiltinAlias(expr, variables, now, out string? aliasValue))
        {
            return aliasValue;
        }

        throw new InvalidOperationException($"未找到占位符变量或内置函数 '${{{expr}}}'，请检查环境变量、任务参数或同步前认证提取字段配置。");
    }

    private static bool TryEvaluateZeroArgBuiltinAlias(
        string name,
        IReadOnlyDictionary<string, string>? variables,
        DateTimeOffset now,
        out string value)
    {
        switch (name.ToLowerInvariant())
        {
            case "datenow":
                value = now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
                return true;
            case "dateutcnow":
                value = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                return true;
            case "today":
                value = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            case "utctoday":
                value = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            case "yesterday":
                value = now.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            case "timestamp":
            case "unixtimestamp":
                value = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                return true;
            case "timestampms":
            case "unixtimestampms":
                value = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
                return true;
            case "guid":
            case "uuid":
                value = Guid.NewGuid().ToString("D");
                return true;
            case "watermark":
                value = variables is not null && variables.TryGetValue("watermark", out string? wm) ? wm : string.Empty;
                return true;
            default:
                value = string.Empty;
                return false;
        }
    }

    private static bool TryEvaluateFunctionCall(
        string expr,
        IReadOnlyDictionary<string, string>? variables,
        DateTimeOffset now,
        out string? result,
        out string? error)
    {
        result = null;
        error = null;

        int openParen = expr.IndexOf('(');
        if (openParen <= 0 || !expr.EndsWith(')'))
        {
            return false;
        }

        string funcName = expr[..openParen].Trim();
        // 支持 JS 风格静态方法名如 Date.now()，统一归一化去点号后匹配白名单
        string normalizedName = funcName.Replace(".", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        string rawArgs = expr[(openParen + 1)..^1];
        List<string> args = SplitArguments(rawArgs);

        string EvalArg(int idx) => EvaluateArgument(args[idx], variables, now);
        string? EvalOptArg(int idx) => idx < args.Count ? EvaluateArgument(args[idx], variables, now) : null;

        try
        {
            switch (normalizedName)
            {
                case "datenow":
                    result = FormatDateTime(now, EvalOptArg(0) ?? "yyyy-MM-ddTHH:mm:sszzz");
                    return true;

                case "dateutcnow":
                    result = FormatDateTime(now.ToUniversalTime(), EvalOptArg(0) ?? "yyyy-MM-ddTHH:mm:ssZ");
                    return true;

                case "today":
                    result = FormatDateTime(now, EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;

                case "utctoday":
                    result = FormatDateTime(now.ToUniversalTime(), EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;

                case "yesterday":
                    result = FormatDateTime(now.AddDays(-1), EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;

                case "utcyesterday":
                    result = FormatDateTime(now.ToUniversalTime().AddDays(-1), EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;

                case "dateadddays":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.AddDays(ParseDouble(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:sszzz");
                    return true;

                case "dateutcadddays":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.ToUniversalTime().AddDays(ParseDouble(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:ssZ");
                    return true;

                case "dateaddhours":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.AddHours(ParseDouble(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:sszzz");
                    return true;

                case "dateutcaddhours":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.ToUniversalTime().AddHours(ParseDouble(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:ssZ");
                    return true;

                case "dateaddminutes":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.AddMinutes(ParseDouble(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:sszzz");
                    return true;

                case "dateutcaddminutes":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.ToUniversalTime().AddMinutes(ParseDouble(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:ssZ");
                    return true;

                case "dateaddmonths":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.AddMonths(ParseInt(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:sszzz");
                    return true;

                case "dateutcaddmonths":
                    RequireMinArgs(funcName, args, 1);
                    result = FormatDateTime(now.ToUniversalTime().AddMonths(ParseInt(EvalArg(0), funcName)), EvalOptArg(1) ?? "yyyy-MM-ddTHH:mm:ssZ");
                    return true;

                case "monthstart":
                {
                    var ms = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset);
                    result = FormatDateTime(ms, EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;
                }

                case "monthend":
                {
                    int lastDay = DateTime.DaysInMonth(now.Year, now.Month);
                    var me = new DateTimeOffset(now.Year, now.Month, lastDay, 23, 59, 59, now.Offset);
                    result = FormatDateTime(me, EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;
                }

                case "yearstart":
                {
                    var ys = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, now.Offset);
                    result = FormatDateTime(ys, EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;
                }

                case "yearend":
                {
                    var ye = new DateTimeOffset(now.Year, 12, 31, 23, 59, 59, now.Offset);
                    result = FormatDateTime(ye, EvalOptArg(0) ?? "yyyy-MM-dd");
                    return true;
                }

                case "timestamp":
                case "unixtimestamp":
                    result = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                    return true;

                case "timestampms":
                case "unixtimestampms":
                    result = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
                    return true;

                case "guid":
                case "uuid":
                {
                    string fmt = EvalOptArg(0) ?? "D";
                    result = Guid.NewGuid().ToString(fmt);
                    return true;
                }

                case "watermark":
                {
                    string? wm = variables is not null && variables.TryGetValue("watermark", out string? found) ? found : null;
                    result = !string.IsNullOrEmpty(wm) ? wm : (EvalOptArg(0) ?? string.Empty);
                    return true;
                }

                case "urlencode":
                    RequireMinArgs(funcName, args, 1);
                    result = Uri.EscapeDataString(EvalArg(0));
                    return true;

                case "base64encode":
                    RequireMinArgs(funcName, args, 1);
                    result = Convert.ToBase64String(Encoding.UTF8.GetBytes(EvalArg(0)));
                    return true;

                case "md5":
                    RequireMinArgs(funcName, args, 1);
                    result = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(EvalArg(0))));
                    return true;

                case "sha256":
                    RequireMinArgs(funcName, args, 1);
                    result = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(EvalArg(0))));
                    return true;

                case "lower":
                    RequireMinArgs(funcName, args, 1);
                    result = EvalArg(0).ToLowerInvariant();
                    return true;

                case "upper":
                    RequireMinArgs(funcName, args, 1);
                    result = EvalArg(0).ToUpperInvariant();
                    return true;

                case "trim":
                    RequireMinArgs(funcName, args, 1);
                    result = EvalArg(0).Trim();
                    return true;

                case "coalesce":
                    for (int idx = 0; idx < args.Count; idx++)
                    {
                        string val = EvaluateArgument(args[idx], variables, now, allowMissingVariable: true);
                        if (!string.IsNullOrEmpty(val))
                        {
                            result = val;
                            return true;
                        }
                    }

                    result = string.Empty;
                    return true;

                default:
                    // 若调用名不在白名单中，显式拒绝以防止未知函数静默回退
                    error = $"不支持的 API 占位符函数 '{funcName}'。支持的函数包括：DateNow、DateUTCNow、Today、UtcToday、Yesterday、DateAddDays、DateUTCAddDays、DateAddHours、DateAddMinutes、DateAddMonths、MonthStart、MonthEnd、YearStart、YearEnd、Timestamp、TimestampMs、Guid、Watermark、UrlEncode、Base64Encode、Md5、Sha256、Lower、Upper、Trim、Coalesce。";
                    return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string EvaluateArgument(
        string rawArg,
        IReadOnlyDictionary<string, string>? variables,
        DateTimeOffset now,
        bool allowMissingVariable = false)
    {
        string trimmed = rawArg.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '\'' && trimmed[^1] == '\'') || (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            string unquoted = trimmed[1..^1]
                .Replace("\\'", "'", StringComparison.Ordinal)
                .Replace("\\\"", "\"", StringComparison.Ordinal);
            return unquoted.Contains("${", StringComparison.Ordinal)
                ? EvaluateTemplate(unquoted, variables, now)
                : unquoted;
        }

        if (LooksLikeFunctionCall(trimmed))
        {
            if (TryEvaluateFunctionCall(trimmed, variables, now, out string? nested, out string? error))
            {
                return nested ?? string.Empty;
            }

            throw new InvalidOperationException(error ?? $"嵌套函数调用无效：'{trimmed}'。");
        }

        if (variables is not null && variables.TryGetValue(trimmed, out string? varValue))
        {
            return varValue;
        }

        // 数字字面量直接返回（如 -7、30）
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return trimmed;
        }

        if (allowMissingVariable)
        {
            return string.Empty;
        }

        return trimmed;
    }

    private static bool LooksLikeFunctionCall(string expr)
    {
        int openIdx = expr.IndexOf('(');
        if (openIdx <= 0 || !expr.EndsWith(')'))
        {
            return false;
        }

        // 函数名仅允许字母、数字、下划线与点号（如 Date.now）
        for (int i = 0; i < openIdx; i++)
        {
            char c = expr[i];
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.'))
            {
                return false;
            }
        }

        return char.IsLetter(expr[0]);
    }

    private static int FindMatchingBrace(string template, int startIndex)
    {
        bool inSingle = false;
        bool inDouble = false;
        int depth = 1;

        for (int i = startIndex; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '\\' && (inSingle || inDouble) && i + 1 < template.Length)
            {
                i++;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (!inSingle && !inDouble)
            {
                if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                }
            }
        }

        return -1;
    }

    private static List<string> SplitArguments(string rawArgs)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return result;
        }

        bool inSingle = false;
        bool inDouble = false;
        int parenDepth = 0;
        int start = 0;

        for (int i = 0; i < rawArgs.Length; i++)
        {
            char c = rawArgs[i];
            if (c == '\\' && (inSingle || inDouble) && i + 1 < rawArgs.Length)
            {
                i++;
                continue;
            }

            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (!inSingle && !inDouble)
            {
                if (c == '(')
                {
                    parenDepth++;
                }
                else if (c == ')')
                {
                    parenDepth--;
                }
                else if (c == ',' && parenDepth == 0)
                {
                    result.Add(rawArgs[start..i].Trim());
                    start = i + 1;
                }
            }
        }

        result.Add(rawArgs[start..].Trim());
        return result;
    }

    private static void RequireMinArgs(string funcName, List<string> args, int minCount)
    {
        if (args.Count < minCount)
        {
            throw new ArgumentException($"函数 {funcName} 至少需要 {minCount} 个参数，当前仅提供 {args.Count} 个。");
        }
    }

    private static int ParseInt(string value, string funcName) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? n
            : throw new ArgumentException($"函数 {funcName} 需要整数参数，但收到 '{value}'。");

    private static double ParseDouble(string value, string funcName) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            ? d
            : throw new ArgumentException($"函数 {funcName} 需要数值参数，但收到 '{value}'。");

    private static string FormatDateTime(DateTimeOffset dt, string format) =>
        dt.ToString(string.IsNullOrWhiteSpace(format) ? "yyyy-MM-ddTHH:mm:sszzz" : format, CultureInfo.InvariantCulture);
}
