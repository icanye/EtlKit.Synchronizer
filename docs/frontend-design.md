# Phase 2 前端控制台最终设计规格书 (Final Frontend Design Specification)

本文档为 `EtlKit.Synchronizer` Phase 2 独立前端控制台（`web/`）的**最终定稿设计规格**，严格遵循四维治理标准：**前端设计统一性、后端 53 入口（51 个 OpenAPI 端点）100% 适配性、项目文档/技能协调性、端到端数据流向直观性**。

> [!NOTE]
> **Phase 2 实施状态：已完成并验收通过**。`web/` 目录已严格按本文档完成业务控制台与原生 Bearer 身份认证 / 三角色 RBAC / 行级数据权限与作业授权落地，并通过 `npm run type-check`、`npm run build`、Headless Chrome 全栈 E2E（116/116）及后端 `dotnet test`（152/152）全量回归验证。

---

## 1. 已确认架构决策与后端强约束

| 决策项 | 最终方案 | 说明 |
| :--- | :--- | :--- |
| **基础框架** | `Vue 3.5+` (`<script setup lang="ts">`) + `TypeScript 5+` + `Vite 6+` + `Vue Router 4` + `Pinia` | 轻量扁平架构，严格模式 `strict: true` |
| **契约客户端** | `openapi-typescript` + `openapi-fetch` | 从 `http://localhost:54921/openapi/v1.json` 自动生成 `src/api/schema.d.ts`，禁止手写重复 DTO |
| **UI 组件库 (D1)** | **`Naive UI`** | 原生 TypeScript，`NDataTable` / `NDrawer` / `NModal` / `NCode` / `NLog` 与原生 Light/Dark 令牌完美契合 |
| **默认主题 (D2)** | **浅色默认 + 顶栏一键暗黑切换** | 1px 清晰网格线，技术数值统一 `JetBrains Mono` + `tabular-nums` |
| **原型流程 (D3)** | **Google Stitch MCP 6 屏终稿确认后再编码** | 完整覆盖所有唯一页面与浮层模式，零冗余 |
| **轻量化边界 (D4)** | **纯轻量纯中文 + 原生 Bearer 认证与三角色 RBAC** | 无 ECharts、无重型 Cron 插件、无自由连线画布；内置首次部署管理员引导、Bearer 令牌鉴权与 `Admin` / `Operator` / `Viewer` 权限管控 |

### 后端强约束（客户端层硬性落地）
1. **HTTP 动词铁律（仅限 `GET` / `POST`）**：`src/api/client.ts` 中间件断言拒绝非 `GET`/`POST` 方法，更新、删除、启停、解锁、取消、重置密码统一调用 `/update`、`/delete`、`/enabled`、`/status`、`/unlock`、`/cancel`、`/reset-password`（与后端 `FrontendCors` 策略 `GET, POST, OPTIONS` 一致）。
2. **Bearer 身份认证与 401 去重拦截**：`src/api/client.ts` 的 `authMiddleware` 自动附加 `Authorization: Bearer <token>`（`localStorage` key `etlkit.auth.token`）；遇到非 `/api/auth/login`、`/api/auth/setup`、`/api/auth/change-password`、`/api/auth/logout` 的 `401` 响应时，去重清空本地会话与业务 Store 缓存、停止健康轮询并重定向至 `/login?redirect=<当前路径>`，仅弹出单次过期提示。
3. **开发代理与端口对齐**：依据 `launchSettings.json`（`https://localhost:54920;http://localhost:54921`），`vite.config.ts` 将 `/api`、`/openapi`、`/scalar`、`/health` 代理至 `process.env.VITE_API_TARGET ?? 'http://localhost:54921'`；`npm run api:gen` 默认指向 `http://localhost:54921/openapi/v1.json`。
4. **空值省略兼容 (`JsonIgnoreCondition.WhenWritingNull`)**：后端响应 JSON 会省略所有 `null` 属性，前端统一按 `undefined` 安全读取（使用 `?.` 与 `??`）。
5. **RFC 9457 `ProblemDetails` 统一错误拦截**：解析 `{ type?, title?, status?, detail? }`，按 `400`（参数/校验/缺 `${VAR}`）、`401`（凭据错误或会话过期）、`403`（权限不足）、`404`（资源不存在）、`409`（重名/被引用/同作业运行中/破坏性 DDL 阻断/保护最后管理员）、`429`（登录频控锁定）、`502`/`504`（数据库连通或超时，已脱敏）、`500`（简洁错误摘要）分层提示，严禁展示原始堆栈。

---

## 2. 端到端数据流向与页面跳转地图

前端以**“自底向上配置、自顶向下监控、双向无死角跳转”**组织完整 `5 × 5` 同步生命周期：

```mermaid
flowchart LR
    Env["1. 环境配置\n/environments\n定义 Dev/Test/Prod 与 ${VAR}"] --> Ds["2. 数据源管理\n/datasources\n5 库结构化配置 + ${VAR} 插值 + 测通"]
    Ds --> Jobs["3. 同步作业列表 (默认首页)\n/jobs\nCron / 启停 / 立即触发 / 最近状态"]
    Jobs -->|"新建 / 编辑"| JobEdit["4. 多阶段作业编排\n/jobs/:id/edit\nStage 1 -> Stage 2 顺序执行"]
    JobEdit -->|"配置单表"| TaskDrawer["5. 单表与列映射抽屉\nTaskConfigDrawer\n元数据探查 / 无主键防呆 / 列映射"]
    JobEdit -->|"预览目标 DDL"| SchemaModal["6. 表结构计划弹窗\nSchemaPlanModal\n同构/异构 DDL / 409 破坏性熔断"]
    Jobs -->|"立即触发 (202)\n或点最近状态"| RunDetail["8. 运行详情与实时监控\n/runs/:runId\n2s 轮询 / 序列校准 / 取消运行"]
    Jobs -->|"历史记录"| RunsList["7. 运行历史列表\n/runs?jobId=\n分页筛选 / 快捷取消"]
    RunsList -->|"查看详情"| RunDetail
    RunDetail -->|"点击作业名回跳"| JobEdit
    RunDetail -->|"点击失败表诊断"| DiagDrawer["9. 8 KB 诊断日志抽屉\nDiagnosticDrawer\nerrorSummary + diagnosticExcerpt"]
```

### 页面跳转与路由表 (`src/router/index.ts`)

| 路由路径 | 页面组件 | 上游入口 | 下游跳转 / 浮层 |
| :--- | :--- | :--- | :--- |
| `/login` | `LoginView.vue` | 未认证拦截重定向 / 退出登录（`public`, `standalone`，不挂载 `AppShell`） | 首次部署管理员初始化或登录后跳转 `redirect` 或 `/jobs` |
| `/` | 重定向至 `/jobs` | 默认进入控制台 | — |
| `/jobs` | `JobsListView.vue` | 侧边栏 `同步作业` | `+ 新建`（需写权限）→ `/jobs/new`；`编辑/查看` → `/jobs/:id/edit`；`共享`（`Admin`/`Owner`）→ `JobShareModal`；`触发(202)` / 点击 `lastRunStatus` → `/runs/:runId`；`历史` → `/runs?jobId=:id` |
| `/jobs/new` | `JobEditorView.vue` | `/jobs` 新建按钮（`requiresWrite`，`Viewer` 拦截回 `/jobs`） | `TaskConfigDrawer`、`SchemaPlanModal`；保存成功 → `/jobs/:id/edit` |
| `/jobs/:id/edit` | `JobEditorView.vue` | `/jobs` 编辑/查看、`/runs/:runId` 作业名链接 | `TaskConfigDrawer`（按 `effectiveAccess` 切换编辑/只读快照，非编辑态隐藏 `DDL 预览`）、`SchemaPlanModal`、`JobShareModal`、`立即触发` → `/runs/:runId` |
| `/runs` | `RunsMonitorView.vue` | 侧边栏 `运行监控`、`/jobs` 历史按钮、顶栏健康点 | 点击行 / `详情` → `/runs/:runId`（按父作业 `effectiveAccess` 仅 `Operate`/`Owner`/`Admin` 展示取消按钮） |
| `/runs/:runId` | `RunDetailView.vue` | `/runs` 列表、`/jobs` 触发或最近状态 | `DiagnosticDrawer`（表级或运行级）；点击作业名 → `/jobs/:syncJobId/edit`（仅 `Operate`/`Owner`/`Admin` 展示取消运行按钮） |
| `/datasources` | `DataSourcesView.vue` | 侧边栏 `数据源`（`requiresOperator`，`Viewer` 拦截回 `/jobs`） | 作用域筛选胶囊（`全部`/`我的`/`公共`）、`DataSourceFormDrawer`（按 `effectiveAccess` 控制编辑/删除，仅 `Admin` 配置 `shareScope` 与 MySQL `trustedForLocalInfile`） |
| `/environments` | `EnvironmentsView.vue` | 侧边栏 `环境配置`（`requiresOperator`，`Viewer` 拦截回 `/jobs`） | 左主右从内联编辑（仅 `Admin` 可写，`Operator` 只读查看并复制 `${VAR}`） |
| `/users` | `UsersView.vue` | 侧边栏 `用户管理`（`requiresAdmin`，仅 `Admin` 可见与访问） | 角色/状态筛选、行内启停开关（停用二次确认）与登录锁定一键解锁、新建/编辑/重置密码、`UserGrantsModal`（`960px` 多维筛选表格批量授权作业）、`TransferAssetsModal`（Admin/Operator 离职资产一键过户）与删除确认 |

