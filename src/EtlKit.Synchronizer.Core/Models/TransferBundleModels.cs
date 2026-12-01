using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 全局导出包的加密保护与凭据导出策略。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TransferSecretMode
{
    /// <summary>无密码脱敏模式（默认）：明文 JSON 导出，不含数据源密码（保留原用户 PBKDF2 哈希），导入新建数据源时密码留空并列出待补填清单。</summary>
    Omit = 0,

    /// <summary>口令整包加密模式：使用用户导出时输入的保护口令经 PBKDF2-SHA256 + AES-256-GCM 对整个导出数据体（含数据源密码与用户哈希）执行二次加密，外层仅留元数据与各模块条数摘要。</summary>
    PassphraseEncrypted = 1
}

/// <summary>
/// 全局导入遇到同 GUID 或同名唯一键记录时的冲突处理策略。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TransferConflictPolicy
{
    /// <summary>跳过已存在记录（默认，最安全）。</summary>
    SkipExisting = 0,

    /// <summary>覆盖更新已存在记录（数据源若未携带新密码则保留目标库既有密文）。</summary>
    OverwriteExisting = 1
}

/// <summary>
/// 全局配置导入导出模块勾选配置。
/// </summary>
public sealed class TransferSelection
{
    /// <summary>是否包含环境配置（<c>EnvironmentProfiles</c>）。</summary>
    public bool IncludeEnvironments { get; set; } = true;

    /// <summary>是否包含数据源配置（<c>DataSourceProfiles</c>）。勾选 <see cref="IncludeJobs"/> 时必须为 <see langword="true"/>。</summary>
    public bool IncludeDataSources { get; set; } = true;

    /// <summary>是否包含同步作业与子任务（<c>SyncJobs</c> / <c>SyncTableTasks</c>）。导入后所有作业强制默认不启用。</summary>
    public bool IncludeJobs { get; set; } = true;

    /// <summary>是否包含用户账号（<c>UserAccounts</c>，绝不包含瞬态会话）。</summary>
    public bool IncludeUsers { get; set; }

    /// <summary>是否包含用户资产权限（<c>SyncJobGrants</c>）。</summary>
    public bool IncludeJobGrants { get; set; }
}

/// <summary>
/// 跨版本向后兼容的全局配置导出包顶层信封（仅支持老版本包导入新版本系统）。
/// </summary>
public sealed class TransferBundle
{
    /// <summary>当前系统支持的最高导出包格式版本号（v2 支持口令整包二次加密信封，同时向后兼容 v1 导出包）。</summary>
    public const int CurrentFormatVersion = 2;

    /// <summary>导出包格式版本号（当前为 <c>2</c>；大于系统支持版本时拒绝导入）。</summary>
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    /// <summary>导出时的应用版本标识（可选）。</summary>
    public string? AppVersion { get; set; }

    /// <summary>导出时间（UTC）。</summary>
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>执行导出的管理员用户名。</summary>
    public string? ExportedBy { get; set; }

    /// <summary>本导出包的加密保护与凭据导出模式。</summary>
    public TransferSecretMode SecretMode { get; set; } = TransferSecretMode.Omit;

    /// <summary>
    /// 整包加密导出包外层暴露的各模块记录条数摘要（仅在存在 <see cref="EncryptedPayload"/> 时填充），
    /// 供导入端在解密前展示模块数量与勾选状态，不包含任何明文配置或敏感凭据。
    /// </summary>
    public TransferBundlePayloadCounts? PayloadCounts { get; set; }

    /// <summary>
    /// 经用户导出保护口令（PBKDF2-SHA256 + AES-256-GCM）整包二次加密后的完整数据载荷信封（<c>enc:v1:...</c>）。
    /// 当该字段非空时，顶层各模块列表为空，所有环境、用户（含密码哈希）、数据源（含数据库密码）、作业与权限数据均封装在密文内。
    /// </summary>
    public string? EncryptedPayload { get; set; }

