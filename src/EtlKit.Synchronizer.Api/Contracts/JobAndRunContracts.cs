using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Api.Contracts;

/// <summary>
/// 创建或更新多表同步作业（<c>POST/PUT /api/jobs</c>）的请求载荷。
/// </summary>
public sealed class UpsertSyncJobRequest
{
    /// <summary>
    /// 同步作业唯一名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 作业业务说明。
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// 默认绑定的环境 Key（如 <c>Dev</c>、<c>Prod</c>）。
    /// </summary>
    public string EnvironmentKey { get; init; } = "Dev";

    /// <summary>
    /// 可选 5 段或 6 段 Cron 定时表达式（为空表示仅手动触发）。
    /// </summary>
    public string? CronExpression { get; init; }

    /// <summary>
    /// Cron 评估时区标识（默认 <c>UTC</c>，支持 Windows 或 IANA 时区名）。
    /// </summary>
    public string TimeZoneId { get; init; } = "UTC";

    /// <summary>
    /// 是否启用该作业的定时调度（默认 <see langword="true"/>）。
    /// </summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// 同一执行阶段内最大并行表数（未传时可读取 <see cref="MaxParallelTablesOverride"/> 或回退至环境默认值）。
    /// </summary>
    public int? MaxParallelTables { get; init; }

    /// <summary>
    /// 与前端契约兼容的并行表数覆盖字段别名。
    /// </summary>
    public int? MaxParallelTablesOverride { get; init; }

    /// <summary>
    /// 单表瞬态故障最大指数退避重试次数（默认 2 次）。
    /// </summary>
    public int MaxRetryAttempts { get; init; } = 2;

    /// <summary>
    /// 前置阶段发生表同步失败时是否仍继续执行后续阶段（默认 <see langword="false"/>）。
    /// </summary>
    public bool ContinueOnStageFailure { get; init; }

    /// <summary>
    /// 归属该作业的分阶段单表同步任务列表。
    /// </summary>
    public List<UpsertSyncTableTaskRequest> Tasks { get; init; } = [];
}

/// <summary>
/// 同步作业内单张表同步任务的配置请求项。
/// </summary>
public sealed class UpsertSyncTableTaskRequest
{
    /// <summary>
    /// 子任务 ID（更新作业时传入已有 ID 可无缝保留历史增量水位线 <c>LastWatermarkValue</c>）。
    /// </summary>
    public Guid? Id { get; init; }

    /// <summary>
    /// 任务标题（默认 <c>State N</c>，<c>N</c> 为第几个任务）。
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// 可选任务描述（默认为空）。
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// 分阶段执行序号（从 1 开始升序执行）。
    /// </summary>
    public int ExecutionStage { get; init; } = 1;

    /// <summary>
    /// 是否启用该单表任务（默认 <see langword="true"/>）。
    /// </summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// 源数据源 ID。
    /// </summary>
    public Guid SourceDataSourceId { get; init; }

    /// <summary>
    /// 源数据提取类型（默认 <see cref="SyncSourceKind.Table"/> 物理源表；设为 <see cref="SyncSourceKind.CustomSql"/> 时从只读 SQL 结果集同步）。
    /// </summary>
    public SyncSourceKind SourceKind { get; init; } = SyncSourceKind.Table;

    /// <summary>
    /// 自定义只读 SQL 查询语句（当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.CustomSql"/> 时必填，仅允许单条 <c>SELECT</c>/<c>WITH</c> 只读查询）。
    /// </summary>
    public string? SourceQuerySql { get; init; }

    /// <summary>
    /// HTTP/REST API 源端接口、参数占位符、分页与深度节点/数组展平配置（当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.HttpApi"/> 时必填）。
    /// </summary>
    public HttpApiSourceConfig? SourceApiConfig { get; init; }

    /// <summary>
    /// 可选源表 Schema（自定义 SQL 模式下忽略）。
    /// </summary>
    public string? SourceSchema { get; init; }

    /// <summary>
    /// 源表名称（物理表模式必填；自定义 SQL 模式下留空时后端自动生成 <c>[SQL] 目标表名</c> 作为展示别名）。
    /// </summary>
    public string SourceTable { get; init; } = string.Empty;

    /// <summary>
    /// 可选安全过滤谓词片段（不含 <c>WHERE</c> 关键字，严禁包含分号、注释或 DDL/DML 关键字）。
    /// </summary>
    public string? ParameterizedFilterSql { get; init; }