---

## 3. 统一视觉与交互契约 (Unified Design & Interaction Contract)

所有 6 个页面与 4 类浮层必须严格执行以下统一规则，消除任何跨页漂移：

### 3.1 全局唯一壳层 (`AppRoot.vue` + `AppShell.vue`)
- **未认证零泄漏隔离 (`AppRoot.vue`)**：当 `route.meta.standalone === true`（如 `/login`）时直接渲染 `<RouterView />`；未完成会话验证前仅渲染轻量居中加载态，绝不提前挂载 `AppShell`，彻底杜绝未登录状态下侧边栏闪烁与业务 API（`/health`、`/api/environments`、`/api/datasources`）偷跑请求。
- **左侧固定导航栏 (`200px`)**：
  - 顶部标识：无衬线加粗 `EtlKit.Synchronizer`（**禁止衬线字体、禁止版本号徽章**）；
  - **按角色精准裁剪（拒绝空壳菜单与首屏 403）**：
    - `Viewer` 纯净视图仅展示 **2 项**：`同步作业` (`/jobs`)、`运行监控` (`/runs`，蓝点由鉴权后的 `GET /api/runs/active-count` 按当前用户可见作业范围驱动)；
    - `Operator` 展示 **4 项**：`同步作业`、`运行监控`、`数据源` (`/datasources`)、`环境配置` (`/environments`)；
    - `Admin` 展示 **5 项**：额外开放 `用户管理` (`/users`)。
  - `AppShell.vue` `onMounted` 仅当 `authStore.canWrite`（`Admin`/`Operator`）时预拉 `envStore.ensureLoaded()` 与 `dataSourceStore.ensureLoaded()`，确保 `Viewer` 首屏零 403；
  - **底部完全留空**（禁止版本文案）。
- **顶部栏 (`48px`)**：
  - 左侧：当前页标题或两级面包屑（如 `环境配置`、`同步作业 / 订单中心 SQLServer → Doris`、`运行监控 / 运行详情 #a84f2c19`）；
  - 右侧控件：
    1. 全局环境选择器（来自 `GET /api/environments`，仅 `Admin`/`Operator` 展示，`Viewer` 隐藏）；
    2. 后端健康状态点（来自 `GET /health` 判断在线 + 已认证时调用 `GET /api/runs/active-count` 精准展示当前用户可见活跃运行数，点击跳转 `/runs?status=Running`）；
    3. `API 文档` 外链按钮（新标签页打开 `/scalar/v1`，仅 `Admin`/`Operator` 展示，`Viewer` 隐藏）；
    4. 浅色 / 暗黑主题切换图标按钮；
    5. 紧凑当前用户菜单（显示名/用户名 + 角色标签 `管理员`/`运维`/`只读`），下拉提供“修改密码”与“退出登录”；若 `authStore.mustChangePassword === true`，自动弹出不可关闭的 `ChangePasswordModal.vue` 强制改密。

### 3.2 色彩、徽章与文案统一规范
- **基础色（浅色默认 / 暗黑可选）**：画布 `#F6F8FA` / `#0D1117`、面板 `#FFFFFF` / `#161B22`、表头 `#F0F3F6` / `#1F2630`、边框 `#E2E8F0` / `#30363D`、主色 `#0F62FE` / `#4589FF`、主/次文字 `#0F172A` & `#475569` / `#E6EDF3` & `#8B949E`、SQL 与日志深底 `#0F172A` / `#090D13`。
- **5 数据库引擎徽章 (`EngineBadge.vue`)**：
  - `SqlServer`：`SQL Server` (`#B91C1C` / `#FEF2F2`，默认端口 `1433`，默认 Schema `dbo`)
  - `MySql`：`MySQL` (`#0369A1` / `#F0F9FF`，默认端口 `3306`，默认 Schema `databaseName`)
  - `Doris`：`Apache Doris` (`#0F766E` / `#F0FDFA`，默认端口 `9030`，HTTP `8030`/`8040`，默认 Schema `databaseName`)
  - `Oracle`：`Oracle` (`#C2410C` / `#FFF7ED`，默认端口 `1521`，默认 Schema `UPPER(username)`)
  - `Postgres`：`PostgreSQL` (`#3730A3` / `#EEF2FF`，默认端口 `5432`，默认 Schema `public`)
- **同步模式统一中文标签 (`SyncMode`)**：全站统一且不可混用英文缩写——`FullOverwrite` → **`全量覆盖`**、`IncrementalAppend` → **`增量追加`**、`IncrementalUpsert` → **`增量合并`**。
- **6 运行状态语义徽章 (`RunStatusBadge.vue`)**：
  - 活跃态：`Queued`（`排队中` 灰）、`Running`（`运行中` 蓝 + 脉冲点）；
  - 终态：`Succeeded`（`已成功` 绿）、`PartiallyFailed`（`部分失败` 琥珀）、`Failed`（`已失败` 红）、`Cancelled`（`已取消` 浅灰）。
- **浮层遮罩与表格防裁切规范**：
  - 所有抽屉（`DataSourceFormDrawer` `560px`、`TaskConfigDrawer` `680px`、`DiagnosticDrawer` `480px`）与弹窗（`SchemaPlanModal` `840px`）必须使用 `Naive UI` **全视口均匀半透明遮罩**（覆盖侧边栏、顶栏与主内容区），**严禁挤压或推窄底层表格列宽导致文字竖排或按钮裁切**。
- **空态与文案极简规则**：
  - 禁止冗余长段说明横幅与副标题堆砌；仅在高风险防呆点（MySQL `trustedForLocalInfile`、无主键锁定全量、破坏性 DDL 阻断、删除引用冲突）就地给出 1 句精准中文提示；
  - 表格无数据时统一展示简洁空态 + 主创建动作按钮。

---

## 4. 后端 53 入口（51 OpenAPI 端点）1:1 覆盖矩阵 (Zero Orphan Endpoints)

全站 53 个后端入口（含 51 个 OpenAPI 端点、`/openapi/v1.json` 与 `/scalar/v1` 文档台）均已精确绑定至对应前端视图/模块，100% 仅使用 `GET` / `POST`：

