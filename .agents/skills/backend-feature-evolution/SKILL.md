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

### Step 3: 演进五引擎元数据库持久化、热切换与原生编排器 (`src/EtlKit.Synchronizer.Infrastructure`)
1. **五引擎关系型元数据库 9 表演化与免重启热切换 (`SynchronizerDbContext` + `DynamicSynchronizerDbContextFactory`)**：
   - 元数据库原生支持 **SQLite / PostgreSQL / MySQL / SQL Server / Oracle**（EF Core 9 驱动包全量锁定 `9.*`：`Sqlite`/`SqlServer`/`Npgsql.EntityFrameworkCore.PostgreSQL`/`Pomelo.EntityFrameworkCore.MySql`/`Oracle.EntityFrameworkCore`，Pomelo 显式使用 `new MySqlServerVersion(new Version(8, 0, 36))` 避免启动期 `AutoDetect` 强连库）。
   - 6 张同步元数据表（`EnvironmentProfiles`、`DataSourceProfiles`（含 `OwnerUserId`/`ShareScope`）、`SyncJobs`（含 `OwnerUserId`）、`SyncTableTasks`、`SyncRuns`、`SyncTableRunLogs`）+ 2 张原生认证会话表（`UserAccounts`、`AuthSessions`）+ 1 张作业显式共享授权表（`SyncJobGrants`，复合主键 `(SyncJobId, UserId)` + 双 `CASCADE` 外键）；新增嵌套配置属性优先归入既有 JSON 值转换列（`OptionsJson`、`ColumnMappingsJson`、`VariablesJson`）。
   - **跨五库模型兼容铁律**：Oracle `VARCHAR2` 上限为 `4000` 字节，任何长文本/SQL/JSON 列（如 `SourceQuerySql`、`VariablesJson`、`OptionsJson`、`DiagnosticExcerpt`）严禁配置 `HasMaxLength(> 4000)`，应保持无上限由五库自然映射为 `TEXT`/`nvarchar(max)`/`longtext`/`NCLOB` 并由 `ApiInputValidator` 校验业务长度；外键级联路径须确保 SQL Server 无 `multiple cascade paths` 冲突。
   - **动态热切换工厂与加密引导文件 (`MetadataBootstrapStore` + `DynamicSynchronizerDbContextFactory`)**：`MetadataConnectionStringBuilder` 禁止裸连接串、统一按官方强类型 `*ConnectionStringBuilder` 构造并拦截路径穿越与高危键；`MetadataBootstrapStore` 采用 `.tmp` + `File.Move(overwrite: true)` 原子读写加密 `bootstrap.json`（并行测试显式指定临时 `SqliteConnectionString` 时自动同目录隔离、`:memory:` 不落盘）；`DynamicSynchronizerDbContextFactory` 以 `lock` + `volatile` 持有运行时快照，按 `bootstrap.json` -> 显式配置 -> 默认 SQLite 三级优先级启动，并通过 `SwitchActiveDatabase` 实现免重启热切换（`Scoped SynchronizerDbContext` 委托工厂实时获取最新库）。
   - **列表 JSON 转换器铁律 (`SqliteJsonValueConverters`)**：`List<T>` 必须使用独立的 `SerializeList<T>`（空值输出 `"[]"` 而非 `"{}"`），防止 EF Core 快照比较器反序列化抛 `JsonException`。
   - **多引擎初始化与既有 SQLite 库平滑升级铁律**：`SynchronizerDatabaseInitializer` 同时提供 `InitializeAsync` 与 `InitializeForOptionsAsync`（供热切换向导预热新库建 9 表与注入 `Dev/Test/Prod`）；仅 SQLite 引擎执行 WAL PRAGMA（`journal_mode=WAL; busy_timeout=5000; foreign_keys=ON;`）及 `CREATE TABLE IF NOT EXISTS` / `PRAGMA table_info` 幂等补列升级，自动将未归属历史数据源（默认置 `SharedReadWrite`）与作业认领给首个启用管理员；`CleanupStaleRunsAsync` 崩溃自愈必须加载完整 `TableLogs` 重算父级 `SyncRun` 聚合计数。
