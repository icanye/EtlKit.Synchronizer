# 系统架构设计规格 (Architecture Specification)

本文档定义 `EtlKit.Synchronizer` 的四层模块边界、`EtlKit 2.1.0` 有界批次数据面、原生 `.NET` 分阶段编排控制面、五引擎关系型元数据库持久化与免重启热切换模型以及 `Microsoft.Extensions.DependencyInjection` 生命周期管理规范。

---

## 1. 架构设计原则与核心边界

1. **控制面（Control Plane）与数据面（Data Plane）彻底解耦**：
   - **控制面**：仅流转标量标识（`JobId`、`RunId`、`EnvironmentKey`）、配置元数据、水位线快照与统计指标（`RowsRead`、`RowsWritten`、`BatchesProcessed`、`LastHeartbeatUtc`）。严禁任何行级业务数据进入调度状态或持久化日志。
   - **数据面**：围绕 `RowBatch`（`object?[]` 行数组 + 列描述符）在内存中按批次有界流转，由 `ISyncPipelineRunner` 编排 `EtlKit 2.1.0` TPL Dataflow 组件完成“源端顺序流式读取 -> 跨库类型与边界归一化 -> 目标端原生批量写入”。
2. **`O(N)` 键控适配器取代 `O(N²)` 两两组合**：
   - 5 种数据库各自实现独立的 `IDbDialectSchemaProvider`、`IDbSourceReader`、`IDbTargetWriter`，通过 `.NET` 原生键控依赖注入（`[FromKeyedServices]` / `GetRequiredKeyedService<T>(DbEngine)`）动态装配，以 `5 + 5 + 5` 个高内聚组件支撑全部 `5 × 5 = 25` 种同步路径。
3. **纯粹 `Microsoft DI` 与极简组件栈**：
   - 不引入 `Elsa Workflows`、`Elsa Studio`、MediatR、Autofac、Quartz 等重型中间件；仅使用 `.NET 9` 基础类库、`EtlKit 2.1.0`、官方数据库驱动、`EF Core SQLite`、`Cronos` 与 `Polly.Core`。

---

## 2. 四层工程结构与依赖流向

依赖方向严格单向向内：`Api -> Infrastructure -> Engine -> Core`。

```mermaid
flowchart TD
    subgraph Phase2["Phase 2: Separated Web Console (web/)"]
        VueUI["Vue 3 (latest) + TypeScript + Pinia"]
    end

    subgraph Layer4["Layer 4: EtlKit.Synchronizer.Api"]
        Endpoints["RESTful OpenAPI Endpoints & DTO Validation"]
        AuthGuard["Bearer Auth, RBAC & IResourceAccessGuard"]
        OpenApiDoc["Microsoft.AspNetCore.OpenApi + Scalar UI"]
    end

    subgraph Layer3["Layer 3: EtlKit.Synchronizer.Infrastructure"]
        Orchestrator["NativeSyncJobOrchestrator & SyncSchedulerHostedService (Cronos)"]
        SqliteDb["Dynamic EF Core 9 Metadata DB (SQLite/PG/MySQL/MSSQL/Oracle, 9 Tables)"]
        Security["DataProtection, ConnectionStringGuard, BootstrapStore & PBKDF2 Auth"]
    end

    subgraph Layer2["Layer 2: EtlKit.Synchronizer.Engine"]
        Pipeline["EtlKitSyncPipelineRunner (EtlKit 2.1.0 TPL Dataflow)"]
        Normalizer["RowNormalizer (4 Cross-DB Edge Policies)"]
        SchemaSync["SchemaSynchronizer (Homogeneous & 5x5 DDL)"]
        Adapters["Keyed DB Adapters (SqlServer, MySql, Doris, Oracle, Postgres)"]
    end

    subgraph Layer1["Layer 1: EtlKit.Synchronizer.Core"]
        Domain["Enums, Domain Models, RowBatch & Core Interfaces"]
    end

    VueUI -->|"HTTP JSON /openapi/v1.json"| Endpoints
    Endpoints --> Orchestrator
    Endpoints --> SqliteDb
    Endpoints --> Security
    Endpoints --> SchemaSync
    Orchestrator --> SqliteDb
    Orchestrator --> Security
    Orchestrator --> SchemaSync
    Orchestrator --> Pipeline
    Pipeline --> Normalizer
    Pipeline --> Adapters
    SchemaSync --> Adapters
    Security --> Domain
    SqliteDb --> Domain
    Pipeline --> Domain
    Adapters --> Domain
```