    /// <summary>
    /// 目标数据源 ID。
    /// </summary>
    public Guid TargetDataSourceId { get; init; }

    /// <summary>
    /// 可选目标表 Schema。
    /// </summary>
    public string? TargetSchema { get; init; }

    /// <summary>
    /// 目标表名称。
    /// </summary>
    public string TargetTable { get; init; } = string.Empty;

    /// <summary>
    /// 同步写入模式。
    /// </summary>
    public SyncMode SyncMode { get; init; } = SyncMode.FullOverwrite;

    /// <summary>
    /// 表结构同步策略。
    /// </summary>
    public SchemaSyncPolicy SchemaSyncPolicy { get; init; } = SchemaSyncPolicy.AutoSyncSafeAdditive;

    /// <summary>
    /// 单批次行数上限（默认 2000，支持 1000/2000/5000 及自定义正整数）。
    /// </summary>
    public int BatchSize { get; init; } = SyncTableTask.DefaultBatchRowCount;

    /// <summary>
    /// 单批次内存字节上限（默认 32 MiB = 33,554,432 字节）。
    /// </summary>
    public long MaxBatchBytes { get; init; } = SyncTableTask.DefaultMaxBatchBytes;

    /// <summary>
    /// 增量同步水位线源列名（可选）。
    /// </summary>
    public string? WatermarkColumn { get; init; }

    /// <summary>
    /// 显式初始化或覆盖的起始水位线值（更新作业时若为 <see langword="null"/> 且 <see cref="ResetWatermark"/> 为 <see langword="false"/>，则保留已落盘水位线）。
    /// </summary>
    public string? LastWatermarkValue { get; init; }

    /// <summary>
    /// 更新作业时是否强制清空已保存的增量水位线以重跑全量增量窗口。
    /// </summary>
    public bool ResetWatermark { get; init; }

    /// <summary>
    /// 无物理主键表显式指定的逻辑主键列名列表。
    /// </summary>
    public List<string> LogicalKeyColumns { get; init; } = [];

    /// <summary>
    /// 字段级重命名、筛选与类型覆盖映射列表（为空表示全列同名映射）。
    /// </summary>
    public List<ColumnMapping> ColumnMappings { get; init; } = [];

    /// <summary>
    /// Oracle 空字符串处理策略。
    /// </summary>
    public OracleEmptyStringPolicy OracleEmptyStringPolicy { get; init; } = OracleEmptyStringPolicy.RelaxColumnNullability;

    /// <summary>
    /// 超 28 位高精度数值归一化策略。
    /// </summary>
    public HighPrecisionNumericPolicy HighPrecisionNumericPolicy { get; init; } = HighPrecisionNumericPolicy.PassThroughAsStringOrRound;
}

/// <summary>
/// 快捷启停作业定时调度的请求载荷。
/// </summary>
public sealed class SetJobEnabledRequest
{
    /// <summary>
    /// 是否启用定时调度。
    /// </summary>
    public bool IsEnabled { get; init; }
}

/// <summary>
/// 手动立即触发同步作业的可选参数载荷。
/// </summary>
public sealed class TriggerJobRequest
{
    /// <summary>
    /// 可选的本次运行环境 Key 覆盖值（例如在 <c>Test</c> 环境试跑作业）。
    /// </summary>
    public string? EnvironmentKey { get; init; }
}

/// <summary>
/// 同步作业摘要中关联数据源的轻量只读引用视图（仅含非敏感元数据，供前端多维数据源筛选与引擎标签展示，绝不含连接地址与凭据）。
/// </summary>
public sealed class JobDataSourceRefResponse
{
    /// <summary>
    /// 数据源唯一标识 ID。
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// 数据源展示名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 数据库引擎类型。
    /// </summary>
    public DbEngine Engine { get; init; }

    /// <summary>
    /// 数据源所有者用户 ID（未归属时为 <see langword="null"/>）。
    /// </summary>
    public Guid? OwnerUserId { get; init; }

    /// <summary>
    /// 数据源共享范围（<c>Private</c> / <c>SharedReadOnly</c> / <c>SharedReadWrite</c>）。
    /// </summary>
    public DataSourceShareScope ShareScope { get; init; }
}

/// <summary>
/// 同步作业列表展开行（ExpandRow）使用的轻量级子任务摘要视图（不含连接凭据、SQL 正文或列映射明细，对 Viewer 同样安全）。
/// </summary>
public sealed class JobTaskSummaryResponse
{
    /// <summary>子任务唯一标识 ID。</summary>
    public Guid Id { get; init; }

