using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 由 <c>ISchemaSynchronizer</c> 在数据流转前生成的目标表 DDL 执行计划与安全性评估报告。
/// </summary>
public sealed class SchemaSyncPlan
{
    /// <summary>源端数据库引擎。</summary>
    public DbEngine SourceEngine { get; set; }

    /// <summary>目标端数据库引擎。</summary>
    public DbEngine TargetEngine { get; set; }

    /// <summary>目标端 Schema / 属主名。</summary>
    public string? TargetSchema { get; set; }

    /// <summary>未加引号的目标表名。</summary>
    public string TargetTable { get; set; } = string.Empty;

    /// <summary>执行本次规划前目标表是否已经存在。</summary>
    public bool TargetTableExists { get; set; }

    /// <summary>评估本计划时采用的表结构同步策略。</summary>
    public SchemaSyncPolicy Policy { get; set; }

    /// <summary>源库与目标库是否为同一种数据库引擎（同构模式下优先采用原生无损克隆 DDL）。</summary>
    public bool IsHomogeneous => SourceEngine == TargetEngine;

    /// <summary>应用安全 DDL 变更后目标表最终生效的表结构元数据。</summary>
    public TableSchema EffectiveTargetSchema { get; set; } = new();

    /// <summary>当前策略允许自动执行的非破坏性 DDL 变更项（如新建表、<c>ADD COLUMN</c>、非键字符串安全扩宽）。</summary>
    public List<SchemaDiffItem> SafeActions { get; set; } = [];

    /// <summary>因具有破坏性（删列、缩窄精度、主键不一致、修改 Doris Key 列）或策略禁止而被拦截的阻断项。</summary>
    public List<SchemaDiffItem> BlockingDiffs { get; set; } = [];

    /// <summary>非阻断性的提示与告警信息（例如 Oracle 非主键字符串可空放宽、Doris 主键列前置重排、检测到触发器等）。</summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>当不存在任何 <see cref="BlockingDiffs"/> 阻断项时返回 <see langword="true"/>，表示可继续执行结构变更与数据同步。</summary>
    public bool CanProceed => BlockingDiffs.Count == 0;

    /// <summary>按顺序提取 <see cref="SafeActions"/> 中所有非空的可执行 DDL SQL 语句列表。</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ExecutableSqlStatements =>
        SafeActions
            .Where(a => !string.IsNullOrWhiteSpace(a.SqlStatement))
            .Select(a => a.SqlStatement!)
            .ToList();
}

/// <summary>
/// 描述源表与目标表之间识别出的单条计划 DDL 动作或结构冲突明细。
/// </summary>
public sealed class SchemaDiffItem
{
    /// <summary>结构差异或 DDL 操作分类。</summary>
    public SchemaDiffType DiffType { get; set; }

    /// <summary>涉及的列名（表级建表或主键级差异时可为 <see langword="null"/>）。</summary>
    public string? ColumnName { get; set; }

    /// <summary>是否为可能导致丢数据、缩窄精度或破坏主键约束的破坏性变更。</summary>
    public bool IsDestructive { get; set; }

    /// <summary>面向人类阅读的差异原因说明。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>非破坏性变更对应的目标方言可执行 DDL 语句；阻断项可为 <see langword="null"/>。</summary>
    public string? SqlStatement { get; set; }
}