### 各层职责明细
- **`EtlKit.Synchronizer.Core`**：
  - 定义枚举：`DbEngine`、`MetadataDbProvider`（`Sqlite` / `Postgres` / `MySql` / `SqlServer` / `Oracle`）、`SyncSourceKind`（`Table` 物理表 / `CustomSql` 自定义只读 SQL）、`SyncMode`、`SchemaSyncPolicy`、`SchemaDiffType`、`OracleEmptyStringPolicy`、`HighPrecisionNumericPolicy`、`CanonicalDataType`、`SyncRunStatus`、`UserRole`、`DataSourceShareScope`、`SyncJobGrantPermission`、`ResourceAccessLevel`。
  - 定义领域与传输模型：`MetadataDatabaseConfig`（加密引导配置）、`EnvironmentProfile`、`DataSourceProfile`（含 `OwnerUserId`/`ShareScope`）、`DriverProfileOptions`、`DorisDriverOptions`、`TableSchema`、`ColumnSchema`、`SchemaSyncPlan`、`SchemaDiffItem`、`SyncJob`（含 `OwnerUserId`）、`SyncTableTask`（含 `SourceKind`/`SourceQuerySql`）、`ColumnMapping`、`RowBatch`、`SyncBatchProgress`、`SyncRun`、`SyncTableRunLog`、`ResolvedConnectionContext`、`UserAccount`、`AuthSession`、`SyncJobGrant`。
  - 定义只读查询安全卫士：`CustomQuerySqlGuard`（词法级只读 SQL 校验，强制 `SELECT`/`WITH` 开头、拦截 52 个写/DDL/管理/外带/延时关键字、多语句分号、MySQL `#`/`/*!` 注释、未闭合引号与不配平括号，全链路四层复用）。
  - 定义核心契约：`ICredentialProtector`、`IPasswordHasher`、`IEnvironmentInterpolator`、`IConnectionStringGuard`、`IDbDialectSchemaProvider`（含 `InspectQuerySchemaAsync`）、`ISchemaSynchronizer`、`IDbSourceReader`、`IDbTargetWriter`、`ISyncPipelineRunner`、`ISyncJobOrchestrator`。
- **`EtlKit.Synchronizer.Engine`**：
  - 实现 `EtlKitSyncPipelineRunner`（`ISyncPipelineRunner`）：利用 `EtlKit` 2.1.0 的数据流原语（`RowTransformation<RowBatch>` + `CustomDestination<RowBatch>` + 有界背压 `Channel<RowBatch>`）串联 `IDbSourceReader` 与 `IDbTargetWriter`；支持 `SyncSourceKind.CustomSql` 通过 `InspectQuerySchemaAsync` 推断列结构并复用完整归一化与批次落盘管道。
  - 实现无状态 `RowNormalizer`：处理列映射重排、PostgreSQL `\0` 字节剥离与 `DateTimeKind` 校准、Oracle 空字符串策略（`OracleEmptyStringPolicy`）、高精度数值（`DECIMAL(38)` / Doris `LARGEINT`）策略（`HighPrecisionNumericPolicy`）。
  - 实现 `SchemaSynchronizer`（`ISchemaSynchronizer`，对 `CustomSql` 即使源目同引擎也强制走异构 DDL 建表）、`SqlDialectHelper.BuildCustomQuerySelectSql`（零包装直通/派生表包装/SQL Server CTE 改写）、`DorisStreamLoadClient` 与 5 个数据库的 `IDbDialectSchemaProvider`、`IDbSourceReader`、`IDbTargetWriter`（含影子临时表切换与序列校准）。
