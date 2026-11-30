using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Api.Contracts;

/// <summary>
/// 生成源表到目标表结构同步计划（<c>POST /api/schema/plan</c>）的请求载荷。
/// </summary>
public class SchemaPlanRequest
{
    /// <summary>
    /// 源数据源 ID。
    /// </summary>
    public Guid SourceDataSourceId { get; init; }

    /// <summary>
    /// 源数据提取类型（默认 <see cref="SyncSourceKind.Table"/> 物理源表；设为 <see cref="SyncSourceKind.CustomSql"/> 时基于自定义只读 SQL 结果集生成目标表结构计划）。
    /// </summary>
    public SyncSourceKind SourceKind { get; init; } = SyncSourceKind.Table;

    /// <summary>
    /// 自定义只读 SQL 查询语句（当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.CustomSql"/> 时必填）。
    /// </summary>
    public string? SourceQuerySql { get; init; }

    /// <summary>
    /// HTTP/REST API 源端配置（当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.HttpApi"/> 时必填）。
    /// </summary>
    public HttpApiSourceConfig? SourceApiConfig { get; init; }

    /// <summary>
    /// 可选源表 Schema 名称（自定义 SQL 模式下忽略）。
    /// </summary>
    public string? SourceSchema { get; init; }

    /// <summary>
    /// 源表名称（物理表模式必填；自定义 SQL 模式可留空）。
    /// </summary>
    public string SourceTable { get; init; } = string.Empty;

    /// <summary>
    /// 目标数据源 ID。
    /// </summary>
    public Guid TargetDataSourceId { get; init; }

    /// <summary>
    /// 可选目标表 Schema 名称。
    /// </summary>
    public string? TargetSchema { get; init; }

    /// <summary>
    /// 目标表名称。
    /// </summary>
    public string TargetTable { get; init; } = string.Empty;

    /// <summary>
    /// 解析 <c>${VAR}</c> 占位符所使用的环境 Key（可选）。
    /// </summary>
    public string? EnvironmentKey { get; init; }

    /// <summary>
    /// 拟采用的同步写入模式（影响 Doris UNIQUE/DUPLICATE 模型选择）。
    /// </summary>
    public SyncMode SyncMode { get; init; } = SyncMode.FullOverwrite;

    /// <summary>
    /// 表结构同步策略（默认 <see cref="SchemaSyncPolicy.AutoSyncSafeAdditive"/>）。
    /// </summary>
    public SchemaSyncPolicy SchemaSyncPolicy { get; init; } = SchemaSyncPolicy.AutoSyncSafeAdditive;

    /// <summary>
    /// 无物理主键源表显式指定的逻辑主键列名集合。
    /// </summary>
    public List<string> LogicalKeyColumns { get; init; } = [];

    /// <summary>
    /// 可选自定义字段映射与类型覆盖规则。
    /// </summary>
    public List<ColumnMapping> ColumnMappings { get; init; } = [];

    /// <summary>
    /// 写入 Oracle 时的空字符串处理策略。
    /// </summary>
    public OracleEmptyStringPolicy OracleEmptyStringPolicy { get; init; } = OracleEmptyStringPolicy.RelaxColumnNullability;

    /// <summary>
    /// 超 28 位高精度数值处理策略。
    /// </summary>
    public HighPrecisionNumericPolicy HighPrecisionNumericPolicy { get; init; } = HighPrecisionNumericPolicy.PassThroughAsStringOrRound;
}

/// <summary>
/// 在目标库执行表结构同步计划（<c>POST /api/schema/apply</c>）的请求载荷。
/// </summary>
public sealed class SchemaApplyRequest : SchemaPlanRequest
{
    /// <summary>
    /// 是否显式确认允许存在破坏性风险警告时继续执行安全 DDL（默认 <see langword="false"/>）。
    /// </summary>
    public bool AllowDestructive { get; init; }
}

/// <summary>
/// 表结构对比及 DDL 生成计划响应视图。
/// </summary>
public sealed class SchemaPlanResponse
{
    /// <summary>
    /// 源数据库引擎。
    /// </summary>
    public DbEngine SourceEngine { get; init; }

    /// <summary>
    /// 目标数据库引擎。
    /// </summary>
    public DbEngine TargetEngine { get; init; }

    /// <summary>
    /// 目标 Schema 名称。
    /// </summary>
    public string? TargetSchema { get; init; }

    /// <summary>
    /// 目标表名称。
    /// </summary>
    public string TargetTable { get; init; } = string.Empty;

    /// <summary>
    /// 目标表在对比前是否已存在。
    /// </summary>
    public bool TargetTableExists { get; init; }

    /// <summary>
    /// 本次计划评估所使用的结构同步策略。
    /// </summary>
    public SchemaSyncPolicy Policy { get; init; }

    /// <summary>
    /// 源端与目标端是否为同构数据库引擎。
    /// </summary>
    public bool IsHomogeneous { get; init; }

    /// <summary>
    /// 是否不存在阻断性差异、可直接推进执行。
    /// </summary>
    public bool CanProceed { get; init; }

    /// <summary>
    /// 是否检测到删列、类型缩窄或主键不匹配等破坏性结构变更。
    /// </summary>
    public bool HasDestructiveChanges { get; init; }

    /// <summary>
    /// 当目标表不存在时生成的完整 <c>CREATE TABLE</c> DDL 语句。
    /// </summary>
    public string? GeneratedCreateTableDdl { get; init; }

    /// <summary>
    /// 允许自动执行的安全增量 DDL 操作项列表。
    /// </summary>
    public IReadOnlyList<SchemaDiffItem> SafeActions { get; init; } = [];

    /// <summary>
    /// 阻断自动执行的破坏性或策略受限差异项列表。
    /// </summary>
    public IReadOnlyList<SchemaDiffItem> BlockingDiffs { get; init; } = [];

    /// <summary>
    /// 汇总的全部结构差异明细列表（合并 <see cref="SafeActions"/> 与 <see cref="BlockingDiffs"/>）。
    /// </summary>
    public IReadOnlyList<SchemaDiffItem> Diffs { get; init; } = [];

    /// <summary>
    /// 计划执行后预期的目标表结构模型。
    /// </summary>
    public TableSchema EffectiveTargetSchema { get; init; } = new();

    /// <summary>
    /// 非阻断性风险提示与方言适配告警列表。
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