2. **并发与 DI 作用域隔离 (`ISyncJobOrchestrator`)**：
   - 后台线程及 `Parallel.ForEachAsync` 并行同步分支内，**每次数据库读写必须通过 `IDbContextFactory<SynchronizerDbContext>.CreateDbContextAsync(ct)` 或 `IServiceScopeFactory.CreateAsyncScope()` 获取独立实例**，严禁跨并发分支共享同一个 `SynchronizerDbContext`。
   - **锁与 CTS 生命周期铁律**：`_activeJobRuns` 移除一律使用 `TryRemove(new KeyValuePair<Guid, Guid>(syncJobId, runId))` 原子比对移除；`CancellationTokenSource` 由 `ProcessQueuedRunAsync.finally` 单一路径释放（`CancelRunAsync` 仅发 `CancelAsync()`），`SyncSchedulerHostedService.ConsumeRunQueueAsync` 消费循环内必须包裹异常隔离；`TriggerJobAsync` 入队失败/取消须以 `CancellationToken.None` 补偿终态化已落库 `SyncRun`。
   - **心跳与过滤谓词/自定义 SQL 安全**：进度心跳采用无锁 `TableHeartbeatCoordinator` 并在终态落库前 `StopAndDrainAsync()`，严禁对局部 `SemaphoreSlim` 做 fire-and-forget；运行期通过 `FilterSqlGuard` 二次校验 `ParameterizedFilterSql`，对 `SyncSourceKind.CustomSql` 任务通过 `CustomQuerySqlGuard` 二次复检只读查询（支持 `POST /api/datasources/{id}/query/schema` 零行探查，且 `SchemaSynchronizer` 对同引擎 `CustomSql` 强制走异构建表）。
   - 分阶段执行严格按 `SyncTableTask.ExecutionStage` 升序分组：前一 Stage 存在失败任务时立即阻断后续依赖 Stage，并准确汇总 `SyncRunStatus`（`Succeeded` / `PartiallyFailed` / `Failed` / `Cancelled`）。
   - 水位线 `LastWatermarkValue` 仅在单表全部批次落盘、序列高水位校准完成且库中 `WatermarkColumn` 未变更时才允许写入提交。
3. **安全与原生认证护栏**：
   - **零重型框架认证**：严禁引入 ASP.NET Identity、IdentityServer 或第三方 JWT 库；统一使用 `Pbkdf2PasswordHasher`（PBKDF2-SHA256、`100,000` 次迭代、16B 盐、32B 摘要、`CryptographicOperations.FixedTimeEquals`）与 `OpaqueBearerTokenHelper`（`AuthSessions.TokenHash` 仅落盘 SHA-256 摘要，绝不存明文 Token）；未配置 `Auth:SeedAdminUsername`/`Auth:SeedAdminPassword` 时严禁硬编码弱默认密码。
   - `ConnectionStringGuard` 严格限制扩展连接参数键长 `<= 128`，超长键禁止 `stackalloc`；
   - `DataProtectionCredentialProtector.Unprotect` 捕获 `CryptographicException` 转为语义化 `CredentialDecryptionException`；
   - `SecretRedactor.Redact` 内置连接串密码、`Basic`/`Bearer` 认证头与 URI 凭据正则兜底擦除。