    /// <summary>任务标题（默认 <c>State N</c>）。</summary>
    public string? Title { get; init; }

    /// <summary>可选任务业务描述。</summary>
    public string? Description { get; init; }

    /// <summary>升序执行阶段编号（1, 2, 3...）。</summary>
    public int ExecutionStage { get; init; }

    /// <summary>是否启用该子任务。</summary>
    public bool IsEnabled { get; init; }

    /// <summary>源数据提取类型（物理表 / 自定义 SQL / HTTP API）。</summary>
    public SyncSourceKind SourceKind { get; init; }

    /// <summary>源数据源引擎只读快照。</summary>
    public DbEngine? SourceEngine { get; init; }

    /// <summary>源数据源名称只读快照。</summary>
    public string? SourceDataSourceName { get; init; }

    /// <summary>源表 Schema（可选）。</summary>
    public string? SourceSchema { get; init; }

    /// <summary>源表名称或展示别名。</summary>
    public string SourceTable { get; init; } = string.Empty;

    /// <summary>目标数据源引擎只读快照。</summary>
    public DbEngine? TargetEngine { get; init; }

    /// <summary>目标数据源名称只读快照。</summary>
    public string? TargetDataSourceName { get; init; }

    /// <summary>目标表 Schema（可选）。</summary>
    public string? TargetSchema { get; init; }

    /// <summary>目标表名称。</summary>
    public string TargetTable { get; init; } = string.Empty;

    /// <summary>同步写入模式。</summary>
    public SyncMode SyncMode { get; init; }

    /// <summary>单批次行数上限。</summary>
    public int BatchSize { get; init; }

    /// <summary>增量水位线列名（可选）。</summary>
    public string? WatermarkColumn { get; init; }
}

/// <summary>
/// 同步作业列表摘要响应视图。
/// </summary>
public class SyncJobSummaryResponse
{
    /// <summary>
    /// 作业 ID。
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// 作业名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 作业描述。
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// 默认运行环境 Key。
    /// </summary>
    public string EnvironmentKey { get; init; } = string.Empty;

    /// <summary>
    /// 是否启用定时调度。
    /// </summary>
    public bool IsEnabled { get; init; }

    /// <summary>
    /// Cron 表达式。
    /// </summary>
    public string? CronExpression { get; init; }

    /// <summary>
    /// Cron 评估时区标识。
    /// </summary>
    public string TimeZoneId { get; init; } = "UTC";

    /// <summary>
    /// 同阶段最大并行同步表数。
    /// </summary>
    public int MaxParallelTables { get; init; }

    /// <summary>
    /// 与前端契约对齐的并行表数覆盖字段。
    /// </summary>
    public int MaxParallelTablesOverride => MaxParallelTables;

    /// <summary>
    /// 单表瞬态故障最大重试次数。
    /// </summary>
    public int MaxRetryAttempts { get; init; }

    /// <summary>
    /// 阶段失败后是否继续后续阶段。
    /// </summary>
    public bool ContinueOnStageFailure { get; init; }

    /// <summary>
    /// 子表同步任务总数。
    /// </summary>
    public int TaskCount { get; init; }

    /// <summary>
    /// 当前是否有正在排队或执行中的活跃实例。
    /// </summary>
    public bool IsRunning { get; init; }

    /// <summary>
    /// 下次 Cron 计划触发时间（UTC）。
    /// </summary>
    public DateTime? NextRunAtUtc { get; init; }

    /// <summary>
    /// 最近一次运行实例 ID。
    /// </summary>
    public Guid? LastRunId { get; init; }

    /// <summary>
    /// 最近一次运行状态。
    /// </summary>
    public SyncRunStatus? LastRunStatus { get; init; }

    /// <summary>
    /// 最近一次运行触发时间（UTC）。
    /// </summary>
    public DateTime? LastRunAtUtc { get; init; }

    /// <summary>
    /// 作业所有者用户 ID。
    /// </summary>
    public Guid? OwnerUserId { get; init; }

    /// <summary>
    /// 作业所有者登录用户名。
    /// </summary>
    public string? OwnerUsername { get; init; }

    /// <summary>
    /// 作业所有者页面展示名称。
    /// </summary>
    public string? OwnerDisplayName { get; init; }