- **`EtlKit.Synchronizer.Infrastructure`**：
  - 实现五引擎关系型元数据库持久化与免重启热切换：`SynchronizerDbContext`（兼容 SQLite / PostgreSQL / MySQL / SQL Server / Oracle 的 9 表映射，所有长文本列不设 `> 4000` `HasMaxLength` 以兼容 Oracle `VARCHAR2`/`NCLOB`，列表类型空值严格序列化为 `"[]"`）、`MetadataConnectionStringBuilder`（禁止裸连接串，按 5 种官方强类型 `*ConnectionStringBuilder` 构造连接串与 EF Core 9 `DbContextOptions`，并统一分类 5 库唯一键/外键约束冲突映射 `409 Conflict`）、`MetadataBootstrapStore`（原子落盘加密 `App_Data/bootstrap.json`，测试隔离 SQLite 自动收敛同目录）、`DynamicSynchronizerDbContextFactory`（`lock` + `volatile` 不可变运行时快照，支持 `bootstrap.json` > 显式配置 > 默认 SQLite 三级启动解析与运行期 `SwitchActiveDatabase` 免重启热切换）、`SqlitePragmaConnectionInterceptor` 与 `SynchronizerDatabaseInitializer`（支持当前激活库 `InitializeAsync` 及热切换前目标库 `InitializeForOptionsAsync` 建 9 表、仅 SQLite 执行 WAL 与 `PRAGMA table_info` 平滑升级、历史资产认领、悬挂任务自愈与 `Dev`/`Test`/`Prod` 种子注入）。
  - 实现 `DataProtectionCredentialProtector`（`ICredentialProtector`，解密失败抛出带恢复指引的 `CredentialDecryptionException`）、`Pbkdf2PasswordHasher`（`IPasswordHasher`，PBKDF2-SHA256 100,000 次迭代 + `FixedTimeEquals`）、`OpaqueBearerTokenHelper`（256 位随机不透明令牌与 SHA-256 摘要）、`AuthOptions`、`EnvironmentInterpolator`（`IEnvironmentInterpolator`）、`ConnectionStringGuard`（`IConnectionStringGuard`，限制扩展键长 `<= 128` 防止栈溢出 DoS）、`FilterSqlGuard`（API 与运行期共享的只读谓词防注入卫士）与 `SecretRedactor`（含连接串密码、`Basic`/`Bearer` 认证头与 URI 凭据正则兜底擦除）。
  - 实现 `NativeSyncJobOrchestrator`（`ISyncJobOrchestrator`）、`SyncSchedulerHostedService`、`SyncRunExecutor`、`SyncRunStateStore` 与 `CronScheduleParser`：负责 Cron 定时触发、手动触发入队与失败补偿、单所有权 `ActiveRunControl` 取消管理、阶段并发编排与无锁心跳收尾。
- **`EtlKit.Synchronizer.Api`**：
  - 实现原生 `BearerTokenAuthenticationHandler`（方案名 `"Bearer"`，按 SHA-256 哈希实时校验可吊销服务端会话与账号启用态，统一输出 RFC 9457 `401`/`403` `ProblemDetails`）、默认拒绝（Default-Deny）RBAC 策略（`FallbackPolicy` + `RequireOperator` + `RequireAdmin`）以及无状态统一行级权限裁决器 `IResourceAccessGuard`（所有权隔离、公共数据源分级共享、`SyncJobGrants` 双向授权与 `min(UserRole, Permission)` 实时降级封顶）。
  - 按资源域划分端点组（`/api/auth`、`/api/users`、`/api/environments`、`/api/datasources`、`/api/schema`、`/api/jobs`（含 `JobGrantEndpoints`）、`/api/runs`），统一输出 RFC 9457 `ProblemDetails` 错误结构，挂载声明 `Bearer` SecurityScheme 的 `/openapi/v1.json` 与 `/scalar/v1`。

---

## 3. 数据面：`EtlKit 2.1.0` 有界 `RowBatch` 流式管道

### 3.1 为什么传输 `RowBatch` 而非逐行 `ExpandoObject`
公开版 `EtlKit 2.1.0` 在动态列场景下默认每行分配一个 `ExpandoObject`（底层字典装箱），在千万行同步下会产生严重的 Gen0/Gen2 GC 抖动；同时其内置 `DbMerge` 默认将目标表全量预加载至 C# 内存进行比对，大表必现 OOM。