### Step 4: 演进 `.NET 9` OpenAPI 端点 (`src/EtlKit.Synchronizer.Api`)
1. **默认拒绝、RBAC 策略与统一行级裁决器 (`IResourceAccessGuard`) 铁律**：
   - 全站默认启用 `FallbackPolicy = RequireAuthenticatedUser()` + 自定义 `BearerTokenAuthenticationHandler`（方案名 `"Bearer"`，每请求查库获取最新角色与启用态），401/403 统一输出 RFC 9457 `application/problem+json` 中文 `ProblemDetails`（绝不返回空体或 302）。
   - 全站行级权限统一经无状态单例 `IResourceAccessGuard`（`Api/Security/ResourceAccessGuard.cs`）裁决：
     - **环境**：读收紧为 `RequireOperator`（`Viewer` 返 `403`），写收紧为 `RequireAdmin`（`Operator` 返 `403`）；
     - **数据源与 Schema**：全组收紧为 `RequireOperator`（`Viewer` 返 `403`）；`Operator` 仅见自有及公共共享库，他人私有库统一返 `404` 防 GUID 枚举，公共只读库作目标或 `/schema/apply` 返 `403`，修改/删除/复用他人公共库 `existingDataSourceId` 返 `403`，非 `Admin` 提交 `ShareScope != Private` 或 `TrustedForLocalInfile == true` 返 `403`；
     - **作业、共享与运行记录**：`Viewer` 纯净定向授权（默认空视野，仅只读被 `SyncJobGrants` 显式授权的作业及其运行记录/脱敏日志，`SyncJobSummaryResponse`/`SyncJobDetailResponse` 批量单次投影去重排序的非敏感 `sourceDataSources`/`targetDataSources`（`JobDataSourceRefResponse`），`SyncTableTaskResponse` 内联数据源名称与引擎快照）；`Operate` 替班授权仅允许触发、取消、启停，不可改配/删除/转授且绝不传递原创建者私有数据源引用权；角色降级时按 `min(UserRole, Permission)` 实时封顶；`GET /api/runs/active-count` 严格按当前用户可见作业范围计数；Cron 时区经 `CronScheduleParser.TryResolveTimeZone` 双保险兼容浏览器标准 IANA 时区（如 `Asia/Shanghai`）与 Windows 时区名；
     - **账号控制、双向授权与离职资产过户**：用户响应 `AuthUserResponse` 实时计算 `IsLockedOut`/`LockoutEndUtc`；`POST /api/users/{id}/update` 与快捷启停 `POST /api/users/{id}/status` 强制拦截自停/自降级与末管理员熔断（`409`），停用立即删除 `AuthSessions` 全部活跃会话、重新启用自动清零锁定态，`POST /api/users/{id}/unlock` 支持管理员一键解除防爆破锁定；作业侧 `GET/POST /api/jobs/{id}/grants` & `/delete`（Admin 或作业 Owner，配合 `GET /api/auth/shareable-users` 选人）、用户侧 `GET /api/users/{id}/grants` & `POST /api/users/{id}/grants/sync`（`RequireAdmin`）、单作业/用户全量过户 `POST /api/jobs/{id}/transfer-owner` & `POST /api/users/{id}/transfer-assets`（`RequireAdmin`），删除仍持有数据源或作业的用户返 `409 Conflict`。
   - OpenAPI `DocumentTransformer`/`OperationTransformer` 自动注册 `Bearer` HTTP SecurityScheme 并为非匿名端点附加 SecurityRequirement。
2. **DTO 与领域实体分离**：在 `Api` 层定义明确的 Request / Response DTO（全部附带中文 `/// <summary>` 文档注释），使用显式静态映射方法转换（零 AutoMapper 反射魔法）；可选 JSON 请求体端点直接绑定可空 DTO 参数（如 `TriggerJobRequest? body`、`TestSavedDataSourceRequest? body`），**严禁使用 `HttpRequest.ContentLength > 0` 判断请求体**（兼容 Chunked/HTTP2 并自动生成完整 OpenAPI `requestBody` 与 Schema）。
3. **安全与协议强制检查**：
   - **仅允许 `GET` / `POST` 动词**：受企业防火墙兼容约束，严禁注册 `MapPut`、`MapPatch`、`MapDelete`；更新与删除统一采用 `POST .../{id}/update`、`POST .../{id}/delete`，业务动作采用 `POST .../{id}/{action}`；
   - 请求 DTO 严禁暴露裸 `ConnectionString`；编辑态临时探测（`/datasources/test` 与 `/datasources/databases`）复用 `ExistingDataSourceId` 时必须通过 `EndpointConnectionResolver.ApplyAdHocProfileWithCredentialGateAsync` 校验引擎/主机/端口/用户名/环境一致且未降级 SSL；
   - 响应 DTO 严禁包含 `EncryptedPassword`、`PasswordHash` 或明文密码（数据源统一输出 `hasPassword` 与 `maskedPassword: "******"`，用户响应使用脱敏 `AuthUserResponse`）；
   - **全站 RFC 9457 `ProblemDetails` 覆盖**：开启 `RouteHandlerOptions.ThrowOnBadRequest = true` 与 `app.UseStatusCodePages()`，全局异常中间件将 `BadHttpRequestException`/`JsonException`/`OverflowException` 映射 `400`、`DbUpdateException`（经 `MetadataConnectionStringBuilder.IsConstraintConflict` 兼容识别 SQLite `19`、PG `23505`/`23503`、MySQL `1062`/`1451`/`1452`、SQL Server `2601`/`2627`/`547`、Oracle `ORA-00001`/`ORA-02291`/`ORA-02292`）映射 `409`、`CredentialDecryptionException` 映射 `422`；引导向导端点 `POST /api/auth/setup/test-database` 在系统已初始化后必须立即返回 `409 Conflict` 封堵 SSRF，且异常回显经 `SecretRedactor` 擦除密码；所有枚举输入（含查询参数）须执行 `Enum.IsDefined` 校验，分页偏移量使用 `long` 防止 32 位溢出，列表最新运行查询须在 SQL 侧分组投影标量列；
   - 错误分支统一返回 `Results.Problem(statusCode: ..., title: ..., detail: ...)`（注意必须命名传递 `statusCode:`，切勿将状态码作为第一个位置参数与 `detail:` 混用触发 `CS1744`），并利用 `.Produces<T>()` / `.WithSummary()` 补全 OpenAPI 元数据；`Program.cs` 中的 `AddOperationTransformer` 会自动将标题格式化为 `接口路径 · 中文注释` 并写入 `description`，配合 `/`、`/swagger` 重定向至 `/scalar/v1` 及 `launchSettings.json` 默认 `launchUrl: "scalar/v1"`，确保启动即清晰呈现接口路径与注释。
   - **DI 多构造函数避坑**：若某单例同时保留了生产用 `IHttpClientFactory` 构造与测试用 `HttpClient` 构造，在 `DependencyInjection` 扩展中必须使用显式工厂委托注册（`ServiceProvider` 构造选择不识别 `[ActivatorUtilitiesConstructor]`）。

