---
name: backend-feature-evolution
description: >-
  Guides step-by-step evolution of EtlKit.Synchronizer backend features across
  Core domain models, EtlKit 2.1.0 RowBatch pipeline components, EF Core SQLite
  WAL persistence, native ISyncJobOrchestrator scheduling, and .NET 9 OpenAPI
  endpoints. Use this skill whenever adding or modifying domain contracts, ETL
  pipeline behavior, metadata tables, background job orchestration, or REST API routes.
---

# Backend Feature Evolution Runbook

本技能定义在 `EtlKit.Synchronizer` 四层 `.NET 9` 后端（`Core` -> `Engine` -> `Infrastructure` -> `Api`）中新增或演进功能时的标准流程，确保代码始终保持**人类可读写**、**纯正 `Microsoft DI`** 且与设计文档零漂移。

## 1. 架构前置核对

动手前先确认变更涉及的层级边界（完整规格见 [architecture.md](../../../docs/architecture.md) 与 [openapi-contract.md](../../../docs/openapi-contract.md)）：
- **依赖红线**：严格遵守 `Api -> Infrastructure -> Engine -> Core` 单向依赖。**严禁**引入 `Elsa Workflows`、`Elsa Studio`、MediatR、Autofac、反射扫描注册或动态脚本求值（`EtlKit.DynamicLinq`）。
- **包版本防漂移（SDK 10 兼容规则）**：由于开发环境可能使用 `.NET 10 SDK` 构建 `net9.0` 目标，新增任何 `Microsoft.AspNetCore.*`、`Microsoft.EntityFrameworkCore.*`、`Microsoft.Extensions.*` 包时，**必须显式锁定 `9.*` 版本段**，切勿拉入 `10.0.x` 包导致 TFM 不兼容。

---

## 2. 分层演进标准作业步骤

### Step 1: 演进领域模型与接口契约 (`src/EtlKit.Synchronizer.Core`)
1. 在 `Enums/`、`Models/`、`Abstractions/` 中定义直白清晰的领域类型，**必须为所有类、接口、枚举项、记录、属性与方法提供清晰准确的中文 `/// <summary>` XML 文档注释**（配合 `<GenerateDocumentationFile>true</GenerateDocumentationFile>` 生成中文智能提示与 OpenAPI 文档），并在校验、参数解析等非直觉分支附上简明中文行内注释说明业务不变量。
2. 保持每个模型与接口纯粹、轻量（单文件 `< 300 LOC`），不泄漏具体数据库驱动类型（如 `SqlConnection`）或 EF Core 特性到 `Core` 层。

### Step 2: 演进 `EtlKit 2.1.0` 数据管道 (`src/EtlKit.Synchronizer.Engine`)
1. **单次实例化规则**：`EtlKit` 的 Dataflow 节点（源块、`RowTransformation<RowBatch>`、批次目标块）包含单次运行的完成态与缓冲区，**只能在 `ISyncPipelineRunner.ExecuteTableSyncAsync` 调用栈内局部创建**，绝不可注册为 `Singleton`/`Scoped`。
2. **禁止全局静态状态**：严禁读写 `ControlFlow.DefaultDbConnection` 或 `Settings.LogInstance`。
3. **有界内存保护与中文注释**：任何新增转换步骤必须维持 `RowBatch` 批处理形态（避免退化为逐行 `ExpandoObject`），向下游透传 `CancellationToken`，并为所有公开/内部类型补齐中文 `/// <summary>` 文档注释，在类型归一化边界、精度裁剪、水位线推进等复杂逻辑处编写解释“为什么（Why）”的中文行内注释。
4. 若涉及具体数据库读写或 DDL 行为变更，同时激活并遵循 `db-adapter-playbook` 技能。

