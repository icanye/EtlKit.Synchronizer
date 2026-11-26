using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 控制非 Oracle 源库中的空字符串（<c>""</c>）写入 Oracle 目标表时的兼容策略
/// （Oracle 内核将空字符串 <c>""</c> 等价视为 SQL <c>NULL</c>，直接写入 <c>NOT NULL</c> 列会触发约束报错）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OracleEmptyStringPolicy
{
    /// <summary>
    /// 在建表与结构同步时将非主键 Oracle 字符串列放宽为可空（<c>NULL</c>），使源端 <c>""</c> 安全落盘为 <c>NULL</c> 而不报错。
    /// </summary>
    RelaxColumnNullability = 0,

    /// <summary>
    /// 在行数据归一化阶段将空字符串（<c>""</c>）转换为单空格（<c>" "</c>），以满足目标端 <c>NOT NULL</c> 约束。
    /// </summary>
    ReplaceWithSingleSpace = 1,

    /// <summary>
    /// 当目标 <c>NOT NULL</c> 列遇到空字符串时立即抛出异常终止当前批次。
    /// </summary>
    FailOnEmpty = 2
}