    /// <summary>判断该导出包是否采用 v2 整包二次加密信封格式。</summary>
    [JsonIgnore]
    public bool HasEncryptedPayload => !string.IsNullOrWhiteSpace(EncryptedPayload);

    /// <summary>环境配置列表（整包加密模式下为空，数据位于 <see cref="EncryptedPayload"/> 内）。</summary>
    public List<TransferEnvironmentItem> Environments { get; set; } = [];

    /// <summary>用户账号列表（不含 AuthSessions；整包加密模式下为空，数据位于 <see cref="EncryptedPayload"/> 内）。</summary>
    public List<TransferUserItem> Users { get; set; } = [];

    /// <summary>数据源配置列表（整包加密模式下为空，数据位于 <see cref="EncryptedPayload"/> 内）。</summary>
    public List<TransferDataSourceItem> DataSources { get; set; } = [];

    /// <summary>同步作业及其分阶段子任务列表（整包加密模式下为空，数据位于 <see cref="EncryptedPayload"/> 内）。</summary>
    public List<TransferJobItem> Jobs { get; set; } = [];

    /// <summary>用户作业共享授权列表（整包加密模式下为空，数据位于 <see cref="EncryptedPayload"/> 内）。</summary>
    public List<TransferJobGrantItem> JobGrants { get; set; } = [];
}

/// <summary>
/// 整包加密导出包外层公开的各模块记录条数摘要（零明文配置与零凭据泄漏）。
/// </summary>
public sealed class TransferBundlePayloadCounts
{
    /// <summary>环境配置条数。</summary>
    public int Environments { get; set; }

    /// <summary>用户账号条数。</summary>
    public int Users { get; set; }

    /// <summary>数据源配置条数。</summary>
    public int DataSources { get; set; }

    /// <summary>同步作业条数。</summary>
    public int Jobs { get; set; }

    /// <summary>用户资产权限条数。</summary>
    public int JobGrants { get; set; }
}

/// <summary>导出包中的单个运行环境配置项。</summary>
public sealed class TransferEnvironmentItem
{
    /// <summary>原始环境 GUID（为空时导入自动生成）。</summary>
    public Guid? Id { get; set; }

    /// <summary>环境唯一标识键（必填，如 Dev / Test / Prod）。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>环境显示名称（必填）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>可选环境描述。</summary>
    public string? Description { get; set; }

    /// <summary>环境变量键值对字典（可选，默认空字典）。</summary>
    public Dictionary<string, string>? Variables { get; set; }

    /// <summary>默认单批行数（可选，默认 2000）。</summary>
    public int? DefaultBatchSize { get; set; }

    /// <summary>默认同阶段最大并发表数（可选，默认 4）。</summary>
    public int? MaxParallelTables { get; set; }

    /// <summary>默认命令超时秒数（可选，默认 120）。</summary>
    public int? DefaultCommandTimeoutSeconds { get; set; }
}

/// <summary>导出包中的单个用户账号项。</summary>
public sealed class TransferUserItem
{
    /// <summary>原始用户 GUID（保持原 GUID 导入）。</summary>
    public Guid? Id { get; set; }

    /// <summary>登录用户名（必填）。</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>显示名称（可选，默认同用户名）。</summary>
    public string? DisplayName { get; set; }

    /// <summary>跨机可移植的 PBKDF2-SHA256 密码哈希（可选；若为空则导入时自动生成随机密码并要求首次改密）。</summary>
    public string? PasswordHash { get; set; }

    /// <summary>用户角色（默认 Viewer）。</summary>
    public UserRole? Role { get; set; }

    /// <summary>是否启用（默认 true）。</summary>
    public bool? IsEnabled { get; set; }

    /// <summary>是否强制首次登录改密（默认 false）。</summary>
    public bool? MustChangePassword { get; set; }
}

/// <summary>导出包中的单个数据源配置项。</summary>
public sealed class TransferDataSourceItem
{
    /// <summary>原始数据源 GUID（保持原 GUID 导入，供作业任务直接引用）。</summary>
    public Guid? Id { get; set; }