### Step 3: 演进 SQLite WAL 持久化与原生编排器 (`src/EtlKit.Synchronizer.Infrastructure`)
1. **SQLite WAL 6 表演化 (`SynchronizerDbContext`)**：
   - 新增嵌套配置属性（如 `DriverProfileOptions` 或任务策略字段）优先归入既有 JSON 值转换列（`OptionsJson`、`ColumnMappingsJson`、`VariablesJson`），保持 6 张核心表结构精简清晰。
   - **列表 JSON 转换器铁律 (`SqliteJsonValueConverters`)**：`List<T>` 必须使用独立的 `SerializeList<T>`（空值输出 `"[]"` 而非 `"{}"`），防止 EF Core 快照比较器反序列化抛 `JsonException`。
   - 若确需新增列或索引，同步更新 `SynchronizerDbContext.OnModelCreating` 与数据库初始化迁移逻辑，确保 `PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;` 始终生效；`CleanupStaleRunsAsync` 崩溃自愈必须加载完整 `TableLogs` 重算父级 `SyncRun` 聚合计数。
2. **并发与 DI 作用域隔离 (`ISyncJobOrchestrator`)**：
   - 后台线程及 `Parallel.ForEachAsync` 并行同步分支内，**每次数据库读写必须通过 `IDbContextFactory<SynchronizerDbContext>.CreateDbContextAsync(ct)` 或 `IServiceScopeFactory.CreateAsyncScope()` 获取独立实例**，严禁跨并发分支共享同一个 `SynchronizerDbContext`。
   - **锁与 CTS 生命周期铁律**：`_activeJobRuns` 移除一律使用 `TryRemove(new KeyValuePair<Guid, Guid>(syncJobId, runId))` 原子比对移除；`CancellationTokenSource` 由 `ProcessQueuedRunAsync.finally` 单一路径释放（`CancelRunAsync` 仅发 `CancelAsync()`），`SyncSchedulerHostedService.ConsumeRunQueueAsync` 消费循环内必须包裹异常隔离；`TriggerJobAsync` 入队失败/取消须以 `CancellationToken.None` 补偿终态化已落库 `SyncRun`。
   - **心跳与过滤谓词安全**：进度心跳采用无锁 `TableHeartbeatCoordinator` 并在终态落库前 `StopAndDrainAsync()`，严禁对局部 `SemaphoreSlim` 做 fire-and-forget；运行期通过 `FilterSqlGuard` 二次校验 `ParameterizedFilterSql`。
   - 分阶段执行严格按 `SyncTableTask.ExecutionStage` 升序分组：前一 Stage 存在失败任务时立即阻断后续依赖 Stage，并准确汇总 `SyncRunStatus`（`Succeeded` / `PartiallyFailed` / `Failed` / `Cancelled`）。
   - 水位线 `LastWatermarkValue` 仅在单表全部批次落盘、序列高水位校准完成且库中 `WatermarkColumn` 未变更时才允许写入提交。
3. **安全组件护栏**：
   - `ConnectionStringGuard` 严格限制扩展连接参数键长 `<= 128`，超长键禁止 `stackalloc`；
   - `DataProtectionCredentialProtector.Unprotect` 捕获 `CryptographicException` 转为语义化 `CredentialDecryptionException`；
   - `SecretRedactor.Redact` 内置连接串密码、`Basic`/`Bearer` 认证头与 URI 凭据正则兜底擦除。