因此，`Engine` 层统一以 **`RowBatch`** 作为 `EtlKit` Dataflow 管道的流转单元：
- 每个 `RowBatch` 包含只读列映射元数据、`IReadOnlyList<object?[]> Rows`、`BatchSequence`、`RowCount` 与 `EstimatedBytes`。
- **双重有界切批规则**：`IDbSourceReader` 使用 `CommandBehavior.SequentialAccess` 顺序读取游标，当累计行数达到任务配置的 **`BatchSize`**（前端可选 `1000` / `2000` / `5000` 等，默认 `2000`）**或**累计估算字节数达到 **`MaxBatchBytes`**（默认 `33,554,432` 即 `32 MB`）时立即封包下发，确保即便单行包含数 MB 的 `BLOB`/`CLOB` 也不会撑爆内存。
- **管道背压（Backpressure）**：`EtlKit` 块缓冲区容量限制为 `BoundedCapacity = 3`（内存中同表最多驻留约 3 个批次），当目标库写入较慢时自动阻塞源端读取游标，单表同步内存峰值稳定可控（通常 `< 128 MB`）。

### 3.2 单表同步管道时序图

```mermaid
sequenceDiagram
    autonumber
    participant Orch as ISyncJobOrchestrator
    participant Schema as ISchemaSynchronizer
    participant Runner as ISyncPipelineRunner (EtlKit)
    participant Reader as IDbSourceReader (Keyed)
    participant Norm as RowNormalizer
    participant Writer as IDbTargetWriter (Keyed)

    Orch->>Schema: EnsureTargetSchemaAsync(sourceCtx, targetCtx, task)
    Schema-->>Orch: Target TableSchema (or Staging Table Ready)
    Orch->>Runner: ExecuteTableSyncAsync(sourceCtx, targetCtx, task, onProgress, ct)
    loop Streaming Bounded Batches (BatchSize 1K/2K/5K or <= 32MB)
        Reader->>Runner: Yield RowBatch (SequentialAccess)
        Runner->>Norm: EtlKit RowTransformation<RowBatch> (Map & Coerce)
        Norm->>Writer: EtlKit Batch Sink -> WriteBatchesAsync
        Writer-->>Orch: SyncBatchProgress (RowsWritten, Heartbeat)
    end
    Writer->>Writer: Atomic Staging Swap (if FullOverwrite) & Calibrate Auto-Increment Sequence
    Writer-->>Runner: TargetWriteSummary (TotalRowsWritten, ReseededHighWaterMark)
    Runner-->>Orch: Advance LastWatermarkValue & Mark SyncTableRunLog Succeeded
```

---

## 4. 控制面：原生分阶段并发编排器 (`ISyncJobOrchestrator`)

单个 `SyncJob` 可包含一张或多张 `SyncTableTask`。为优雅支持主从外键依赖表（如先并行同步维度父表，再并行同步事实/明细子表），每张 `SyncTableTask` 拥有整数属性 **`ExecutionStage`**（默认 `1`，按升序分阶段执行）：

```mermaid
flowchart LR
    Trigger["Cronos Timer / POST Trigger"] --> Queue["BoundedChannel (Job Queue)"]
    Queue --> Worker["Orchestrator Worker Loop"]
    Worker --> Stage1["Stage 1 Tasks (Parallel.ForEachAsync <= MaxParallelTables)"]
    Stage1 -->|"All Stage 1 Succeeded"| Stage2["Stage 2 Tasks (Parallel.ForEachAsync <= MaxParallelTables)"]
    Stage2 --> Finalize["Update SyncRun Status (Succeeded / PartiallyFailed / Failed)"]
```