| 域 | 方法 | 路由 | 参数 / 载荷 | 前端归属与用途 |
| :--- | :--- | :--- | :--- | :--- |
| 平台 (3) | `GET` | `/health` | — | `useHealthStore`（`15s` 轮询，驱动顶栏在线点与侧边栏 `activeRuns` 蓝点） |
| | `GET` | `/openapi/v1.json` | — | 构建期 `npm run api:gen` 生成 `src/api/schema.d.ts` |
| | `GET` | `/scalar/v1` | — | 顶栏 `API 文档` 外链入口 |
| 环境 (5) | `GET` | `/api/environments` | — | `useEnvironmentStore` 初始化、顶栏切换器、`/environments` 左侧列表 |
| | `GET` | `/api/environments/{key}` | path `key` | `/environments` 选中刷新详情与深度校验 |
| | `POST` | `/api/environments` | `UpsertEnvironmentRequest` | `/environments` 新建环境（`201`，重名 `409`） |
| | `POST` | `/api/environments/{key}/update` | `UpsertEnvironmentRequest` | `/environments` 保存已有环境（编辑态锁定 `key` 只读以防误 Upsert 新环境） |
| | `POST` | `/api/environments/{key}/delete` | — | `/environments` 删除环境（`204`，被数据源/作业引用时提示 `409`） |
| 数据源 (11) | `GET` | `/api/datasources` | `?engine=` | `useDataSourceStore` 与 `/datasources` 引擎筛选列表 |
| | `GET` | `/api/datasources/{id}` | path `id` | `DataSourceFormDrawer` 打开编辑态时拉取最新详情（避免过期缓存） |
| | `POST` | `/api/datasources` | `UpsertDataSourceRequest` | `DataSourceFormDrawer` 新建数据源（`201`，重名 `409`） |
| | `POST` | `/api/datasources/{id}/update` | `UpsertDataSourceRequest` | `DataSourceFormDrawer` 更新数据源（未改密码传 `password: null`） |
| | `POST` | `/api/datasources/{id}/delete` | — | `/datasources` 删除数据源（`204`，被表任务引用时提示 `409`） |
| | `POST` | `/api/datasources/test` | `TestAdHocDataSourceRequest` | `DataSourceFormDrawer` 保存前临时测通（编辑态留空密码附带 `existingDataSourceId` 复用原密文；处理 `200` `isSuccess:false` 及 `400/404/502/504`） |
| | `POST` | `/api/datasources/databases` | `DiscoverDatabasesRequest` | `DataSourceFormDrawer` 检索服务端可见数据库名下拉列表（编辑态留空密码附带 `existingDataSourceId` 同源门控复用密文） |
| | `POST` | `/api/datasources/{id}/test` | `?environmentKey=` 或可选 `requestBody` | `/datasources` 列表行按选定环境一键测通并展示 `capabilities` |
| | `GET` | `/api/datasources/{id}/tables` | `?schema=&environmentKey=` | `TaskConfigDrawer` 源表/目标表级联下拉列表（含 `estimatedRowCount`） |
| | `GET` | `/api/datasources/{id}/tables/{tableName}/schema` | `?schema=&environmentKey=` | `TaskConfigDrawer` 探查列、主键、自增列、`isIdentityAlways` 与 `currentMaxAutoIncrementValue` |
| | `POST` | `/api/datasources/{id}/query/schema` | `InspectQuerySchemaRequest` | `TaskConfigDrawer` 自定义只读 SQL 查询点击「解析查询列」探查输出列定义与规范类型 |
| 表结构 (2) | `POST` | `/api/schema/plan` | `SchemaPlanRequest`（含 `sourceKind`/`sourceQuerySql`） | `SchemaPlanModal` 预览数据表或自定义 SQL 同构/异构 DDL、`safeActions`、`blockingDiffs`、`effectiveTargetSchema` 与 `warnings` |
| | `POST` | `/api/schema/apply` | `SchemaApplyRequest`（含 `sourceKind`/`sourceQuerySql`） | `SchemaPlanModal` 仅当 `canProceed === true` 且用户勾选确认后执行（`!canProceed` 后端返回 `409`） |
| 作业 (11) | `GET` | `/api/jobs` | — | `JobsListView` 作业列表与 `UserGrantsModal` 授权作业表（含 `effectiveAccess`、`owner*`、`sourceDataSources`、`targetDataSources`、`isRunning`、`nextRunAtUtc`、`lastRunId`、`lastRunStatus`） |
| | `GET` | `/api/jobs/{id}` | path `id` | `JobEditorView` 加载作业全局设置、`effectiveAccess` 与内联数据源快照的 `tasks` |
| | `POST` | `/api/jobs` | `UpsertSyncJobRequest` | `JobEditorView` 新建作业（至少 1 个任务，校验 Cron 与水位线） |
| | `POST` | `/api/jobs/{id}/update` | `UpsertSyncJobRequest` | `JobEditorView` 更新作业（强回传已有 `task.id` 保留水位线） |
| | `POST` | `/api/jobs/{id}/enabled` | `SetJobEnabledRequest` | `JobsListView` / `JobEditorView` 行内/顶栏开关快捷启停定时调度（`Admin`/`Owner`/`Operate`） |
| | `POST` | `/api/jobs/{id}/delete` | — | `JobsListView` 删除作业（`isRunning === true` 时禁用，防 `409`） |
| | `POST` | `/api/jobs/{id}/trigger` | `?environmentKey=` 或可选 `requestBody` | `JobsListView` / `JobEditorView` 立即触发（返回 `202` + `SyncRunSummaryResponse` 直达 `/runs/:id`） |
| | `GET` | `/api/jobs/{id}/grants` | path `id` | `JobShareModal` 查询作业已授权成员清单（`Admin`/`Owner`） |
| | `POST` | `/api/jobs/{id}/grants` | `UpsertSyncJobGrantRequest` | `JobShareModal` 新增或更新成员共享权限（`Viewer` 自动锁定 `ReadOnly`） |
| | `POST` | `/api/jobs/{id}/grants/{userId}/delete` | path `id`, `userId` | `JobShareModal` 移除成员共享权限（`204`） |
| | `POST` | `/api/jobs/{id}/transfer-owner` | `TransferOwnerRequest` | `JobShareModal`（仅 `Admin`）将作业负责人过户给目标 `Admin`/`Operator` |
| 运行 (4) | `GET` | `/api/runs` | `?jobId=&status=&page=&pageSize=` | `RunsMonitorView` 分页查询当前可见作业的运行历史（`PagedRunsResponse`） |
| | `GET` | `/api/runs/active-count` | — | `useHealthStore` 已认证时按用户可见作业范围拉取精确活跃运行数，驱动侧边栏与顶栏蓝点 |
| | `GET` | `/api/runs/{runId}` | path `runId` | `RunDetailView` 详情与活跃态 `2s` 串行轮询（含运行级与表级日志） |
| | `POST` | `/api/runs/{runId}/cancel` | — | `RunsMonitorView` / `RunDetailView` 活跃态取消运行（仅 `Operate`/`Owner`/`Admin` 展示） |
| 认证 (8) | `GET` | `/api/auth/bootstrap-status` | — | `useAuthStore.ensureSessionChecked()` 首次启动探测初始化状态、当前平台元数据库类型与支持清单 |
| | `POST` | `/api/auth/setup/test-database` | `MetadataDatabaseSetupRequest` | `MetadataDbSetupStep` 首次安装向导 Step 1 测试 5 种平台元数据库连通性、版本延迟与空库状态（`hasExistingUsers`） |
| | `POST` | `/api/auth/setup` | `SetupInitialAdminRequest`（含可选 `database`） | `LoginView` 首次安装向导 Step 2 提交元数据库配置并创建首个 `Admin` 账号，免重启热切换生效并签发 Token（`201`） |
| | `POST` | `/api/auth/login` | `AuthLoginRequest` | `LoginView` 账号密码登录并签发 Bearer Token（处理 `401` / `429`） |
| | `POST` | `/api/auth/logout` | — | `AppShell` 退出登录，吊销后端令牌并清空本地环境/数据源缓存与停止健康轮询 |
| | `GET` | `/api/auth/me` | — | `useAuthStore.ensureSessionChecked()` 校验既有 Token 并恢复当前用户信息与角色 |
| | `POST` | `/api/auth/change-password` | `ChangePasswordRequest` | `ChangePasswordModal` 主动或强制修改密码并轮换 Bearer 令牌 |
| | `GET` | `/api/auth/shareable-users` | — | `JobShareModal` 获取可供共享选择的已启用成员精简名单（无需 `/api/users` 权限） |
| 用户 (10) | `GET` | `/api/users` | — | `UsersView`（仅 `Admin`）加载系统用户列表（含 `isLockedOut`、`lockoutEndUtc`） |
| | `POST` | `/api/users` | `CreateUserRequest` | `UsersView` 新建系统用户并指定 `UserRole` 与 `mustChangePassword`（`201`） |
| | `POST` | `/api/users/{id}/update` | `UpdateUserRequest` | `UsersView` 更新显示名称、角色与启用状态（前端禁改当前自身角色/启用状态） |
| | `POST` | `/api/users/{id}/status` | `SetUserStatusRequest` | `UsersView` 状态列行内 `NSwitch` 快捷启用/停用（停用经 `NPopconfirm` 二次确认并强制下线，禁停用自身） |
| | `POST` | `/api/users/{id}/unlock` | — | `UsersView` 状态列行内一键解除登录频控锁定账号 |
| | `POST` | `/api/users/{id}/reset-password` | `ResetUserPasswordRequest` | `UsersView` 重置目标用户密码并强制吊销旧会话（`204`） |
| | `POST` | `/api/users/{id}/delete` | — | `UsersView` 删除用户（禁删自身，遇 `409` 引导先执行资产过户，`204`） |
| | `GET` | `/api/users/{id}/grants` | path `id` | `UserGrantsModal`（仅 `Admin`）加载目标用户已获授权的同步作业清单 |
| | `POST` | `/api/users/{id}/grants/sync` | `SyncUserGrantsRequest` | `UserGrantsModal`（仅 `Admin`）全量同步目标用户的同步作业授权清单 |
| | `POST` | `/api/users/{id}/transfer-assets` | `TransferAssetsRequest` | `TransferAssetsModal`（仅 `Admin`）将用户名下数据源与作业一键过户给接任者 |