    /// <summary>数据源名称（必填）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>数据源引擎类型（必填）。</summary>
    public DbEngine Engine { get; set; }

    /// <summary>主机名或基础 URL（必填，HTTP API 引擎也可在 Options.HttpApi.BaseUrl 提供）。</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>端口号（可选，默认 0 使用引擎默认端口）。</summary>
    public int? Port { get; set; }

    /// <summary>数据库名或服务名（可选）。</summary>
    public string? DatabaseName { get; set; }

    /// <summary>默认 Schema（可选）。</summary>
    public string? DefaultSchema { get; set; }

    /// <summary>登录用户名（可选）。</summary>
    public string? Username { get; set; }

    /// <summary>
    /// 经一次性口令 AES-256-GCM 加密的凭据信封（仅用于兼容 v1 导出包的逐项数据源加密格式；v2 整包加密时敏感凭据统一封装在 <see cref="TransferBundle.EncryptedPayload"/> 内）。
    /// </summary>
    public string? ProtectedPasswordEnvelope { get; set; }

    /// <summary>可选关联环境键。</summary>
    public string? EnvironmentKey { get; set; }

    /// <summary>强类型驱动选项（老版本缺失字段自动补默认值）。</summary>
    public DriverProfileOptions? Options { get; set; }

    /// <summary>原始所有者用户 GUID（若目标库不存在该用户则自动归属当前导入管理员）。</summary>
    public Guid? OwnerUserId { get; set; }

    /// <summary>共享范围（可选，默认 Private）。</summary>
    public DataSourceShareScope? ShareScope { get; set; }
}

/// <summary>导出包中的单个同步作业项。</summary>
public sealed class TransferJobItem
{
    /// <summary>原始作业 GUID（保持原 GUID 导入）。</summary>
    public Guid? Id { get; set; }

    /// <summary>作业名称（必填）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>作业描述（可选）。</summary>
    public string? Description { get; set; }

    /// <summary>关联环境键（必填）。</summary>
    public string EnvironmentKey { get; set; } = "Dev";

    /// <summary>导出时的启用状态（导入时无论原值如何一律强制置为 false）。</summary>
    public bool? IsEnabled { get; set; }

    /// <summary>Cron 表达式（可选）。</summary>
    public string? CronExpression { get; set; }

    /// <summary>调度时区（可选，默认 UTC）。</summary>
    public string? TimeZoneId { get; set; }

    /// <summary>同阶段最大并发数（可选，默认 4）。</summary>
    public int? MaxParallelTables { get; set; }

    /// <summary>失败重试次数（可选，默认 2）。</summary>
    public int? MaxRetryAttempts { get; set; }

    /// <summary>阶段失败后是否继续后续阶段（可选，默认 false）。</summary>
    public bool? ContinueOnStageFailure { get; set; }

    /// <summary>原始所有者用户 GUID（若目标库不存在该用户则自动归属当前导入管理员）。</summary>
    public Guid? OwnerUserId { get; set; }

    /// <summary>隶属于本作业的子任务列表。</summary>
    public List<TransferTableTaskItem> Tasks { get; set; } = [];
}

/// <summary>导出包中的单个同步子任务项（老版本缺失的新字段均自动补默认）。</summary>
public sealed class TransferTableTaskItem
{
    /// <summary>原始子任务 GUID。</summary>
    public Guid? Id { get; set; }

    /// <summary>任务标题（老版本缺省时自动补默认 State N）。</summary>
    public string? Title { get; set; }

    /// <summary>任务描述（可选，默认为空）。</summary>
    public string? Description { get; set; }

    /// <summary>执行阶段（可选，默认 1）。</summary>
    public int? ExecutionStage { get; set; }

    /// <summary>子任务启用态（可选，默认 true）。</summary>
    public bool? IsEnabled { get; set; }

    /// <summary>源数据源 GUID（必填）。</summary>
    public Guid SourceDataSourceId { get; set; }

