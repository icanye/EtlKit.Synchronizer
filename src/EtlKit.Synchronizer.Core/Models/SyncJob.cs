using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Security;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 顶层同步作业定义，聚合一组按阶段（Stage）编排的 <see cref="SyncTableTask"/> 表任务，
/// 以及 Cron 定时计划、表级并发度上限和瞬态重试策略。
/// </summary>
public sealed class SyncJob
{
    /// <summary>同步作业的唯一主键标识。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>作业的人类可读显示名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>可选的业务用途或调度备注说明。</summary>
    public string? Description { get; set; }

    /// <summary>定时调度或未传环境覆盖参数时默认使用的 <see cref="EnvironmentProfile.Key"/>。</summary>
    public string EnvironmentKey { get; set; } = "Dev";

    /// <summary>是否启用该作业的 Cron 自动定时触发。</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>可选的 5 段或 6 段（含秒）Cron 表达式，由基础设施层 <c>Cronos</c> 结合 <see cref="TimeZoneId"/> 解析。</summary>
    public string? CronExpression { get; set; }

    /// <summary>解析 <see cref="CronExpression"/> 时使用的 IANA 或 Windows 时区标识（默认 <c>UTC</c>）。</summary>
    public string TimeZoneId { get; set; } = "UTC";

    /// <summary>同一执行阶段（<see cref="SyncTableTask.ExecutionStage"/>）内允许并行同步的最大表数。</summary>
    public int MaxParallelTables { get; set; } = 4;

    /// <summary>单张表遇到网络闪断等瞬态故障时的最大自动重试次数。</summary>
    public int MaxRetryAttempts { get; set; } = 2;

    /// <summary>当前阶段存在失败表任务时，是否仍允许继续执行后续阶段（默认 <see langword="false"/>，即立即阻断下游依赖阶段）。</summary>
    public bool ContinueOnStageFailure { get; set; }

    /// <summary>隶属于本作业的分阶段表同步任务列表。</summary>
    public List<SyncTableTask> Tasks { get; set; } = [];

    /// <summary>作业所属创建者用户 ID（历史升级未认领前可能为空，初始化或首次引导管理员时自动认领）。</summary>
    public Guid? OwnerUserId { get; set; }

    /// <summary>记录创建时间（UTC）。</summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>记录最后更新时间（UTC）。</summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 定义 <see cref="SyncJob"/> 内部单张源表（或自定义 SQL / HTTP API 接口）到目标表的同步配置、批次边界、水位线与跨库兼容策略。
/// </summary>
public sealed class SyncTableTask
{
    /// <summary>流式批次的默认单批行数（<c>2,000</c> 行）。</summary>
    public const int DefaultBatchRowCount = 2000;

    /// <summary>流式批次的默认单批内存字节上限（<c>32 MiB = 33,554,432</c> 字节）。</summary>
    public const long DefaultMaxBatchBytes = 33_554_432;

    /// <summary>表同步任务的唯一主键标识。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>所属父作业 <see cref="SyncJob.Id"/>。</summary>
    public Guid SyncJobId { get; set; }

    /// <summary>单表同步任务标题（默认 <c>State N</c>，其中 <c>N</c> 为第几个任务）。</summary>
    public string? Title { get; set; }

    /// <summary>可选的单表同步任务业务描述（默认为空）。</summary>
    public string? Description { get; set; }

    /// <summary>
    /// 升序阶段编号（1, 2, 3...）。相同阶段的任务在 <see cref="SyncJob.MaxParallelTables"/> 并发度内并行执行，
    /// 全部完成后才进入下一阶段（用于保障主表/维表先于子表/事实表同步）。
    /// </summary>
    public int ExecutionStage { get; set; } = 1;

    /// <summary>父作业触发时是否启用本表任务。</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>源数据源 <see cref="DataSourceProfile.Id"/>。</summary>
    public Guid SourceDataSourceId { get; set; }

    /// <summary>源数据提取类型（默认 <see cref="SyncSourceKind.Table"/> 物理源表；支持 <see cref="SyncSourceKind.CustomSql"/> 与 <see cref="SyncSourceKind.HttpApi"/>）。</summary>
    public SyncSourceKind SourceKind { get; set; } = SyncSourceKind.Table;

