using System.Diagnostics.CodeAnalysis;
using Cronos;

namespace EtlKit.Synchronizer.Infrastructure.Orchestration;

/// <summary>
/// Cron 表达式（自动识别 5 段标准格式与 6 段含秒格式）与跨平台时区解析辅助工具。
/// </summary>
public static class CronScheduleParser
{
    /// <summary>
    /// 尝试解析 5 段（分 时 日 月 周）或 6 段（秒 分 时 日 月 周）Cron 表达式。
    /// </summary>
    /// <param name="expression">待解析的 Cron 字符串。</param>
    /// <param name="cron">解析成功时输出的 <see cref="CronExpression"/> 实例。</param>
    /// <param name="errorMessage">解析失败时输出的可读错误原因。</param>
    /// <returns>解析成功返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool TryParseCron(
        string? expression,
        [NotNullWhen(true)] out CronExpression? cron,
        out string? errorMessage)
    {
        cron = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(expression))
        {
            errorMessage = "Cron expression must not be empty.";
            return false;
        }

        string trimmed = expression.Trim();
        string[] segments = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is not (5 or 6))
        {
            errorMessage = $"Cron expression '{trimmed}' must contain 5 fields (minute precision) or 6 fields (second precision), but got {segments.Length}.";
            return false;
        }

        // 根据字段数自动切换 CronFormat，兼顾常规运维 5 段语法与高频秒级调度 6 段语法。
        CronFormat format = segments.Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard;
        if (!CronExpression.TryParse(trimmed, format, out cron))
        {
            errorMessage = $"Invalid Cron expression '{trimmed}'.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 尝试按标识符解析 <see cref="TimeZoneInfo"/>（兼容 UTC、Windows 时区名与 IANA 时区名）。
    /// </summary>
    /// <param name="timeZoneId">时区标识符（为空时默认回退为 UTC）。</param>
    /// <param name="timeZone">解析出的时区对象。</param>
    /// <param name="errorMessage">解析失败时的错误描述。</param>
    /// <returns>解析成功返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool TryResolveTimeZone(
        string? timeZoneId,
        out TimeZoneInfo timeZone,
        out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        string trimmed = timeZoneId.Trim();
        if (string.Equals(trimmed, "UTC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Etc/UTC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "GMT", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out TimeZoneInfo? found) && found is not null)
        {
            timeZone = found;
            return true;
        }

        // 跨平台双保险：浏览器 Intl.DateTimeFormat().resolvedOptions().timeZone 始终输出标准 IANA 时区名（如 Asia/Shanghai），
        // 若当前宿主的系统时区表未自动完成映射，显式尝试 IANA <-> Windows 转换后再查一次，确保 Windows/Linux 100% 兼容。
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(trimmed, out string? windowsId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(windowsId, out found) && found is not null)
        {
            timeZone = found;
            return true;
        }

        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(trimmed, out string? ianaId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out found) && found is not null)
        {
            timeZone = found;
            return true;
        }

        timeZone = TimeZoneInfo.Utc;
        errorMessage = $"Unknown TimeZoneId '{timeZoneId}'.";
        return false;
    }

    /// <summary>
    /// 计算指定 Cron 表达式在基准 UTC 时间之后的下一次计划触发时间（UTC）。
    /// </summary>
    /// <param name="cronExpression">5 段或 6 段 Cron 表达式。</param>
    /// <param name="timeZoneId">计划评估时区标识。</param>
    /// <param name="fromUtc">起始参考时间（UTC）。</param>
    /// <returns>下次计划触发的 UTC 时间；若未配置或表达式非法则返回 <see langword="null"/>。</returns>
    public static DateTime? GetNextOccurrenceUtc(string? cronExpression, string? timeZoneId, DateTime fromUtc)
    {
        if (string.IsNullOrWhiteSpace(cronExpression))
        {
            return null;
        }

        if (!TryParseCron(cronExpression, out CronExpression? cron, out _))
        {
            return null;
        }

        if (!TryResolveTimeZone(timeZoneId, out TimeZoneInfo tz, out _))
        {
            tz = TimeZoneInfo.Utc;
        }

        DateTime normalizedUtc = fromUtc.Kind == DateTimeKind.Utc
            ? fromUtc
            : DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);

        return cron.GetNextOccurrence(normalizedUtc, tz, inclusive: false);
    }
}