    /// <summary>源数据提取类型（老版本缺省时默认 Table）。</summary>
    public SyncSourceKind? SourceKind { get; set; }

    /// <summary>自定义只读 SQL（可选）。</summary>
    public string? SourceQuerySql { get; set; }

    /// <summary>HTTP API 源配置（可选）。</summary>
    public HttpApiSourceConfig? SourceApiConfig { get; set; }

    /// <summary>源 Schema（可选）。</summary>
    public string? SourceSchema { get; set; }

    /// <summary>源表名或别名。</summary>
    public string? SourceTable { get; set; }

    /// <summary>附加只读过滤 SQL（可选）。</summary>
    public string? ParameterizedFilterSql { get; set; }

    /// <summary>目标数据源 GUID（必填）。</summary>
    public Guid TargetDataSourceId { get; set; }

    /// <summary>目标 Schema（可选）。</summary>
    public string? TargetSchema { get; set; }

    /// <summary>目标表名（必填）。</summary>
    public string TargetTable { get; set; } = string.Empty;

    /// <summary>同步模式（可选，默认 FullOverwrite）。</summary>
    public SyncMode? SyncMode { get; set; }

    /// <summary>表结构同步策略（可选，默认 AutoSyncSafeAdditive）。</summary>
    public SchemaSyncPolicy? SchemaSyncPolicy { get; set; }

    /// <summary>单批行数（可选，默认 2000）。</summary>
    public int? BatchSize { get; set; }

    /// <summary>单批内存字节上限（可选，默认 32 MiB）。</summary>
    public long? MaxBatchBytes { get; set; }

    /// <summary>水位线列名（可选）。</summary>
    public string? WatermarkColumn { get; set; }

    /// <summary>导出时的水位线值（导入默认清空，仅当显式开启保留水位线时保留）。</summary>
    public string? LastWatermarkValue { get; set; }

    /// <summary>逻辑主键列名集合（可选）。</summary>
    public List<string>? LogicalKeyColumns { get; set; }

    /// <summary>列映射规则集合（可选）。</summary>
    public List<ColumnMapping>? ColumnMappings { get; set; }

    /// <summary>Oracle 空字符串策略（可选）。</summary>
    public OracleEmptyStringPolicy? OracleEmptyStringPolicy { get; set; }

    /// <summary>高精度数值策略（可选）。</summary>
    public HighPrecisionNumericPolicy? HighPrecisionNumericPolicy { get; set; }
}

/// <summary>导出包中的单个作业共享授权项。</summary>
public sealed class TransferJobGrantItem
{
    /// <summary>被共享的作业 GUID（必填）。</summary>
    public Guid SyncJobId { get; set; }

    /// <summary>被授权的用户 GUID（必填）。</summary>
    public Guid UserId { get; set; }

    /// <summary>授权级别（可选，默认 ReadOnly）。</summary>
    public SyncJobGrantPermission? Permission { get; set; }
}

/// <summary>全局导出请求载荷（<c>POST /api/transfer/export</c>）。</summary>
public sealed class TransferExportRequest
{
    /// <summary>要导出的模块勾选项。</summary>
    public TransferSelection Selection { get; init; } = new();

    /// <summary>导出保护模式（默认无密码脱敏导出；选 <see cref="TransferSecretMode.PassphraseEncrypted"/> 时使用口令整包二次加密）。</summary>
    public TransferSecretMode SecretMode { get; init; } = TransferSecretMode.Omit;

    /// <summary>当 <see cref="SecretMode"/> 为 <see cref="TransferSecretMode.PassphraseEncrypted"/> 时必填的保护口令（长度 ≥ 8）。</summary>
    public string? Passphrase { get; init; }
}

/// <summary>全局导入预检与执行请求载荷（<c>POST /api/transfer/preview</c> 与 <c>POST /api/transfer/import</c>）。</summary>
public sealed class TransferImportRequest
{
    /// <summary>待导入的全局配置包 JSON 对象。</summary>
    public TransferBundle Bundle { get; init; } = new();