    /// <summary>当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.CustomSql"/> 时执行的自定义只读查询 SQL（以 <c>SELECT</c> 或 <c>WITH</c> 开头）。</summary>
    public string? SourceQuerySql { get; set; }

    /// <summary>当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.HttpApi"/> 时的接口端点、参数化占位符、分页与深度节点展平配置。</summary>
    public HttpApiSourceConfig? SourceApiConfig { get; set; }

    /// <summary>可选源表 Schema 覆盖值（为空时回退使用数据源默认 Schema；自定义 SQL / HTTP API 模式下忽略）。</summary>
    public string? SourceSchema { get; set; }

    /// <summary>未加引号的源表名；当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.CustomSql"/> 或 <see cref="SyncSourceKind.HttpApi"/> 时作为运行日志与列表展示别名。</summary>
    public string SourceTable { get; set; } = string.Empty;

    /// <summary>
    /// 可选的附加 <c>WHERE</c> 过滤条件片段（不含前导 <c>WHERE</c> 关键字）。
    /// 严禁包含多语句分号、注释截断或 DDL/DML 关键字；增量水位线始终通过独立的 <c>DbParameter</c> 参数化绑定。
    /// </summary>
    public string? ParameterizedFilterSql { get; set; }

    /// <summary>目标数据源 <see cref="DataSourceProfile.Id"/>。</summary>
    public Guid TargetDataSourceId { get; set; }

    /// <summary>可选目标表 Schema 覆盖值（为空时回退使用目标数据源默认 Schema）。</summary>
    public string? TargetSchema { get; set; }

    /// <summary>未加引号的目标表名。</summary>
    public string TargetTable { get; set; } = string.Empty;

    /// <summary>同步写入模式（全量覆盖影子表切换 / 增量追加 / 增量 Upsert）。</summary>
    public SyncMode SyncMode { get; set; } = SyncMode.FullOverwrite;

    /// <summary>目标表自动建表与安全增量演进策略。</summary>
    public SchemaSyncPolicy SchemaSyncPolicy { get; set; } = SchemaSyncPolicy.AutoSyncSafeAdditive;

    /// <summary>单个 <see cref="RowBatch"/> 的最大行数阈值（支持 <c>1000</c> / <c>2000</c> / <c>5000</c> 及自定义正整数）。</summary>
    public int BatchSize { get; set; } = DefaultBatchRowCount;

    /// <summary>单个 <see cref="RowBatch"/> 的估算内存字节上限（默认 <c>32 MiB</c>，防止宽表 <c>CLOB</c>/<c>BLOB</c>/<c>JSON</c> 撑爆内存）。</summary>
    public long MaxBatchBytes { get; set; } = DefaultMaxBatchBytes;

    /// <summary>增量拉取使用的单调递增源表水位线列名（时间戳列或自增数值列）。</summary>
    public string? WatermarkColumn { get; set; }

    /// <summary>上一次全表成功落盘并校准序列后持久化的高水位值字符串（ISO-8601 时间或不变区域性数值）。</summary>
    public string? LastWatermarkValue { get; set; }

    /// <summary>
    /// 显式指定的逻辑主键列名列表。当源表无物理主键但需要执行非全量覆盖模式时，用于提供唯一行定位依据。
    /// </summary>
    public List<string> LogicalKeyColumns { get; set; } = [];

    /// <summary>可选的显式列映射与裁剪列表；为空列表时默认对源表全部列按同名 1:1 映射。</summary>
    public List<ColumnMapping> ColumnMappings { get; set; } = [];

    /// <summary>目标端为 Oracle 时针对空字符串（<c>""</c>）的处理策略。</summary>
    public OracleEmptyStringPolicy OracleEmptyStringPolicy { get; set; } = OracleEmptyStringPolicy.RelaxColumnNullability;

    /// <summary>针对超过 28 位有效数字的高精度数值归一化策略。</summary>
    public HighPrecisionNumericPolicy HighPrecisionNumericPolicy { get; set; } = HighPrecisionNumericPolicy.PassThroughAsStringOrRound;