    /// <summary>
    /// 当前登录用户对该作业实际生效的有效访问级别（<c>ReadOnly</c> / <c>Operate</c> / <c>Owner</c> / <c>Admin</c>）。
    /// </summary>
    public ResourceAccessLevel EffectiveAccess { get; init; }

    /// <summary>
    /// 该作业全部子表任务引用的去重源数据源轻量摘要列表（按名称升序排列，仅含非敏感元数据）。
    /// </summary>
    public List<JobDataSourceRefResponse> SourceDataSources { get; init; } = [];

    /// <summary>
    /// 该作业全部子表任务引用的去重目标数据源轻量摘要列表（按名称升序排列，仅含非敏感元数据）。
    /// </summary>
    public List<JobDataSourceRefResponse> TargetDataSources { get; init; } = [];

    /// <summary>
    /// 按执行阶段与标题升序排列的轻量级子任务摘要列表（供 <c>/jobs</c> 列表展开行直接展示各子任务明细）。
    /// </summary>
    public List<JobTaskSummaryResponse> TaskSummaries { get; init; } = [];

    /// <summary>
    /// 创建时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>
    /// 最后修改时间（UTC）。
    /// </summary>
    public DateTime UpdatedAtUtc { get; init; }
}

/// <summary>
/// 同步作业详情中的单表任务只读响应视图，内联源/目标数据源名称与引擎快照以便 <c>Viewer</c> 无需访问数据源列表即可完整展示映射关系。
/// </summary>
public sealed class SyncTableTaskResponse
{
    /// <summary>表同步任务的唯一主键标识。</summary>
    public Guid Id { get; init; }

    /// <summary>所属父作业 ID。</summary>
    public Guid SyncJobId { get; init; }

    /// <summary>任务标题（默认 <c>State N</c>）。</summary>
    public string? Title { get; init; }

    /// <summary>可选任务描述。</summary>
    public string? Description { get; init; }

    /// <summary>升序阶段编号（1, 2, 3...）。</summary>
    public int ExecutionStage { get; init; }

    /// <summary>父作业触发时是否启用本表任务。</summary>
    public bool IsEnabled { get; init; }

    /// <summary>源数据源 ID。</summary>
    public Guid SourceDataSourceId { get; init; }

    /// <summary>源数据源名称只读快照（供无数据源目录权限的观察员直接展示）。</summary>
    public string? SourceDataSourceName { get; init; }

    /// <summary>源数据源引擎类型只读快照。</summary>
    public DbEngine? SourceEngine { get; init; }

    /// <summary>源数据提取类型（物理表或自定义只读 SQL）。</summary>
    public SyncSourceKind SourceKind { get; init; } = SyncSourceKind.Table;

    /// <summary>当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.CustomSql"/> 时配置的自定义只读查询 SQL。</summary>
    public string? SourceQuerySql { get; init; }

    /// <summary>
    /// HTTP/REST API 源端接口、参数占位符、分页与深度节点/数组展平配置（当 <see cref="SourceKind"/> 为 <see cref="SyncSourceKind.HttpApi"/> 时必填）。
    /// </summary>
    public HttpApiSourceConfig? SourceApiConfig { get; init; }

    /// <summary>可选源表 Schema 覆盖值。</summary>
    public string? SourceSchema { get; init; }

    /// <summary>未加引号的源表名；自定义 SQL 模式下为展示别名。</summary>
    public string SourceTable { get; init; } = string.Empty;

    /// <summary>可选附加 <c>WHERE</c> 过滤条件片段。</summary>
    public string? ParameterizedFilterSql { get; init; }

    /// <summary>目标数据源 ID。</summary>
    public Guid TargetDataSourceId { get; init; }

    /// <summary>目标数据源名称只读快照（供无数据源目录权限的观察员直接展示）。</summary>
    public string? TargetDataSourceName { get; init; }

    /// <summary>目标数据源引擎类型只读快照。</summary>
    public DbEngine? TargetEngine { get; init; }

    /// <summary>可选目标表 Schema 覆盖值。</summary>
    public string? TargetSchema { get; init; }

    /// <summary>未加引号的目标表名。</summary>
    public string TargetTable { get; init; } = string.Empty;

    /// <summary>同步写入模式。</summary>
    public SyncMode SyncMode { get; init; }

    /// <summary>目标表结构同步策略。</summary>
    public SchemaSyncPolicy SchemaSyncPolicy { get; init; }