### 编排关键工程保障
1. **同作业防重入锁与原子键值移除**：同一 `SyncJobId` 在同一时刻仅允许一个活跃 `SyncRun` 执行；释放锁时统一使用 `TryRemove(new KeyValuePair<Guid, Guid>(syncJobId, runId))` 原子比对移除，彻底杜绝取消旧排队任务时误删同作业后续新运行锁。
2. **单所有权取消令牌与工作协程隔离 (`ActiveRunControl`)**：编排器为每个 `RunId` 维护含原子阶段状态机（`Queued` / `Started` / `CancelledBeforeStart`）的 `ActiveRunControl`，由 `ProcessQueuedRunAsync` 的 `finally` 单一路径负责释放 `CancellationTokenSource`（`CancelRunAsync` 仅发送 `CancelAsync()`），并在 `SyncSchedulerHostedService.ConsumeRunQueueAsync` 消费循环内部隔离单次运行异常，防止未捕获异常拖垮宿主。
3. **入队失败/取消数据库补偿**：当有界通道已满导致 `TriggerJobAsync` 写入取消或失败时，立即通过 `CancellationToken.None` 将已落库的 `SyncRun` 及 `SyncTableRunLog` 补偿终态化（`Cancelled`/`Failed`），防止遗留永久 `Queued` 僵尸记录；同时对 Cron 定时触发施加 2 秒入队超时，防止队满阻塞定时循环。
4. **无锁心跳协调与水位线列一致性护栏 (`TableHeartbeatCoordinator`)**：单表批次进度心跳通过原子占用位与在途 `Task` 跟踪替代 `SemaphoreSlim` 释放，并在持久化最终成功/失败状态前等待在途心跳收尾；水位线提交前强制校验库中最新 `WatermarkColumn` 未变更，且运行期在 SQL 拼接前通过 `FilterSqlGuard` 二次校验 `ParameterizedFilterSql`。
5. **瞬态故障重试 (`Polly.Core`)**：连接抖动、死锁牺牲品、Doris Stream Load 网络超时使用指数退避重试（配合 Doris 确定性 `label` 保证重试幂等）；若某阶段存在任务最终失败，后续依赖阶段中止执行，并将作业标记为 `Failed` 或 `PartiallyFailed`。
6. **启动崩溃自愈与计数重算（Startup Orphan Cleanup）**：宿主启动时扫描 SQLite 中状态仍为 `Queued` 或 `Running` 的遗留 `SyncRun` / `SyncTableRunLog`，统一订正为 `Failed`（注明 `"Interrupted by host restart"`）并加载完整子表日志重算父级 `SucceededTables`、`FailedTables`、`RowsRead`、`RowsWritten` 与 `BatchesProcessed` 汇总统计，避免前端看到永久卡死的“运行中”幽灵记录或失真计数。

---

## 5. 五引擎关系型元数据库模型与免重启热切换（9 张核心表：6 业务表 + 2 认证会话表 + 1 作业授权表）

平台元数据库原生支持 **SQLite（默认开箱即用，自动启用 WAL 模式）、PostgreSQL、MySQL、SQL Server、Oracle** 五种关系型数据库（EF Core 9 驱动包全量锁定 `9.*`）：
- **三级启动解析优先级 (`DynamicSynchronizerDbContextFactory`)**：1) 已落盘的加密 `App_Data/bootstrap.json`（密码由 `IDataProtectionProvider` 加密）-> 2) 显式注入的 `ConnectionStrings:SynchronizerMetadata` / `Synchronizer:MetadataProvider` / 非默认 `Synchronizer:SqliteConnectionString` -> 3) 默认 SQLite `App_Data/synchronizer.db`（空库时 `IsDatabaseConfigured = false` 引导进入两步向导；老库已有用户时直接就绪）。
- **免重启运行期热切换**：在首次引导调用 `POST /api/auth/setup` 传入目标 `database` 后，后端先防劫持探测目标库无既有用户，再通过 `SynchronizerDatabaseInitializer.InitializeForOptionsAsync` 自动建 9 表并注入 `Dev/Test/Prod`，随后写入首任管理员与会话、原子落盘 `bootstrap.json`（先写 `.tmp` 再 `File.Move` 覆盖），最后经 `DynamicSynchronizerDbContextFactory.SwitchActiveDatabase` 原子替换 `volatile` 运行时快照并调用 `ISyncJobOrchestrator.ReloadSchedulesAsync`，使下一次 API 请求与后台调度立即命中新库且返回的 Bearer Token 立即可用。
- **SQLite 专属 WAL 与平滑升级**：仅当激活驱动为 SQLite 时，连接拦截器自动激活 `PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;`，并对既有旧版 6/8 表 SQLite 库执行幂等补表与 `PRAGMA table_info` 补列（`OwnerUserId`/`ShareScope`/`SourceKind`/`SourceQuerySql` + `SyncJobGrants`），实现免删库平滑升级。