    /// <summary>用户本次勾选要导入的模块（勾选作业时强制要求同时勾选数据源）。</summary>
    public TransferSelection Selection { get; init; } = new();

    /// <summary>同 GUID 或同名冲突策略（默认跳过已存在）。</summary>
    public TransferConflictPolicy ConflictPolicy { get; init; } = TransferConflictPolicy.SkipExisting;

    /// <summary>当导出包采用口令整包加密（v2）或旧版数据源密码加密（v1）时用于解密的保护口令。</summary>
    public string? Passphrase { get; init; }

    /// <summary>导入作业时是否保留导出包中的历史水位线（默认 false，清空水位线防止新库错位）。</summary>
    public bool PreserveWatermarks { get; init; }

    /// <summary>导入新用户时是否忽略原哈希并重置为随机初始密码且强制首次改密（默认 false，保留原哈希）。</summary>
    public bool ResetImportedUserPasswords { get; init; }
}

/// <summary>单个模块在导入预检或导入完成后的数量统计。</summary>
public sealed class TransferModuleStats
{
    /// <summary>模块标识名（Environments / Users / DataSources / Jobs / JobGrants）。</summary>
    public string Module { get; init; } = string.Empty;

    /// <summary>本次是否勾选导入该模块。</summary>
    public bool Selected { get; init; }

    /// <summary>导出包中该模块的记录总数。</summary>
    public int TotalInBundle { get; init; }

    /// <summary>预计或实际新建的记录数。</summary>
    public int ToCreate { get; init; }

    /// <summary>预计或实际覆盖更新的记录数。</summary>
    public int ToOverwrite { get; init; }

    /// <summary>预计或实际跳过的记录数。</summary>
    public int ToSkip { get; init; }
}

/// <summary>全局导入预检响应（<c>POST /api/transfer/preview</c>）。</summary>
public sealed class TransferPreviewResponse
{
    /// <summary>导出包格式版本号。</summary>
    public int FormatVersion { get; init; }

    /// <summary>导出时间（UTC）。</summary>
    public DateTime ExportedAtUtc { get; init; }

    /// <summary>导出包凭据保护模式。</summary>
    public TransferSecretMode SecretMode { get; init; }

    /// <summary>是否需要用户输入保护口令才能解密导出包或数据源密码。</summary>
    public bool RequiresPassphrase { get; init; }

    /// <summary>是否通过全部前置校验可直接执行导入。</summary>
    public bool CanImport { get; init; }

    /// <summary>各模块的新建/覆盖/跳过统计。</summary>
    public IReadOnlyList<TransferModuleStats> Modules { get; init; } = [];

    /// <summary>阻断性校验错误列表。</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>非阻断性提示（含向后兼容默认值补齐、作业将强制禁用及待补填密码说明）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>重置初始密码的新导入用户凭据摘要（仅在勾选 ResetImportedUserPasswords 或旧包缺失哈希时返回一次）。</summary>
public sealed class TransferGeneratedUserPassword
{
    /// <summary>用户名。</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>一次性随机初始密码（首次登录强制修改）。</summary>
    public string InitialPassword { get; init; } = string.Empty;
}

/// <summary>全局导入执行结果响应（<c>POST /api/transfer/import</c>）。</summary>
public sealed class TransferImportResultResponse
{
    /// <summary>各模块最终落库统计。</summary>
    public IReadOnlyList<TransferModuleStats> Modules { get; init; } = [];

    /// <summary>导入后因未携带密码而需要管理员前往数据源页补填密码的数据源名称清单。</summary>
    public IReadOnlyList<string> DataSourcesNeedingPassword { get; init; } = [];

    /// <summary>新导入且自动生成了临时初始密码的用户清单（仅此一次展示）。</summary>
    public IReadOnlyList<TransferGeneratedUserPassword> GeneratedUserPasswords { get; init; } = [];

    /// <summary>执行过程中记录的兼容补齐或跳过告警信息。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