---

## 5. 各模块与组件详细交互规格

### 5.1 环境配置 (`EnvironmentsView.vue` — `/environments`)
- **左主右从布局**：
  - **左侧列表**：顶部 `+ 新建`；逐行展示 `key` 徽章、`name` 及 `defaultBatchSize / maxParallelTables / defaultCommandTimeoutSeconds` 三组等宽数字（后端空库默认预置 `Dev`、`Test`、`Prod`）。
  - **右侧表单**（严格映射 `UpsertEnvironmentRequest` / `EnvironmentResponse`）：
    - `key`（新建校验 `^[A-Za-z0-9_-]{1,64}$`，编辑态只读）、`name`（必填）、`description`（选填）；
    - `defaultBatchSize`（默认 `2000`，`> 0`）、`maxParallelTables`（默认 `4`，`> 0`）、`defaultCommandTimeoutSeconds`（默认 `120`，`> 0`）；
    - `${VAR}` 字典表：严格 **2 列输入**（`变量名` 校验 `^[A-Za-z_][A-Za-z0-9_]*$` | `变量值`）+ 复制 `${KEY}` 图标 + 删除图标；
    - 底部操作：`保存`、`删除`（二次确认，遇 `409` 直接呈现后端引用详情；删除最后一个环境时 `useEnvironmentStore` 自动清空 `currentEnvironmentKey` 与 `localStorage`）；
    - **防竞态保护**：`selectEnvironment` 与 `startCreate` 共享递增 `detailSeq` 与卸载守卫，快速切换环境时丢弃迟到响应，防止跨环境串写配置。

### 5.2 数据源管理 (`DataSourcesView.vue` + `DataSourceFormDrawer.vue` + `DriverOptionsForm.vue`)
- **主列表**：
  - 顶部：引擎筛选标签（`全部` + 5 引擎，默认选中 `全部`）+ 名称搜索 + `+ 新建数据源`；
  - 表格列：`名称`、`引擎 (EngineBadge)`、`连接地址 (host:effectivePort，${VAR} 高亮)`、`数据库 / 默认 Schema`、`环境`、`密码 (hasPassword ? "******" : "未设置")`、`操作 (测通 / 编辑 / 删除)`。
  - 行内 `测通` 支持按当前全局环境或弹窗临时指定 `environmentKey` 调用 `POST /api/datasources/{id}/test`。
- **右侧编辑抽屉 (`DataSourceFormDrawer.vue`, `560px` 全视口遮罩)**：
  - **严禁裸连接串**；编辑态打开时将 `envStore.ensureLoaded()` 纳入 `try/catch` 优雅降级并调用 `GET /api/datasources/{id}` 拉取最新状态（确保异常时解锁 `loadingDetail`）；
  - **基础连接区**：`name`、`engine`（5 选 1，切换时同步默认端口与 Schema 占位提示）、`environmentKey`、`host`、`port`（`0` 表示自动采用引擎默认端口，否则 `1..65535`）、`databaseName`、`defaultSchema`、`username`、`password`；
  - **`${VAR}` 快捷插入 (`VarInsertInput.vue`)**：挂载于 **`host`、`databaseName`、`defaultSchema`、`username`** 及 `KeyValueTable.vue` 的 `extraSafeParameters`/`beHostMap` 值输入框尾部（`{}` 图标），前端同步校验禁止 `; \0 \r \n ' "` 等非法字符（`host` 额外禁空白与 `()=`；Oracle `databaseName` 额外禁 `()=`）；
  - **密码只写交互**：新建时推荐填写（支持无密本地开发库留空）；编辑且 `hasPassword === true` 时输入框留空、placeholder 为 `已加密，留空不修改`，未输入则提交 `password: null`，绝不回填 `"******"`；编辑态留空密码点击“测试连接”时通过 `TestAdHocDataSourceRequest.existingDataSourceId` 透传当前数据源 ID，后端按安全门控校验后复用既有加密凭据；
  - **动态驱动选项 (`DriverOptionsForm.vue`)**：
    - 通用折叠组：`connectTimeoutSeconds`（默认 `15`）、`commandTimeoutSeconds`（空则继承环境）、`batchSizeOverride`、`useSsl`（默认 `false`）、`trustServerCertificate`（默认 `true`）；
    - `Doris` 专属组：`feHttpPort (8030)`、`beHttpPort (8040)`、`streamLoadTimeoutSeconds (600)`、`maxFilterRatio (0.0)`、`probeConnectTimeoutMilliseconds (1500)`、`twoPhaseCommit (false)`，折叠项 `beHostMap`（支持 `${VAR}`，附 1 句说明默认 `1.5s` 自动回退 `feHost`）；隐藏 `trustedForLocalInfile`；
    - `MySql` 安全门控：默认折叠且关闭 `trustedForLocalInfile`；开启时弹出 1 句安全警示（仅可信内网自建实例启用，云 RDS 保持关闭自动走安全多行 `INSERT`）；
    - `extraSafeParameters`（折叠键值表）：按 `engine` 提供后端白名单键联想，输入全局高危黑名单键（如 `Integrated Security`、`Passfile`、`TNS_ADMIN`、`Wallet_Location`、`AllowLoadLocalInfile`、`Server` 等）即时标红拦截；`KeyValueTable.vue` 对 `validateKey` 与 `validateValue` 独立求值并分别标红键/值输入框，阻断含 `;`/控制字符的参数值保存；
  - **测通结果条**：`POST /api/datasources/test` 返回 `200` 时按 `isSuccess` 展示：
    - 成功（绿）：`serverVersion`、`latencyMs` + `capabilities` 标签（Doris：`alive_be_count`、`recommended_replication_num`、`fe_http_port`、`be_http_port`；MySQL：`local_infile`、`max_allowed_packet`、`trusted_for_local_infile`）；
    - 失败（红）：`latencyMs` + 脱敏 `errorMessage`；`400` 安全门控（如留空密码但修改主机/端口/用户名或降级 SSL）与 `404/502/504` 同时呈现于抽屉内结果条与 Toast。

### 5.3 同步作业列表与多阶段编排 (`JobsListView.vue` + `JobEditorView.vue` + `TaskConfigDrawer.vue` + `SchemaPlanModal.vue`)

