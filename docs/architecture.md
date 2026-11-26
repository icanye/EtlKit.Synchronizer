# 系统架构设计规格 (Architecture Specification)

本文档定义 `EtlKit.Synchronizer` 的四层模块边界、`EtlKit 2.1.0` 有界批次数据面、原生 `.NET` 分阶段编排控制面、SQLite WAL 元数据存储模型以及 `Microsoft.Extensions.DependencyInjection` 生命周期管理规范。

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
        OpenApiDoc["Microsoft.AspNetCore.OpenApi + Scalar UI"]
    end

    subgraph Layer3["Layer 3: EtlKit.Synchronizer.Infrastructure"]
        Orchestrator["NativeSyncJobOrchestrator & SyncSchedulerHostedService (Cronos)"]
        SqliteDb["EF Core SQLite (WAL Mode, 6 Tables)"]
        Security["DataProtectionCredentialProtector & ConnectionStringGuard"]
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
  - 定义枚举：`DbEngine`、`SyncMode`、`SchemaSyncPolicy`、`SchemaDiffType`、`OracleEmptyStringPolicy`、`HighPrecisionNumericPolicy`、`CanonicalDataType`、`SyncRunStatus`。
  - 定义领域与传输模型：`EnvironmentProfile`、`DataSourceProfile`、`DriverProfileOptions`、`DorisDriverOptions`、`TableSchema`、`ColumnSchema`、`SchemaSyncPlan`、`SchemaDiffItem`、`SyncJob`、`SyncTableTask`、`ColumnMapping`、`RowBatch`、`SyncBatchProgress`、`SyncRun`、`SyncTableRunLog`、`ResolvedConnectionContext`。
  - 定义核心契约：`ICredentialProtector`、`IEnvironmentInterpolator`、`IConnectionStringGuard`、`IDbDialectSchemaProvider`、`ISchemaSynchronizer`、`IDbSourceReader`、`IDbTargetWriter`、`ISyncPipelineRunner`、`ISyncJobOrchestrator`。
- **`EtlKit.Synchronizer.Engine`**：
  - 实现 `EtlKitSyncPipelineRunner`（`ISyncPipelineRunner`）：利用 `EtlKit` 2.1.0 的数据流原语（`RowTransformation<RowBatch>` + `CustomDestination<RowBatch>` + 有界背压 `Channel<RowBatch>`）串联 `IDbSourceReader` 与 `IDbTargetWriter`。
  - 实现无状态 `RowNormalizer`：处理列映射重排、PostgreSQL `\0` 字节剥离与 `DateTimeKind` 校准、Oracle 空字符串策略（`OracleEmptyStringPolicy`）、高精度数值（`DECIMAL(38)` / Doris `LARGEINT`）策略（`HighPrecisionNumericPolicy`）。
  - 实现 `SchemaSynchronizer`（`ISchemaSynchronizer`）、`DorisStreamLoadClient` 与 5 个数据库的 `IDbDialectSchemaProvider`、`IDbSourceReader`、`IDbTargetWriter`（含影子临时表切换与序列校准）。
- **`EtlKit.Synchronizer.Infrastructure`**：
  - 实现 `SynchronizerDbContext`（SQLite WAL 6 表映射及 JSON 值转换器）、`SqlitePragmaConnectionInterceptor` 与 `SynchronizerDatabaseInitializer`（启动初始化、WAL 配置、悬挂任务自愈与 `Dev`/`Test`/`Prod` 种子数据）。
  - 实现 `DataProtectionCredentialProtector`（`ICredentialProtector`）、`EnvironmentInterpolator`（`IEnvironmentInterpolator`）、`ConnectionStringGuard`（`IConnectionStringGuard`）与 `SecretRedactor`。
  - 实现 `NativeSyncJobOrchestrator`（`ISyncJobOrchestrator`）、`SyncSchedulerHostedService`、`SyncRunExecutor`、`SyncRunStateStore` 与 `CronScheduleParser`：负责 Cron 定时触发、手动触发入队、运行中 `CancellationTokenSource` 注册与取消、阶段并发编排与心跳刷新。
- **`EtlKit.Synchronizer.Api`**：
  - 按资源域划分端点组（`/api/environments`、`/api/datasources`、`/api/schema`、`/api/jobs`、`/api/runs`），统一输出 RFC 9457 `ProblemDetails` 错误结构，挂载 `/openapi/v1.json` 与 `/scalar/v1`。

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
1. **同作业防重入锁**：同一 `SyncJobId` 在同一时刻仅允许一个活跃 `SyncRun` 执行；若定时触发时上一轮尚未结束，记录跳过日志而不并发叠加执行，防止临时表冲突与水位线竞争。
2. **细粒度取消传播 (`CancellationTokenSource` Registry)**：编排器在 `ConcurrentDictionary<Guid, CancellationTokenSource>` 中维护活跃 `RunId` 的链接取消令牌（关联 `IHostApplicationLifetime.ApplicationStopping`）。调用 `POST /api/runs/{id}/cancel` 或服务优雅停机时，取消信号直达底层 `DbDataReader`、`SqlBulkCopy`、`NpgsqlBinaryImporter` 与 Doris `HttpClient`。
3. **瞬态故障重试 (`Polly.Core`)**：连接抖动、死锁牺牲品、Doris Stream Load 网络超时使用指数退避重试（配合 Doris 确定性 `label` 保证重试幂等）；若某阶段存在任务最终失败，后续依赖阶段中止执行，并将作业标记为 `Failed` 或 `PartiallyFailed`。
4. **启动崩溃自愈（Startup Orphan Cleanup）**：宿主启动时扫描 SQLite 中状态仍为 `Queued` 或 `Running` 的遗留 `SyncRun` / `SyncTableRunLog`，统一订正为 `Failed`（注明 `"Host restarted before run completion"`），避免前端看到永久卡死的“运行中”幽灵记录。

---

## 5. SQLite (WAL) 元数据存储模型（6 张核心表）

元数据持久化采用内嵌 **SQLite**，连接初始化时自动开启 **`PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;`**，支持后台作业高频更新进度心跳与前端 API 并发读取互不阻塞。

```mermaid
erDiagram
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
        DateTime CreatedAtUtc
        DateTime UpdatedAtUtc
    }

    SyncTableTasks {
        Guid Id PK
        Guid SyncJobId FK
        int ExecutionStage "1, 2, 3..."
        bool IsEnabled "Default true"
        Guid SourceDataSourceId FK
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
```

---

## 6. `Microsoft.Extensions.DependencyInjection` 生命周期映射表

为保证多线程并发安全并杜绝捕获过期作用域（Captive Dependency），所有服务严格按下表生命周期注册：

| 服务契约 / 组件 | DI 生命周期 | 注册方式与并发隔离说明 |
| :--- | :--- | :--- |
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
| `IDbContextFactory<SynchronizerDbContext>` | `Singleton` (Factory) | 供后台编排器及 `Parallel.ForEachAsync` 各并行表分支按需创建独立短生命周期 `SynchronizerDbContext`（连接串读取 `ConnectionStrings:SynchronizerMetadata` 或 `Synchronizer:SqliteConnectionString`） |
| `SynchronizerDbContext` | `Scoped` | 供单次 HTTP OpenAPI 请求作用域直接注入使用 |
| `NativeSyncJobOrchestrator` (`ISyncJobOrchestrator`) + `SyncSchedulerHostedService` | `Singleton` + `HostedService` | 持有任务队列 `Channel` 与活跃运行 `CancellationTokenSource` 字典，内部访问数据库一律通过 `IDbContextFactory` 或 `IServiceScopeFactory` |