```mermaid
erDiagram
    UserAccounts ||--o{ AuthSessions : "UserId (CASCADE)"
    UserAccounts ||--o{ DataSourceProfiles : "OwnerUserId (RESTRICT)"
    UserAccounts ||--o{ SyncJobs : "OwnerUserId (RESTRICT)"
    UserAccounts ||--o{ SyncJobGrants : "UserId (CASCADE)"
    SyncJobs ||--o{ SyncJobGrants : "SyncJobId (CASCADE)"
    EnvironmentProfiles ||--o{ DataSourceProfiles : "EnvironmentKey (optional)"
    EnvironmentProfiles ||--o{ SyncJobs : "EnvironmentKey"
    DataSourceProfiles ||--o{ SyncTableTasks : "SourceDataSourceId"
    DataSourceProfiles ||--o{ SyncTableTasks : "TargetDataSourceId"
    SyncJobs ||--|{ SyncTableTasks : "SyncJobId"
    SyncJobs ||--o{ SyncRuns : "SyncJobId"
    SyncRuns ||--|{ SyncTableRunLogs : "SyncRunId"
    SyncTableTasks ||--o{ SyncTableRunLogs : "SyncTableTaskId"

    EnvironmentProfiles {
        Guid Id PK
        string Key UK "Dev / Test / Prod"
        string Name
        string Description "Nullable"
        string VariablesJson "JSON Dictionary<string,string>"
        int DefaultBatchSize "Default 2000"
        int MaxParallelTables "Default 4"
        int DefaultCommandTimeoutSeconds "Default 120"
        DateTime CreatedAtUtc
        DateTime UpdatedAtUtc
    }

    DataSourceProfiles {
        Guid Id PK
        string Name UK
        string Engine "SqlServer|MySql|Doris|Oracle|Postgres"
        string Host
        int Port
        string DatabaseName
        string DefaultSchema
        string Username
        string EncryptedPassword "DataProtection Ciphertext"
        string EnvironmentKey "Nullable"
        string OptionsJson "JSON DriverProfileOptions + DorisDriverOptions"
        Guid OwnerUserId "FK UserAccounts.Id (RESTRICT, Nullable)"
        string ShareScope "Private|SharedReadOnly|SharedReadWrite"
        DateTime CreatedAtUtc
        DateTime UpdatedAtUtc
    }

    SyncJobs {
        Guid Id PK
        string Name UK
        string Description "Nullable"
        string EnvironmentKey
        string CronExpression "Nullable 5/6-field Cron"
        string TimeZoneId "Default UTC"
        bool IsEnabled
        int MaxParallelTables "Default 4"
        int MaxRetryAttempts "Default 2"
        bool ContinueOnStageFailure "Default false"
        Guid OwnerUserId "FK UserAccounts.Id (RESTRICT, Nullable)"
        DateTime CreatedAtUtc
        DateTime UpdatedAtUtc
    }

    SyncTableTasks {
        Guid Id PK
        Guid SyncJobId FK
        int ExecutionStage "1, 2, 3..."
        bool IsEnabled "Default true"
        Guid SourceDataSourceId FK
        string SourceKind "Table|CustomSql (Default Table)"
        string SourceQuerySql "Nullable (Max 16384)"
        string SourceSchema
        string SourceTable
        string ParameterizedFilterSql "Nullable"
        Guid TargetDataSourceId FK
        string TargetSchema
        string TargetTable
        string SyncMode "FullOverwrite|IncrementalAppend|IncrementalUpsert"
        string SchemaSyncPolicy "RequireExisting|CreateIfMissing|AutoSyncSafeAdditive"
        int BatchSize "1000 / 2000 / 5000..."
        long MaxBatchBytes "Default 33554432 (32MB)"
        string WatermarkColumn "Nullable"
        string LastWatermarkValue "Nullable"
        string LogicalKeyColumnsJson "JSON List<string>"
        string ColumnMappingsJson "JSON List<ColumnMapping>"
        string OracleEmptyStringPolicy
        string HighPrecisionNumericPolicy
    }

    SyncRuns {
        Guid Id PK
        Guid SyncJobId FK
        string JobNameSnapshot
        string EnvironmentKey
        string TriggerSource "Manual|Cron"
        string Status "Queued|Running|Succeeded|PartiallyFailed|Failed|Cancelled"
        int TotalTables
        int SucceededTables
        int FailedTables
        long RowsRead
        long RowsWritten
        int BatchesProcessed
        DateTime CreatedAtUtc
        DateTime StartedAtUtc "Nullable"
        DateTime FinishedAtUtc "Nullable"
        DateTime LastHeartbeatUtc "Nullable"
        string ErrorSummary "Nullable"
        string DiagnosticExcerpt "Nullable"
    }

    SyncTableRunLogs {
        Guid Id PK
        Guid SyncRunId FK
        Guid SyncJobId
        Guid SyncTableTaskId "Indexed (no hard FK so history survives task edits)"
        string EnvironmentKey
        string TriggerSource
        int ExecutionStage
        string SourceTable
        string TargetTable
        string SyncMode
        string Status
        int AttemptCount
        long RowsRead
        long RowsWritten
        int BatchesProcessed
        string NewWatermarkValue "Nullable"
        long AutoIncrementReseededTo "Nullable"
        DateTime StartedAtUtc "Nullable"
        DateTime FinishedAtUtc "Nullable"
        DateTime LastHeartbeatUtc "Nullable"
        string ErrorSummary "Nullable"
        string DiagnosticExcerpt "Nullable (e.g. Doris ErrorURL 8KB)"
    }

    UserAccounts {
        Guid Id PK
        string Username
        string NormalizedUsername UK "Lowercase invariant unique"
        string DisplayName
        string PasswordHash "PBKDF2-SHA256 v1$100000$salt$hash"
        string Role "Admin|Operator|Viewer"
        bool IsEnabled
        bool MustChangePassword
        int FailedLoginAttempts
        DateTime LockoutEndUtc "Nullable"
        DateTime CreatedAtUtc
        DateTime UpdatedAtUtc
        DateTime LastLoginAtUtc "Nullable"
    }

    AuthSessions {
        Guid Id PK
        Guid UserId FK
        string TokenHash UK "SHA-256 hex digest (zero plaintext)"
        DateTime CreatedAtUtc
        DateTime ExpiresAtUtc
        DateTime LastUsedAtUtc "Nullable"
        DateTime RevokedAtUtc "Nullable"
    }

    SyncJobGrants {
        Guid SyncJobId PK,FK "SyncJobs.Id (CASCADE)"
        Guid UserId PK,FK "UserAccounts.Id (CASCADE)"
        string Permission "ReadOnly|Operate"
        Guid GrantedByUserId "Nullable audit user id"
        DateTime GrantedAtUtc
    }
```