    /// <summary>
    /// 结合探查到的源表结构 <paramref name="sourceSchema"/> 校验当前任务配置的领域安全约束。
    /// </summary>
    /// <param name="sourceSchema">源表实时探查得到的表结构元数据。</param>
    /// <returns>人类可读的校验错误消息列表；若列表为空表示配置合法。</returns>
    public IReadOnlyList<string> ValidateAgainstSourceSchema(TableSchema sourceSchema)
    {
        ArgumentNullException.ThrowIfNull(sourceSchema);
        var errors = new List<string>();

        if (BatchSize <= 0)
        {
            errors.Add($"BatchSize 必须大于 0（当前值：{BatchSize}）。");
        }

        if (MaxBatchBytes <= 0)
        {
            errors.Add($"MaxBatchBytes 必须大于 0（当前值：{MaxBatchBytes}）。");
        }

        if (SourceKind == SyncSourceKind.CustomSql &&
            !CustomQuerySqlGuard.TryValidateReadOnlyQuery(SourceQuerySql, out _, out string? queryError))
        {
            errors.Add(queryError ?? "CustomSql 模式必须提供合法的只读查询 SQL。");
        }

        if (SourceKind == SyncSourceKind.HttpApi &&
            (SourceApiConfig is null || string.IsNullOrWhiteSpace(SourceApiConfig.EndpointPath)))
        {
            errors.Add("HttpApi 模式必须配置 SourceApiConfig 且 EndpointPath 不能为空。");
        }

        // 数据一致性硬性护栏：无物理主键且未指定逻辑键的源表/自定义查询/API 结果集无法安全去重，若放行增量或重试会导致目标端产生无法清理的重复脏数据，故强制限定为 FullOverwrite
        bool hasEffectiveKeys = sourceSchema.HasPrimaryKey || LogicalKeyColumns.Count > 0;
        if (!hasEffectiveKeys && SyncMode != SyncMode.FullOverwrite)
        {
            errors.Add(
                $"源表 '{sourceSchema.TableName}' 无物理主键且未配置 LogicalKeyColumns，仅允许使用 {nameof(SyncMode.FullOverwrite)} 全量覆盖模式。");
        }

        // 增量追加没有幂等覆盖能力，必须依赖单调递增的 WatermarkColumn 界定拉取窗口
        if (SyncMode == SyncMode.IncrementalAppend && string.IsNullOrWhiteSpace(WatermarkColumn))
        {
            errors.Add($"{nameof(SyncMode.IncrementalAppend)} 增量追加模式必须指定 WatermarkColumn 水位线列。");
        }

        // 预先核对水位线列、逻辑主键列与列映射真实存在于源元数据中，避免运行期动态拼接 SQL 时失败或引入非法列名
        if (!string.IsNullOrWhiteSpace(WatermarkColumn) &&
            !sourceSchema.Columns.Any(c => string.Equals(c.Name, WatermarkColumn, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"配置的 WatermarkColumn '{WatermarkColumn}' 在源表 '{sourceSchema.TableName}' 中不存在。");
        }

        foreach (var keyCol in LogicalKeyColumns)
        {
            if (!sourceSchema.Columns.Any(c => string.Equals(c.Name, keyCol, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"配置的 LogicalKeyColumn '{keyCol}' 在源表 '{sourceSchema.TableName}' 中不存在。");
            }
        }

        foreach (var mapping in ColumnMappings.Where(m => m.IsIncluded))
        {
            if (!sourceSchema.Columns.Any(c => string.Equals(c.Name, mapping.SourceColumn, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"列映射配置的源列 '{mapping.SourceColumn}' 在源表 '{sourceSchema.TableName}' 中不存在。");
            }
        }

        return errors;
    }
}

/// <summary>
/// 描述单列从源列名到目标列名的映射、裁剪开关及可选类型/空值兜底规则。
/// </summary>
public sealed class ColumnMapping
{
    /// <summary>源表未加引号的原始列名。</summary>
    public string SourceColumn { get; set; } = string.Empty;

    /// <summary>目标表未加引号的列名。</summary>
    public string TargetColumn { get; set; } = string.Empty;

    /// <summary>是否将该列纳入本次同步（默认 <see langword="true"/>）。</summary>
    public bool IsIncluded { get; set; } = true;

    /// <summary>可选的目标端标准中间类型强制覆盖值。</summary>
    public CanonicalDataType? TargetTypeOverride { get; set; }

    /// <summary>当源端列值为 <see langword="null"/> 时在归一化阶段填充的可选默认字面量。</summary>
    public string? DefaultValueWhenNull { get; set; }
}