    /// <summary>单批次最大行数阈值。</summary>
    public int BatchSize { get; init; }

    /// <summary>单批次估算内存字节上限。</summary>
    public long MaxBatchBytes { get; init; }

    /// <summary>增量水位线源列名。</summary>
    public string? WatermarkColumn { get; init; }

    /// <summary>最近一次成功落盘后的高水位值。</summary>
    public string? LastWatermarkValue { get; init; }

    /// <summary>无物理主键表显式指定的逻辑主键列名列表。</summary>
    public IReadOnlyList<string> LogicalKeyColumns { get; init; } = [];

    /// <summary>显式列映射与裁剪列表。</summary>
    public IReadOnlyList<ColumnMapping> ColumnMappings { get; init; } = [];

    /// <summary>Oracle 空字符串处理策略。</summary>
    public OracleEmptyStringPolicy OracleEmptyStringPolicy { get; init; }

    /// <summary>高精度数值归一化策略。</summary>
    public HighPrecisionNumericPolicy HighPrecisionNumericPolicy { get; init; }
}

/// <summary>
/// 同步作业完整详情响应视图（含全部子表任务配置、内联数据源快照与水位线状态）。
/// </summary>
public sealed class SyncJobDetailResponse : SyncJobSummaryResponse
{
    /// <summary>
    /// 按执行阶段升序排列的子表同步任务明细列表。
    /// </summary>
    public IReadOnlyList<SyncTableTaskResponse> Tasks { get; init; } = [];
}

/// <summary>
/// 为指定同步作业新增或更新单个成员共享授权（<c>POST /api/jobs/{id}/grants</c>）的请求载荷。
/// </summary>
public sealed class UpsertJobGrantRequest
{
    /// <summary>接收授权的成员用户 ID。</summary>
    public Guid UserId { get; init; }

    /// <summary>授予的作业权限级别（<c>ReadOnly</c> / <c>Operate</c>；目标为 <c>Viewer</c> 时仅允许 <c>ReadOnly</c>）。</summary>
    public SyncJobGrantPermission Permission { get; init; } = SyncJobGrantPermission.ReadOnly;
}

/// <summary>
/// 同步作业显式共享授权明细响应视图（同时用于作业侧与用户侧授权查询）。
/// </summary>
public sealed class SyncJobGrantResponse
{
    /// <summary>被授权的同步作业 ID。</summary>
    public Guid SyncJobId { get; init; }

    /// <summary>被授权的同步作业名称。</summary>
    public string JobName { get; init; } = string.Empty;

    /// <summary>被授权用户 ID。</summary>
    public Guid UserId { get; init; }

    /// <summary>被授权用户登录名。</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>被授权用户页面展示名。</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>被授权用户当前 RBAC 角色。</summary>
    public UserRole UserRole { get; init; }

    /// <summary>数据库中落盘的原始授予权限级别。</summary>
    public SyncJobGrantPermission Permission { get; init; }

    /// <summary>按 <c>min(UserRole, Permission)</c> 实时计算的最终生效权限级别。</summary>
    public SyncJobGrantPermission EffectivePermission { get; init; }

    /// <summary>执行本次授权的管理员或作业所有者用户名（若授权人账号已删除则为 <see langword="null"/>）。</summary>
    public string? GrantedByUsername { get; init; }

    /// <summary>授权创建或更新时间（UTC）。</summary>
    public DateTime GrantedAtUtc { get; init; }
}

/// <summary>
/// 管理员将单个同步作业所有权移交给目标成员（<c>POST /api/jobs/{id}/transfer-owner</c>）的请求载荷。
/// </summary>
public sealed class TransferOwnerRequest
{
    /// <summary>接收作业所有权的目标用户 ID（必须为已启用的 <c>Admin</c> 或 <c>Operator</c>）。</summary>
    public Guid TargetUserId { get; init; }
}

/// <summary>
/// 当前登录用户可见作业范围内处于排队或运行中的活跃实例计数响应（<c>GET /api/runs/active-count</c>）。
/// </summary>
public sealed class ActiveRunsCountResponse
{
    /// <summary>当前用户可见范围内的活跃运行实例总数。</summary>
    public int ActiveRuns { get; init; }
}

/// <summary>
/// 同步作业分页查询响应视图（<c>GET /api/jobs/paged</c>）。
/// </summary>
public sealed class PagedJobsResponse
{
    /// <summary>当前页同步作业摘要列表（包含子任务展开行摘要）。</summary>
    public IReadOnlyList<SyncJobSummaryResponse> Items { get; init; } = [];