#### A. 同步作业列表 (`/jobs` — 默认首页)
- 顶部：名称搜索 + 环境筛选 + `+ 新建作业`；
- 表格列：`作业名称`（附简短描述）、`环境`、`Cron / 时区 / 下次执行 (nextRunAtUtc)`、`表数 (taskCount)`、`最近状态`（`isRunning === true` 展示蓝点运行中；有 `lastRunId` 时可点击直达 `/runs/:lastRunId`）、`启用开关`（`POST /api/jobs/{id}/enabled`）、`操作`；
- 操作列：
  - `触发`：一键按默认环境触发，旁附小箭头弹出受控环境覆盖触发菜单（`openTriggerPopoverId`，点击任一触发项立即关闭浮层；`POST /api/jobs/{id}/trigger` 返回 `202` + `SyncRunSummaryResponse`，Toast 带“查看监控”跳转 `/runs/:id`；运行中触发返回 `409`）；
  - `历史`（跳转 `/runs?jobId=:id`）、`编辑`（`/jobs/:id/edit`）、`删除`（`isRunning === true` 时禁用，提示先取消活跃运行）。

#### B. 作业编辑器 (`/jobs/new` & `/jobs/:id/edit`)
- **全局表单**：`name`、`description`、`environmentKey`、`cronExpression`（5/6 字段 + 3 枚常用快捷芯片：`*/5 * * * *` / `0 * * * *` / `0 2 * * *`）、`timeZoneId`（新建态默认通过 `getClientDefaultTimeZone()` 读取当前 Web Client 浏览器 IANA 时区，失败安全回退 `UTC`；下拉通过 `buildTimeZoneOptions(form.timeZoneId)` 自动置顶并标注「当前浏览器时区」，支持 `filterable` 检索与编辑态非常用时区动态补入回显）、`maxParallelTables`（默认继承环境，`>= 1`）、`maxRetryAttempts`（强约束 `0..10`，默认 `2`）、`isEnabled`、`continueOnStageFailure`（默认 `false`）。
- **路由切换重置、保存触发衔接与 404 兜底**：
  - 监听 `jobId` 变化（带递增 `loadSeq` 防竞态），切换作业或返回 `/jobs/new` 前完整重置表单、表任务、阶段与浮层状态；
  - 新建态点击“保存并触发”在 `POST /api/jobs` 成功水合后、调用 `trigger` 前立即 `router.replace('/jobs/:id/edit')`，触发失败时明确提示“作业已保存，但触发失败”，避免再次保存撞 `409` 重名；
  - 编辑态加载 `404` 或异常时记录 `loadError`，呈现 `<NEmpty>` 兜底与“返回列表 / 重试加载”操作并禁用顶部保存/触发按钮。
- **分阶段表列表 (`ExecutionStage`)**：
  - 按 `Stage 1`、`Stage 2`... 纵向分组展示（无连线画布），顶部可 `+ 新增阶段`、每阶段内可 `+ 添加表任务` 及上下调整阶段；
  - 每行展示：`[源引擎] [SQL?] sourceLabel → [目标引擎] targetSchema.targetTable`、统一中文 `syncMode` 标签、`BatchSize`、`watermarkColumn`、`isEnabled` 开关、`DDL 预览`、`配置`、`删除`；当 `task.sourceKind === 'CustomSql'` 时，在源名称旁显示蓝色/青色 `SQL` 徽章（悬浮 `NTooltip` 等宽预览前 300 字符 SQL），留空查询标识名时自动回退展示 `[SQL] 目标表名`，且编辑水合、复制、保存与 DDL 预览均完整保留与透传 `sourceKind` 与 `sourceQuerySql`；
  - **水位线防回退保护**：编辑提交 `POST /api/jobs/{id}/update` 时强制原样回传已有 `task.id` 且提交 `lastWatermarkValue: null`（本地状态仅用于 `TaskConfigDrawer` 只读展示），让后端自动继承数据库最新实时 `LastWatermarkValue`，防止保存配置回退并发运行推进的水位线；仅在用户显式勾选 `resetWatermark: true` 时重置。

#### C. 单表 / 自定义 SQL 配置与列映射抽屉 (`TaskConfigDrawer.vue` + `ColumnMappingTable.vue`, `680px` 全视口遮罩)
- **源端类型分段切换 (`SyncSourceKind`: `Table` | `CustomSql`)**：源端区块顶部提供 `数据表` | `自定义 SQL 查询` 分段切换器，切换时自动清理不兼容的旧源 Schema、列映射、逻辑键与水位线，并递增独立请求序号防异步乱序残留。
- **数据表模式级联探查与防竞态**：选 `sourceDataSourceId` → 拉取 `tables` → 选 `sourceTable` → 拉取 `schema`（展示 `hasPrimaryKey`、`primaryKeyColumnNames`、`autoIncrementColumnName`、`currentMaxAutoIncrementValue`）；选 `targetDataSourceId` → 支持选已有表、手动键入新表名及点击目标 Schema 刷新按钮重载表清单。切换源库/源表时自动清空旧 `logicalKeyColumns`、`watermarkColumn` 与 `columnMappings`（换源库同步重置 `sourceSchema`），并为源/目标表与 Schema 探查维护独立递增序号防异步乱序覆盖。
- **自定义 SQL 模式与列结构解析 (`CustomSql`)**：
  - 隐藏「源 Schema」与「源表」下拉，提供可选的「查询标识名称」（绑定 `sourceTable`，留空自动命名为 `[SQL] 目标表名`）及等宽 `JetBrains Mono` 多行 SQL 编辑器；
  - **前端只读 SQL 词法预检 (`validateCustomQuerySql`)**：镜像后端安全规则，校验非空、长度 `<= 16384`、首个有效关键字为 `SELECT` 或 `WITH`、禁止分号 `;` 与多语句、禁止未闭合引号/注释与 `#`/`/*!` 注释、忽略字符串与标准注释内词元拦截写/DDL/DML/外带高危关键字，并校验括号平衡；
  - **「解析查询列」与脏态提示**：点击「解析查询列」调用 `POST /api/datasources/{id}/query/schema`（独立 `querySchemaSeq` 防竞态），解析成功后填充 `sourceSchemaInfo`、大小写不敏感自动生成 `columnMappings`、解锁 `logicalKeyColumns`/`watermarkColumn` 选项并记录 `lastParsedQuerySql`；若解析后再次修改 SQL，实时展示琥珀色提示条提醒重新解析；
  - **「预览目标表 DDL」无缝透传**：校验通过后透传 `sourceKind: 'CustomSql'` 与 `sourceQuerySql` 至 `SchemaPlanModal`；
  - **`Viewer` / 只读模式兼容**：只读打开 `CustomSql` 任务时以可滚动复制的等宽文本框展示 `sourceQuerySql`，隐藏「解析查询列」与「预览目标表 DDL」按钮，零 `/api/datasources` / `/query/schema` 请求。
- **模式与无主键防呆**：
  - 当 `sourceKind === 'CustomSql'` 且未指定 `logicalKeyColumns` 时，展示清晰提示条说明「自定义 SQL 结果集无物理主键：默认全量覆盖；如需增量合并/追加，请在下方指定逻辑主键列（及水位线列）」，并锁定 `syncMode = FullOverwrite`；
  - 数据表模式若 `!sourceSchema.hasPrimaryKey && logicalKeyColumns.length === 0`，**自动锁定 `syncMode = FullOverwrite` 并禁用 `IncrementalAppend` 与 `IncrementalUpsert`**（完全匹配后端 `SyncTableTask.ValidateAgainstSourceSchema`），给出 1 句简短提示并开放 `logicalKeyColumns` 多选框以解锁增量模式；
  - 当 `syncMode === 'IncrementalAppend'` 时标记 `watermarkColumn` 必填（匹配保存期校验）；
  - 编辑已有任务时展示当前 `lastWatermarkValue`，并提供带二次确认的 `resetWatermark` 开关；
  - `parameterizedFilterSql` 提示不含 `WHERE`，前端拦截 `;`、`--`、`/*`、`*/` 及 `DROP/DELETE/UPDATE/INSERT/ALTER/TRUNCATE/CREATE/EXEC/EXECUTE/MERGE/GRANT/REVOKE/INTO/COPY/CALL`。
