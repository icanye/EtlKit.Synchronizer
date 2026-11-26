using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 控制超出 .NET <see cref="decimal"/> 精度上限（28~29 位有效数字，如 Oracle <c>NUMBER(38)</c> 或 PostgreSQL <c>NUMERIC(38,10)</c>）
/// 的高精度数值在同步管道中的归一化处理策略。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HighPrecisionNumericPolicy
{
    /// <summary>
    /// 当目标写入器支持文本数值直传时（如 Doris NDJSON Stream Load 或文本参数绑定）原样无损透传字符串，
    /// 当驱动要求二进制 <see cref="decimal"/> 绑定时安全舍入至 28 位有效数字。
    /// </summary>
    PassThroughAsStringOrRound = 0,

    /// <summary>
    /// 统一使用 <see cref="MidpointRounding.AwayFromZero"/> 将超长精度数值舍入至 .NET <see cref="decimal"/> 可容纳的 28 位有效数字。
    /// </summary>
    RoundToDecimal28 = 1,

    /// <summary>
    /// 严禁任何精度舍入或截断，一旦检测到超出 <see cref="decimal"/> 容量上限的数值立即抛出溢出异常。
    /// </summary>
    FailOnOverflow = 2
}