### Step 5: 补齐自动化测试 (`tests/EtlKit.Synchronizer.Tests`)
1. 为新增模型校验、`${VAR}` 插值、连接串卫士、管道归一化、编排阶段逻辑、认证/RBAC 或 API 端点补充 xUnit 用例（API 契约测试优先使用 `WebApplicationFactory<Program>` + 独立临时 SQLite 库；通过 `IWebHostBuilder.UseSetting(...)` 提前注入独立 SQLite 路径、DataProtection 路径及 `Auth:SeedAdminUsername`/`Auth:SeedAdminPassword`，再调用真实 `POST /api/auth/login` 获取 Bearer Token 运行，**严禁在测试中关闭鉴权**；释放时调用 `SqliteConnection.ClearAllPools()` 清理临时目录）。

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

## HTTP/REST API 源端同步演进约定
- `DbEngine.HttpApi` 仅支持作为源端（`SyncSourceKind.HttpApi`），在 `SyncTableTasks` 通过 `SourceApiConfigJson`（无界文本，兼容 Oracle `NCLOB`）持久化，并在 `SynchronizerDatabaseInitializer` 中通过 `PRAGMA table_info` 幂等补列。
- 所有 URL/Header/Body 占位符与函数求值必须统一走 `ApiExpressionEvaluator`（零反射白名单），严禁引入动态脚本编译；所有外发 URL 与 Header 必须经 `HttpApiUrlGuard` 校验防 SSRF 与 CRLF 注入。
- 探查接口 `POST /api/datasources/{id}/api/schema` 返回推断 `TableSchema` 与展平样本行预览；修改后端 DTO 后，在具备 .NET 9 与 Node 环境时执行 `dotnet test EtlKit.Synchronizer.sln` 与 `web/` 下的 `npm run api:gen`。

## 全局配置导入导出（`/api/transfer`）加密与兼容约定
- `TransferBundle` 格式版本为 `v2`（向后兼容 `v1`）：无密码模式（`TransferSecretMode.Omit`）输出明文 JSON（不含数据源密码，保留用户原 PBKDF2 哈希）；带口令模式（`TransferSecretMode.PassphraseEncrypted`）由 `TransferBundleEnvelopeCodec` 使用导出保护口令经 `PBKDF2-SHA256 + AES-256-GCM` 对整个数据载荷（含数据源密码与用户密码哈希）执行整包二次加密并写入 `EncryptedPayload`，外层清空明文集合、仅保留 `PayloadCounts` 摘要。
- `GlobalTransferService` 预检与单事务导入统一经 `TryResolvePayload` 解封 `v2` 整包密文（同时兼容 `v1` 逐数据源 `ProtectedPasswordEnvelope` 旧包），所有导入作业强制 `IsEnabled = false`。