- **批次与边界策略**：
  - `batchSize` 分段单选：`1000` / `2000`（默认）/ `5000` / `10000` / `自定义`（`> 0`）；
  - `maxBatchBytes` 默认 `33554432`（展示为 `32 MiB`，支持展开调整）；
  - `schemaSyncPolicy`（`AutoSyncSafeAdditive` / `CreateIfMissing` / `RequireExisting`）；
  - 折叠区：`oracleEmptyStringPolicy`（`RelaxColumnNullability` / `ReplaceWithSingleSpace` / `FailOnEmpty`，涉及 Oracle 时默认展开）与 `highPrecisionNumericPolicy`（`PassThroughAsStringOrRound` / `RoundToDecimal28` / `FailOnOverflow`）。
- **列映射表格 (`ColumnMappingTable.vue`)**：完整映射 `ColumnMapping` 全部 5 个字段——`isIncluded`（勾选）、`sourceColumn`（带 `PK #n`、`AutoInc`、Oracle `ALWAYS` 标记与源原生/规范类型）、`targetColumn`（大小写不敏感自动填充，可编辑，已勾选行留空时即时标红）、`targetTypeOverride`（可选 `CanonicalDataType`）、`defaultValueWhenNull`（可选空值兜底）；点击“确定”时强制校验至少保留 1 个有效映射列且已纳入列的目标列名非空。

#### D. 目标表结构计划与 DDL 确认弹窗 (`SchemaPlanModal.vue`, `840px` 全视口遮罩)
- 调用 `POST /api/schema/plan`，展示：`sourceEngine → targetEngine`、`isHomogeneous`（`同构克隆` / `异构映射`）、`targetTableExists`（`新建表` / `已有表`）、`policy`、`canProceed` 结论徽章、`warnings`（如有）、`diffs` 列表（`safeActions` 绿标 + `blockingDiffs` 红标），以及双 Tab 视图：**SQL DDL 预览**（`#0F172A` 等宽代码块 + 一键复制）与 **目标表最终列结构 (`effectiveTargetSchema`)**。
- **严格双态门控、应用后重刷与执行中防关闭（对齐 `SchemaEndpoints.cs` 409 熔断）**：
  - `canProceed === true` 且 `safeActions.length > 0`：需勾选“我已审阅并确认应用上述 DDL”后启用 `执行变更`（`POST /api/schema/apply`）；执行期间通过 `:closable="!applying"`、`:close-on-esc="!applying"` 与 `@update:show` 拦截一切关闭操作；执行成功后立即重新调用 `POST /api/schema/plan` 刷新最新对比态（杜绝重复建表），并通过 `@applied` 联动 `JobEditorView` 刷新已打开 `TaskConfigDrawer` 的目标表缓存；若 `safeActions.length === 0` 显示“结构已一致，无需变更”；
  - `canProceed === false`（含破坏性变更 `DropColumn`/`TypeNarrowingOrMismatch`/`PrimaryKeyMismatch`/`KeyColumnAlteration` 或策略阻断）：顶部红色阻断提示，**禁用 `执行变更` 按钮**（因后端无论 `allowDestructive` 为何值均返回 `409 Conflict`），引导人工修改目标表 DDL 或调整策略后重测。

### 5.4 运行监控与诊断日志 (`RunsMonitorView.vue` + `RunDetailView.vue` + `DiagnosticDrawer.vue`)
- **运行历史 (`/runs`)**：
  - 筛选栏：所属作业（支持 URL `?jobId=` 初始化）、状态（6 态 + 全部）、手动刷新；分页与筛选请求通过递增 `loadSeq` 与卸载守卫丢弃过期慢响应，防止快速翻页或切状态胶囊时旧数据回写；
  - 分页表格（对接 `PagedRunsResponse`：`page >= 1`，`pageSize` 提供 `20 / 50 / 100`）：`作业名称`、`环境`、`触发方式 (Manual/Cron)`、`状态`、`表进度 (succeededTables/totalTables)`、`读 / 写行数`、`批次数`、`开始时间 / 耗时`、`操作 (详情 / 活跃态取消)`。
- **运行详情 (`/runs/:runId`)**：
  - **状态机严格一致与卸载防复活**：
    - 仅当 `status` 为 `Queued` 或 `Running` 时：启动 `2s` 串行轮询（后台标签页降频 `6s`）、头部展示 `● 2s 轮询` 指示与红色 `取消运行` 按钮（确认后调 `POST /api/runs/{runId}/cancel` 并提示 `cancelSignaled` 结果）；
    - 一旦进入终态（`Succeeded` / `PartiallyFailed` / `Failed` / `Cancelled`）：**立即停止轮询、移除 `2s 轮询` 标签与 `取消运行` 按钮**，改为展示完成时间与总耗时；
    - `useAdaptivePolling` 内置永久 `disposed` 卸载熔断，`RunDetailView` 配合递增 `requestSeq` 校验丢弃离开页面或切换 `runId` 后的在途响应，彻底杜绝轮询复活与 `visibilitychange` 监听泄漏。
  - **顶部信息条**：作业名称（可点击回跳 `/jobs/:syncJobId/edit`）、`RunStatusBadge`、`environmentKey`、`triggerSource`、4 项汇总指标（`表 succeeded/total`、`读 rowsRead`、`写 rowsWritten`、`批 batchesProcessed`）与最后心跳；若运行级存在 `errorSummary` 或 `diagnosticExcerpt`，展示顶部红色提示条并可打开诊断抽屉。
  - **表级明细表 (`tableLogs`)**：全宽不挤压展示 `Stage`、`源表 → 目标表`、`模式`、`状态`、`重试 (attemptCount)`、`读 / 写行数 (batchesProcessed 悬浮)`、`推进水位线 (newWatermarkValue)`、`自增校准 (autoIncrementReseededTo)`、`诊断` 按钮。
  - **诊断日志抽屉 (`DiagnosticDrawer.vue`, `480px` 全视口遮罩)**：仅展示真实 `errorSummary` 与最多 `8 KB` 的 `diagnosticExcerpt`（`#0F172A` 等宽面板 + `自动换行` / `复制` / `导出 .log`）。

### 5.5 身份认证、首次 2 步安装向导、行级数据权限、双向作业共享与离职交接 (`LoginView` + `MetadataDbSetupStep` + `JobShareModal` + `UsersView`)
- **独立认证与首次 2 步安装向导页 (`/login`)**：不挂载 `AppShell`，提供浅色/暗黑切换按钮；自动探测 `GET /api/auth/bootstrap-status`（同步获取 `metadataProvider`、`isDatabaseConfigured`、`supportedMetadataProviders`）：
  - `isInitialized === false`（首次部署安装向导）：卡片拓宽至 `560px`（`max-width: min(560px, 94vw)`），顶部以 `NSteps` 引导 2 步流程：
    - **Step 1（配置元数据库，`MetadataDbSetupStep.vue`）**：提供 `SQLite`（默认内置免部署，默认路径 `App_Data/synchronizer.db`）、`PostgreSQL`（`5432`）、`MySQL`（`3306`）、`SQL Server`（`1433`）与 `Oracle`（`1521`，库名标注「服务名 / PDB」）5 种关系型元数据库切换卡片；切换时若端口未手工修改则自动填充默认端口并清空上次测通结果；严禁裸连接串输入，仅提供结构化字段（SQLite 仅文件路径与 WAL 说明；外部库提供主机、端口、库名/服务名、用户名、密码、`启用 SSL`、`信任自签证书`）；提供「测试连通」（`POST /api/auth/setup/test-database`）展示绿条成功（版本 + 延迟）、琥珀告警（`hasExistingUsers === true` 阻断）或红条失败（脱敏错误）；外部库未测通或存在既有管理员记录时阻断进入下一步；
    - **Step 2（创建管理员账号）**：顶部展示紧凑的「目标元数据库摘要栏」（引擎徽章 + 路径或 `host:port/db` + 「返回修改」链接），下方填写管理员用户名（默认 `admin`）、显示名称、密码（`>= 8` 位）、确认密码；点击「完成初始化并进入控制台」提交 `POST /api/auth/setup`（含 `database`），后端免重启热切换生效并自动登录跳转 `/jobs`；
  - `isInitialized === true`（常规登录态）：保持简洁 `420px` 登录卡片，支持回车提交，清晰呈现 `401` 凭据/禁用提示与 `429` 登录频控锁定提示，底部极简展示当前运行元数据库标识（如 `元数据库：SQLite` / `PostgreSQL`）与会话有效期；
  - 后端离线时展示错误提示与“重新检测服务状态”按钮。