    /// <summary>符合筛选条件的同步作业总记录数。</summary>
    public int TotalCount { get; init; }

    /// <summary>当前页码（从 1 开始）。</summary>
    public int Page { get; init; }

    /// <summary>每页记录数。</summary>
    public int PageSize { get; init; }
}

/// <summary>
/// 分页查询运行历史的响应视图。
/// </summary>
public sealed class PagedRunsResponse
{
    /// <summary>
    /// 当前页运行摘要记录列表。
    /// </summary>
    public IReadOnlyList<SyncRunSummaryResponse> Items { get; init; } = [];

    /// <summary>
    /// 符合筛选条件的总记录条数。
    /// </summary>
    public int TotalCount { get; init; }

    /// <summary>
    /// 当前页码（从 1 开始）。
    /// </summary>
    public int Page { get; init; }

    /// <summary>
    /// 每页大小。
    /// </summary>
    public int PageSize { get; init; }
}

/// <summary>
/// 单次同步运行汇总摘要视图。
/// </summary>
public class SyncRunSummaryResponse
{
    /// <summary>
    /// 运行实例 ID。
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// 关联的同步作业 ID。
    /// </summary>
    public Guid SyncJobId { get; init; }

    /// <summary>
    /// 触发时的作业名称快照。
    /// </summary>
    public string JobNameSnapshot { get; init; } = string.Empty;

    /// <summary>
    /// 实际生效的环境 Key。
    /// </summary>
    public string EnvironmentKey { get; init; } = string.Empty;

    /// <summary>
    /// 触发来源（<c>Manual</c> / <c>Cron</c>）。
    /// </summary>
    public string TriggerSource { get; init; } = string.Empty;

    /// <summary>
    /// 运行汇总状态。
    /// </summary>
    public SyncRunStatus Status { get; init; }

    /// <summary>
    /// 纳入本次执行的子表总数。
    /// </summary>
    public int TotalTables { get; init; }

    /// <summary>
    /// 已成功完成的子表数。
    /// </summary>
    public int SucceededTables { get; init; }

    /// <summary>
    /// 执行失败的子表数。
    /// </summary>
    public int FailedTables { get; init; }

    /// <summary>
    /// 累计读取总行数。
    /// </summary>
    public long RowsRead { get; init; }

    /// <summary>
    /// 累计写入总行数。
    /// </summary>
    public long RowsWritten { get; init; }

    /// <summary>
    /// 累计处理微批次数。
    /// </summary>
    public int BatchesProcessed { get; init; }

    /// <summary>
    /// 入队创建时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>
    /// 开始执行时间（UTC）。
    /// </summary>
    public DateTime? StartedAtUtc { get; init; }

    /// <summary>
    /// 结束时间（UTC）。
    /// </summary>
    public DateTime? FinishedAtUtc { get; init; }

    /// <summary>
    /// 最近批次进度心跳时间（UTC）。
    /// </summary>
    public DateTime? LastHeartbeatUtc { get; init; }

    /// <summary>
    /// 顶层错误摘要（失败或取消时非空）。
    /// </summary>
    public string? ErrorSummary { get; init; }
}

/// <summary>
/// 单次同步运行完整详情视图（含各子表实时读写进度、序列校准值与脱敏诊断摘要）。
/// </summary>
public sealed class SyncRunDetailResponse : SyncRunSummaryResponse
{
    /// <summary>
    /// 顶层脱敏诊断摘要。
    /// </summary>
    public string? DiagnosticExcerpt { get; init; }

    /// <summary>
    /// 按执行阶段排列的单表运行日志明细列表。
    /// </summary>
    public IReadOnlyList<SyncTableRunLog> TableLogs { get; init; } = [];
}

/// <summary>
/// 取消运行请求（<c>POST /api/runs/{runId}/cancel</c>）的响应载荷。
/// </summary>
public sealed class CancelRunResponse
{
    /// <summary>
    /// 目标运行实例 ID。
    /// </summary>
    public Guid RunId { get; init; }

    /// <summary>
    /// 是否成功向排队或活跃任务发出协作式取消信号。
    /// </summary>
    public bool CancelSignaled { get; init; }

    /// <summary>
    /// 发出信号后的最新运行状态快照。
    /// </summary>
    public SyncRunStatus Status { get; init; }
}