### Step 4: 演进 `.NET 9` OpenAPI 端点 (`src/EtlKit.Synchronizer.Api`)
1. **DTO 与领域实体分离**：在 `Api` 层定义明确的 Request / Response DTO（全部附带中文 `/// <summary>` 文档注释），使用显式静态映射方法转换（零 AutoMapper 反射魔法）；可选 JSON 请求体端点直接绑定可空 DTO 参数（如 `TriggerJobRequest? body`、`TestSavedDataSourceRequest? body`），**严禁使用 `HttpRequest.ContentLength > 0` 判断请求体**（兼容 Chunked/HTTP2 并自动生成完整 OpenAPI `requestBody` 与 Schema）。
2. **安全与协议强制检查**：
   - **仅允许 `GET` / `POST` 动词**：受企业防火墙兼容约束，严禁注册 `MapPut`、`MapPatch`、`MapDelete`；更新与删除统一采用 `POST .../{id}/update`、`POST .../{id}/delete`，业务动作采用 `POST .../{id}/{action}`；
   - 请求 DTO 严禁暴露裸 `ConnectionString`；编辑态临时探测（`/datasources/test` 与 `/datasources/databases`）复用 `ExistingDataSourceId` 时必须通过 `EndpointConnectionResolver.ApplyAdHocProfileWithCredentialGateAsync` 校验引擎/主机/端口/用户名/环境一致且未降级 SSL；
   - 响应 DTO 严禁包含 `EncryptedPassword` 或明文密码（统一输出 `hasPassword` 与 `maskedPassword: "******"`）；
   - **全站 RFC 9457 `ProblemDetails` 覆盖**：开启 `RouteHandlerOptions.ThrowOnBadRequest = true` 与 `app.UseStatusCodePages()`，全局异常中间件将 `BadHttpRequestException`/`JsonException`/`OverflowException` 映射 `400`、`DbUpdateException`（SQLite 19 约束冲突）映射 `409`、`CredentialDecryptionException` 映射 `422`；所有枚举输入（含查询参数）须执行 `Enum.IsDefined` 校验，分页偏移量使用 `long` 防止 32 位溢出，列表最新运行查询须在 SQL 侧分组投影标量列；
   - 错误分支统一返回 `Results.Problem(statusCode: ..., title: ..., detail: ...)`（注意必须命名传递 `statusCode:`，切勿将状态码作为第一个位置参数与 `detail:` 混用触发 `CS1744`），并利用 `.Produces<T>()` / `.WithSummary()` 补全 OpenAPI 元数据；`Program.cs` 中的 `AddOperationTransformer` 会自动将标题格式化为 `接口路径 · 中文注释` 并写入 `description`，配合 `/`、`/swagger` 重定向至 `/scalar/v1` 及 `launchSettings.json` 默认 `launchUrl: "scalar/v1"`，确保启动即清晰呈现接口路径与注释。
   - **DI 多构造函数避坑**：若某单例同时保留了生产用 `IHttpClientFactory` 构造与测试用 `HttpClient` 构造，在 `DependencyInjection` 扩展中必须使用显式工厂委托注册（`ServiceProvider` 构造选择不识别 `[ActivatorUtilitiesConstructor]`）。

### Step 5: 补齐自动化测试 (`tests/EtlKit.Synchronizer.Tests`)
1. 为新增模型校验、`${VAR}` 插值、连接串卫士、管道归一化、编排阶段逻辑或 API 端点补充 xUnit 用例（API 契约测试优先使用 `WebApplicationFactory<Program>` + 独立临时 SQLite 库；注意在 Minimal Hosting 下应通过 `IWebHostBuilder.UseSetting("Synchronizer:SqliteConnectionString", ...)` 与 `UseSetting("Synchronizer:DataProtectionKeysPath", ...)` 注入配置，确保在 `Program.cs` 调用 `AddSynchronizerInfrastructure` 之前生效，并在释放时调用 `SqliteConnection.ClearAllPools()` 清理临时目录）。

---

## 3. 验证指令

每次变更完成后执行：
```powershell
dotnet build EtlKit.Synchronizer.sln
dotnet test EtlKit.Synchronizer.sln --no-build
```
若调整了 API 路由或 DTO，可启动 `Api` 项目访问 `/openapi/v1.json` 确认生成的 JSON Schema 无类型缺失或循环引用。

---

## 4. 活体技能与文档同步自更新步骤 (Mandatory Lockstep Update Step)

> **铁律**：每次后端演进必须在同一次变更中同步刷新文档与技能！

在宣布任务完成前，逐项检查并同步更新：
1. 若修改了分层组件、SQLite 表字段、DI 生命周期或编排流程 -> 更新 [architecture.md](../../../docs/architecture.md) 及本文件 `SKILL.md`；
2. 若新增或修改了任何 OpenAPI 路由、查询参数、请求/响应 DTO 或错误码 -> 同步更新 [openapi-contract.md](../../../docs/openapi-contract.md) 与前端蓝图技能 [vue3-frontend-blueprint](../vue3-frontend-blueprint/SKILL.md)。