- **强制改密弹窗 (`ChangePasswordModal.vue`)**：当 `authStore.mustChangePassword === true` 时以不可关闭模式（禁遮罩、禁 ESC、禁关闭按钮）强制弹出，修改成功后自动轮换 Bearer Token 并解除限制（同步提供“退出登录”以便切换账号）。
- **行级权限统一消费 `effectiveAccess` (`Admin` | `Owner` | `Operate` | `ReadOnly`)**：
  - **环境配置 (`/environments`)**：仅 `Admin` 可新建/编辑/删除，`Operator` 进入展示只读横幅（“环境配置由系统管理员统一维护，运维人员可只读查看并引用 `${VAR}`”）并禁用写操作，`Viewer` 路由拦截回 `/jobs`。
  - **数据源 (`/datasources`)**：增加 `全部 | 我的 | 公共` 作用域筛选胶囊；公共数据源展示 `公共·只读`（琥珀）/ `公共·可读写`（蓝）标签与归属人；非自身且非 `Admin` 的公共数据源仅允许“测通”、隐藏编辑/删除；`DataSourceFormDrawer` 仅 `Admin` 展示 `shareScope` 分段选择，`MySqlFormView` 仅 `Admin` 可开启 `trustedForLocalInfile`；`TaskConfigDrawer` 源库按公共/我的分组，目标库自动过滤 `SharedReadOnly`。
  - **同步作业 (`/jobs` & `/jobs/:id/edit`)**：工具栏新增 `全部 | 我创建的 | 共享给我` 胶囊（`Viewer` 不展示，0 授权呈现明确空态引导）；非自建共享作业名称旁展示 `共享·只读` / `共享·运维` 标签；操作按钮严格按 `effectiveAccess` 分级（`Admin`/`Owner` 编辑/删/共享/DDL 预览、`Operate` 只读配置 + 启停/触发/取消、`ReadOnly` 纯只读查看）；只读查看详情时直接消费 `SyncTableTaskResponse` 内联快照字段渲染引擎与名称，不发 `/api/datasources` 请求且隐藏 `DDL 预览`。
  - **双向授权与离职过户闭环**：
    - 作业侧：`JobShareModal.vue`（`480px`）由 `Admin`/`Owner` 从 `GET /api/auth/shareable-users` 选人授权（选 `Viewer` 自动锁定 `只读查看`），`Admin` 可就地过户作业负责人（`POST /api/jobs/{id}/transfer-owner`）；
    - 用户侧：`UsersView.vue`（仅 `Admin`）工具栏提供角色与状态（`全部状态`/`已启用`/`已停用`/`已锁定`）双筛选；状态列内置行内 `NSwitch` 启停开关（自身账号禁用并提示，停用经 `NPopconfirm` 确认调用 `POST /api/users/{id}/status` 强制下线；启用直接生效），锁定账号展示 `已锁定`（悬浮展示 `lockoutEndUtc`）及行内 `解锁` 按钮（`POST /api/users/{id}/unlock`）并保留 `待改密` 标签；为非 `Admin` 行提供 `授权作业`（`UserGrantsModal.vue` `960px` 宽屏专业版：两行 6 维组合过滤栏含关键词、负责人、按自有/公共/他人分组的源/目标数据源、数据源归属快捷胶囊、环境与授权状态胶囊 + 一键重置，批量操作条与固定表头 `NDataTable` 呈现 `EngineBadge` 源→目标流向，提交 `POST /api/users/{id}/grants/sync`），为 `Admin`/`Operator` 行提供 `过户资产`（`TransferAssetsModal.vue`，调用 `POST /api/users/{id}/transfer-assets`），配合删除 `409` 提示形成离职交接闭环。

---

## 6. 安全与数据一致性护栏对照表 (`AGENTS.md` §3 & §4)

| `AGENTS.md` 护栏 | 前端精确落地 | 归属组件 |
| :--- | :--- | :--- |
| **3.1 零裸连接串与参数白名单** | 仅结构化字段；按引擎白名单联想并即时阻断 24+ 高危键与非法连接字符 | `DataSourceFormDrawer`, `CommonDriverCollapse`, `engines/*FormView` |
| **3.2 密码只写脱敏** | 编辑态留空显示占位提示、未改传 `password: null`；绝不回填 `"******"` | `BaseConnectionFields`, `engineFormModel.ts` |
| **3.3 MySQL `LOCAL INFILE` 门控** | 默认折叠关闭，开启弹出 1 句安全警示；Doris 专属视图彻底不渲染 | `engines/MySqlFormView.vue`, `engines/DorisFormView.vue` |
| **3.4 过滤与自定义只读 SQL 防注入** | `parameterizedFilterSql` 禁止 `WHERE`/分号/注释/写关键字；`validateCustomQuerySql` 词法级预检 `SELECT`/`WITH`、长度 `<= 16384`、禁止 `;`/`#`/`/*!`/未闭合引号注释/写与外带关键字并校验括号平衡 | `syncPolicies.ts`, `TaskConfigDrawer` |
| **3.5 Doris 307 / NAT 自适应** | 展示 `8030`/`8040`/`1500ms` 默认回退说明、可选 `beHostMap` 与 BE 测通能力标签 | `engines/DorisFormView.vue`, `DataSourcesView` |
| **3.6 仅限 `GET` / `POST`** | `openapi-fetch` 中间件代码级断言拦截非 `GET`/`POST` 请求 | `src/api/client.ts` |
| **4.1 五库主键自增保真与校准** | 列映射标注 `PK`/`AutoInc`/`ALWAYS`；运行详情专列回显 `autoIncrementReseededTo` | `ColumnMappingTable`, `RunDetailView` |
| **4.2 `FullOverwrite` 影子表切换** | 选中全量覆盖时标注影子表原子置换保障，避免误解生产表预清空 | `TaskConfigDrawer` |
| **4.3 Doris 8 KB 错误诊断** | 失败表与运行级支持一键打开 `DiagnosticDrawer` 完整查阅并导出 `diagnosticExcerpt` | `RunDetailView`, `DiagnosticDrawer` |
| **4.4 无主键防呆与水位线保真** | 无主键且无逻辑键锁定 `FullOverwrite`；更新作业强制回传 `task.id` 保留水位线 | `TaskConfigDrawer`, `JobEditorView` |
| **4.5 破坏性 DDL `409` 熔断** | `canProceed === false` 时红色警示并禁用应用按钮，杜绝无效提交 | `SchemaPlanModal` |

---

## 7. `web/` 已落地低耦合目录结构