---

## 6. `Microsoft.Extensions.DependencyInjection` 生命周期映射表

为保证多线程并发安全并杜绝捕获过期作用域（Captive Dependency），所有服务严格按下表生命周期注册：

| 服务契约 / 组件 | DI 生命周期 | 注册方式与并发隔离说明 |
| :--- | :--- | :--- |
| `AuthOptions` | `Singleton` | 绑定配置节 `Auth`（`SessionHours` 1..720、防爆破阈值与可选种子管理员配置） |
| `IPasswordHasher` (`Pbkdf2PasswordHasher`) | `Singleton` | 纯无状态 PBKDF2-SHA256（100,000 次迭代）+ `FixedTimeEquals` 密码哈希与校验器 |
| `BearerTokenAuthenticationHandler` | `Scoped` (Per-Request) | ASP.NET Core 原生认证处理器，内部经 `IDbContextFactory` 创建独立短生命周期上下文校验会话哈希与实时角色 |
| `IResourceAccessGuard` (`ResourceAccessGuard`) | `Singleton` | 纯无状态行级数据权限与作业授权裁决器，集中执行所有权隔离、公共数据源分级共享与 `min(UserRole, Permission)` 实时计算 |
| `ICredentialProtector` | `Singleton` | 基于线程安全的 `IDataProtectionProvider`（持久化密钥至 `App_Data/keys`） |
| `IEnvironmentInterpolator` | `Singleton` | 纯函数无状态 `${VAR}` 正则模板解析器 |
| `IConnectionStringGuard` | `Singleton` | 无状态，每次调用创建全新的 `*ConnectionStringBuilder` 白名单实例 |
| `IDbDialectSchemaProvider` (×5) | `KeyedSingleton` (`DbEngine`) | 无状态方言元数据探查与 DDL 生成器，按需短连接执行 |
| `IDbSourceReader` (×5) | `KeyedSingleton` (`DbEngine`) | 无状态流式批次读取器，每次 `ReadBatchesAsync` 独占新建并释放 `DbConnection` |
| `IDbTargetWriter` (×5) | `KeyedSingleton` (`DbEngine`) | 内部无业务状态；Doris 拓扑与 MySQL `local_infile` 能力缓存采用带 TTL 的 `ConcurrentDictionary` |
| `HttpClient` (`"DorisStreamLoad"`) | `IHttpClientFactory` | `SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = 10m }`，`Timeout = InfiniteTimeSpan` |
| `DorisStreamLoadClient` | `Singleton` | 通过显式工厂委托注入 `IHttpClientFactory`（避免与单元测试专用 `HttpClient` 构造函数在 DI 中产生二义性） |
| `ISchemaSynchronizer` (`SchemaSynchronizer`) | `Singleton` | 组合键控 `IDbDialectSchemaProvider` 完成结构比对与建表计划 |
| `ISyncPipelineRunner` (`EtlKitSyncPipelineRunner`) | `Singleton` | 每次调用在方法栈内局部实例化全新的 `EtlKit` Dataflow 节点，零共享可变状态 |
| `MetadataBootstrapStore` | `Singleton` | 原子读写加密 `App_Data/bootstrap.json`（先写 `.tmp` 再 `File.Move` 覆盖），隔离测试自动与临时 SQLite 同目录 |
| `DynamicSynchronizerDbContextFactory` (`IDbContextFactory<SynchronizerDbContext>`) | `Singleton` (Factory) | `lock` + `volatile` 不可变运行时快照工厂，支撑五引擎元数据库启动解析、并行分支隔离及免重启 `SwitchActiveDatabase` 热切换 |
| `SynchronizerDbContext` | `Scoped` | 委托 `IDbContextFactory<SynchronizerDbContext>.CreateDbContext()` 实时获取当前激活库上下文，热切换后下一次 API 请求立即生效 |
| `NativeSyncJobOrchestrator` (`ISyncJobOrchestrator`) + `SyncSchedulerHostedService` | `Singleton` + `HostedService` | 持有任务队列 `Channel` 与活跃运行 `CancellationTokenSource` 字典，内部访问数据库一律通过 `IDbContextFactory` 或 `IServiceScopeFactory` |

