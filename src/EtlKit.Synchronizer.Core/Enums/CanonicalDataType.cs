using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 与具体数据库方言解耦的标准中间数据类型，用于 5x5 异构表结构映射与批次行数据归一化。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CanonicalDataType
{
    /// <summary>布尔值（对应 <c>BIT</c>、<c>BOOLEAN</c>、<c>TINYINT(1)</c>、Oracle <c>NUMBER(1)</c>）。</summary>
    Boolean = 0,

    /// <summary>16 位有符号整数（兼容无符号 8 位 <c>TINYINT</c> 宽化存储）。</summary>
    Int16 = 1,

    /// <summary>32 位有符号整数。</summary>
    Int32 = 2,

    /// <summary>64 位有符号整数。</summary>
    Int64 = 3,

    /// <summary>128 位有符号大整数（对应 Doris <c>LARGEINT</c> 或无符号 64 位整数 <c>BIGINT UNSIGNED</c> 防溢出映射）。</summary>
    Int128 = 4,

    /// <summary>32 位单精度浮点数（IEEE 754）。</summary>
    Float = 5,

    /// <summary>64 位双精度浮点数（IEEE 754）。</summary>
    Double = 6,

    /// <summary>带精度（Precision）与小数位（Scale）的定点十进制数值。</summary>
    Decimal = 7,

    /// <summary>Unicode 字符文本（对应 <c>VARCHAR</c>、<c>NVARCHAR</c>、<c>TEXT</c>、<c>CLOB</c>）。</summary>
    String = 8,

    /// <summary>原始二进制字节数组（对应 <c>VARBINARY</c>、<c>BYTEA</c>、<c>BLOB</c>、<c>RAW</c>）。</summary>
    Bytes = 9,

    /// <summary>不含时间部分的纯日历日期（对应 <see cref="System.DateOnly"/>）。</summary>
    DateOnly = 10,

    /// <summary>不含日期部分的纯一天内时间（对应 <see cref="System.TimeOnly"/>）。</summary>
    TimeOnly = 11,

    /// <summary>不带时区的本地/未指定时区时间戳（对应 <see cref="DateTimeKind.Unspecified"/> 的 <see cref="DateTime"/>）。</summary>
    DateTimeUnspecified = 12,

    /// <summary>统一归一化为 UTC 的带时区时间点（对应 <c>DATETIMEOFFSET</c>、<c>TIMESTAMPTZ</c>、<c>TIMESTAMP WITH TIME ZONE</c>）。</summary>
    DateTimeUtc = 13,

    /// <summary>128 位全局唯一标识符（对应 <see cref="System.Guid"/>）。</summary>
    Guid = 14,

    /// <summary>结构化 JSON 文档（对应 <c>JSON</c>、<c>JSONB</c> 或 SQL Server/Oracle JSON 文本列）。</summary>
    Json = 15
}