```text
web/
├── .nvmrc                                   # Node.js 22+（对齐 package.json engines.node >= 22.0.0）
├── index.html
├── package.json                             # dev / type-check / build / preview / api:gen (54921)
├── tsconfig.json
├── vite.config.ts                           # /api, /openapi, /scalar, /health -> http://localhost:54921
└── src/
    ├── main.ts
    ├── App.vue
    ├── api/
    │   ├── authToken.ts                     # Bearer Token 本地持久化存取器（etlkit.auth.token）
    │   ├── schema.d.ts                      # openapi-typescript 自动生成（严禁手改）
    │   ├── types.ts                         # 从 schema.d.ts 派生的 DTO/枚举别名（零手写重复 DTO）
    │   ├── problemDetails.ts                # RFC 9457 ProblemDetails 解析与脱敏错误文案（含 401/403/429）
    │   └── client.ts                        # openapi-fetch + GET/POST 断言 + Bearer 认证与 401 拦截中间件
    ├── styles/
    │   ├── tokens.css                       # 浅色/暗黑 Design System CSS 令牌与 tabular-nums 规范
    │   └── layout.css                       # 200px 侧边栏、48px 顶栏、防裁切表格与抽屉布局样式
    ├── theme/
    │   └── naiveTheme.ts                    # Naive UI 浅色/暗黑 GlobalThemeOverrides 映射
    ├── constants/
    │   ├── auth.ts                          # 三角色 RBAC 标签/色系/选项元数据（Admin/Operator/Viewer）
    │   ├── engines.ts                       # 5 库默认端口/Schema/徽章色、参数白/黑名单
    │   ├── metadataDb.ts                    # 5 种平台元数据库元数据、结构化校验、序列化与摘要格式化
    │   └── syncPolicies.ts                  # SyncMode、SyncSourceKind、SchemaSyncPolicy、Oracle/高精度策略、过滤 SQL 与自定义只读 SQL 词法预检
    ├── utils/
    │   └── feedback.ts                      # 全局 Naive UI message 桥接（供路由守卫与 401 拦截器复用）
    ├── composables/
    │   ├── useAdaptivePolling.ts            # 2s 串行轮询 + 后台降频 + 终态自动停止
    │   ├── useClipboard.ts                  # 一键复制与提示封装
    │   └── useFormatters.ts                 # 时间、千分位数值、耗时与相对心跳格式化
    ├── router/
    │   └── index.ts                         # 路由表与认证/RBAC 全局守卫（/login、/users、requiresAdmin/Write）
    ├── stores/
    │   ├── auth.ts                          # Bearer 会话、bootstrap-status、三角色派生与跨 Store 清理
    │   ├── health.ts                        # /health 15s 轮询与 activeRuns
    │   ├── environments.ts                  # 环境列表与全局当前 environmentKey
    │   ├── datasources.ts                   # 数据源缓存与按引擎统计
    │   └── ui.ts                            # 浅色/暗黑主题与表格密度
    ├── layout/
    │   ├── AppRoot.vue                      # standalone 独立路由与认证后壳层分发器（含 401 回调绑定）
    │   └── AppShell.vue                     # 200px 侧边栏（Admin 含用户管理）+ 48px 顶栏（含紧凑用户菜单）
    ├── views/
    │   ├── LoginView.vue                    # /login 首次部署管理员初始化与账号登录页
    │   ├── EnvironmentsView.vue             # /environments
    │   ├── DataSourcesView.vue              # /datasources
    │   ├── JobsListView.vue                 # /jobs (默认首页)
    │   ├── JobEditorView.vue                # /jobs/new & /jobs/:id/edit
    │   ├── RunsMonitorView.vue              # /runs
    │   ├── RunDetailView.vue                # /runs/:runId
    │   └── UsersView.vue                    # /users 系统用户与三角色权限管理页（仅 Admin）
    └── components/
        ├── auth/
        │   ├── ChangePasswordModal.vue      # 主动修改密码与 mustChangePassword 强制改密不可关闭弹窗
        │   └── MetadataDbSetupStep.vue      # 首次安装向导 Step 1：5 种平台元数据库切换、结构化表单与连通/空库检测
        ├── common/
        │   ├── CodeViewer.vue               # 等宽 SQL / 日志查看器（换行/复制/导出 .log）
        │   ├── EngineBadge.vue              # 5 库统一引擎徽章
        │   ├── EnvTag.vue                   # 环境语义徽章
        │   ├── KeyValueTable.vue            # 通用键值编辑器（白名单联想/黑名单拦截/${VAR}）
        │   ├── RunStatusBadge.vue           # 6 种 SyncRunStatus 状态徽章
        │   ├── SyncModeBadge.vue            # 统一中文 SyncMode 徽章
        │   └── VarInsertInput.vue           # ${VAR} 变量快捷插入输入框
        ├── datasources/
        │   ├── BaseConnectionFields.vue     # 通用结构化基础连接字段区块（绑定当前引擎独立 ViewModel）
        │   ├── CommonDriverCollapse.vue     # 通用超时/批次/SSL 与引擎白名单扩展参数折叠面板
        │   ├── ConnectionTestResultBar.vue  # 连接测通结果与 Doris/MySQL capabilities 回显条
        │   ├── DataSourceFormDrawer.vue     # 结构化数据源抽屉（可检索引擎下拉、编辑锁类型、禁用遮罩误关）
        │   ├── engineFormModel.ts           # 五库独立强类型 ViewModel 工厂、水合器、校验器与序列化器
        │   └── engines/                     # 五库专属表单视图与注册表（按类型销毁重建，零共享实例）
        │       ├── registry.ts
        │       ├── SqlServerFormView.vue
        │       ├── MySqlFormView.vue
        │       ├── DorisFormView.vue
        │       ├── OracleFormView.vue
        │       └── PostgresFormView.vue
        ├── jobs/
        │   ├── ColumnMappingTable.vue       # 列映射、PK/自增/ALWAYS 标记与类型覆盖表
        │   ├── JobShareModal.vue            # 480px 作业共享成员管理与 Admin 负责人过户弹窗
        │   ├── SchemaPlanModal.vue          # /api/schema/plan DDL 预览与 409 熔断弹窗
        │   ├── StageTaskCard.vue            # 分阶段同步任务行卡片（含自定义 SQL 徽章悬浮预览与只读内联快照）
        │   └── TaskConfigDrawer.vue         # 表/自定义 SQL 源端切换、只读 SQL 解析列、源库分组/目标过滤只读源与快照查看抽屉
        ├── runs/
        │   └── DiagnosticDrawer.vue         # 8 KB diagnosticExcerpt 等宽日志抽屉
        └── users/
            ├── TransferAssetsModal.vue      # 460px Admin 离职资产一键过户弹窗
            ├── UserGrantsModal.vue          # 960px 宽屏多维筛选 + NDataTable 批量授权作业弹窗
            └── userGrantsHelpers.ts         # 授权弹窗数据源三级分组、归属过滤与环境/负责人选项构造器
```

---

## 8. Google Stitch 最终原型资产清单 (Final 6 Screens)

> 统一设计系统：`Minimal Precision Console (v2)` (`assets/16404228743665406480`)，所属项目 `projects/210390412118295431`。全部 6 张终稿已通过视觉一致性验收并完成 Phase 2 前端工程落地。

| 序号 | 对应路由与页面 / 浮层 | 本地终稿文件 | Stitch 资源标识 | 状态 |
| :--- | :--- | :--- | :--- | :--- |
| **1** | `/environments` 环境配置 | `stitch_final_1_environments.png` | `projects/210390412118295431/screens/395698ec58934f3abc946582c5aca64e` | ✅ 已落地 |
| **2** | `/datasources` 数据源与驱动抽屉 | `stitch_final_2_datasources.png` | `projects/210390412118295431/screens/05d99a563ef7484d826b66656a3a9d87` | ✅ 已落地 |
| **3** | `/jobs` 同步作业列表（默认首页） | `stitch_final_3_jobs_list.png` | `projects/210390412118295431/screens/ea608db439894f7ab9301f6376df5c27` | ✅ 已落地 |
| **4** | `/jobs/:id/edit` + `TaskConfigDrawer` 单表与列映射抽屉 | `stitch_final_4_job_editor_task_drawer.png` | `projects/210390412118295431/screens/41d9a7e3a7ec47b98f5275e2f74c5387` | ✅ 已落地 |
| **5** | `/jobs/:id/edit` + `SchemaPlanModal` DDL 预览弹窗 | `stitch_final_5_schema_ddl_modal.png` | `projects/210390412118295431/screens/15c5baa90d084c52938fcafa71811c4d` | ✅ 已落地 |
| **6** | `/runs/:runId` + `DiagnosticDrawer` 运行详情与诊断抽屉 | `stitch_final_6_runs_detail_diagnostic.png` | `projects/210390412118295431/screens/9de9d71b748e4def94c2cacfdb562e20` | ✅ 已落地 |

- **实施状态**：✅ Phase 2 `web/` 已按规格完整实现并通过 `npm run type-check`、`npm run build` 与 `dotnet test` 验收。