---

## 7. HTTP/REST API 源端同步扩展 (`DbEngine.HttpApi` + `SyncSourceKind.HttpApi`)

1. **键控源端适配器（Source-Only）**：`DbEngine.HttpApi` 注册键控 `IDbDialectSchemaProvider`（`HttpApiSchemaProvider`）与 `IDbSourceReader`（`HttpApiSourceReader`），不注册 `IDbTargetWriter`；API 端点层与作业校验拒绝将其配置为目标库。
2. **同步前认证与默认认证头自动填充 (`HttpApiAuthClient`)**：支持 `None`、`Basic`、`BearerToken`、`ApiKey` 与 `PreSyncEndpoint` 独立认证接口；可从认证响应 JSON 点路径或 `$header:HeaderName` 提取 `${auth.token}` 与扩展 `${auth.<key>}` 字段，自动填充 `Authorization: Bearer ${auth.token}` 或自定义 Header/Query，支持按 `DataSourceId` 进行线程安全 TTL 内存缓存。
3. **零反射参数化占位符与 JS/TS 风格函数求值 (`ApiExpressionEvaluator`)**：白名单解析 `DateNow()`、`DateUTCNow()`、`Today()`、`Yesterday()`、`DateAddDays/Hours/Minutes/Months`、`MonthStart/End`、`YearStart/End`、`Timestamp()`、`TimestampMs()`、`Guid()`、`Watermark()`、`UrlEncode()`、`Base64Encode()`、`Md5()`、`Sha256()`、`Lower/Upper/Trim/Coalesce` 等内置函数，以及环境变量、任务命名参数、认证变量与分页变量（`${page}`/`${pageSize}`/`${offset}`/`${limit}`/`${cursor}`）。
4. **深度节点解析与二维数组一维化展平 (`JsonRecordFlattener`)**：支持 `DataPath` 深度路径提取（如 `一级属性.二级属性.三级属性`）与 `UnwindArrayPaths` 单级/多级嵌套数组展开为一维行数据（自动继承父节点属性，支持 `PreserveEmptyUnwindParent` 类似 LEFT JOIN 语义），并自动推断 `TableSchema` 无缝复用 `SchemaSynchronizer` 与 5 库目标写入器。
5. **5 种分页与安全护栏**：支持 `None` / `PageNumber` / `OffsetLimit` / `Cursor` / `NextUrl` 分页遍历与 `MaxPages` 防死循环上限；`HttpApiUrlGuard` 拦截非 `http/https` 协议、云元数据链路本地 SSRF 地址与 CRLF 请求头注入；新增接口探查端点 `POST /api/datasources/{id}/api/schema` 严格遵守 `GET/POST` 防火墙规范。
