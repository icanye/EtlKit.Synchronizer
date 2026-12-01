---
name: vue3-frontend-blueprint
description: >-
  Provides the architectural blueprint and step-by-step workflow for
  scaffolding, building, and evolving the separated Vue 3 (latest) + TypeScript
  + Vite + Pinia frontend console in web/ against EtlKit.Synchronizer OpenAPI v1
  contracts. Use this skill whenever creating or updating frontend pages,
  OpenAPI TypeScript clients, datasource and driver forms, schema sync wizards,
  or sync run monitors.
---

# Vue 3 Frontend Console Blueprint (`web/`)

本技能指导 Phase 2 独立前端工程（`web/`）的脚手架维护、OpenAPI 强类型客户端生成以及四大业务控制台模块的交互演进，确保前端保持低耦合、高复用、强类型并与后端 `.NET 9` OpenAPI 契约严丝合缝。

## 1. 契约先行必读文档

开发或修改任何前端模块前，先核对最新设计与接口契约：
- 最终前端设计规格书（壳层、路由、页面、护栏与 Stitch 终稿资产）：[frontend-design.md](../../../docs/frontend-design.md)
- REST 端点、DTO 示例、`${VAR}` 插值与密码脱敏约定：[openapi-contract.md](../../../docs/openapi-contract.md)
- 实时 OpenAPI Schema 源：后端运行时的 `GET http://localhost:54921/openapi/v1.json`

---

## 2. 已落地技术栈与 `web/` 低耦合目录结构

保持前端依赖克制、类型严格、代码直观（所有 TypeScript 工具函数、Pinia Store 与核心组件 Props/复杂交互状态转换均使用清晰的中文 JSDoc / 行内注释说明原因，单文件目标控制在 300 LOC 左右）：
- **运行时环境**：**`Node.js >= 22.0.0`**（通过 `web/.nvmrc` 与 `package.json` `engines.node` 声明约束）
- **基础栈**：`Vue 3.5+` (`<script setup lang="ts">`) + `TypeScript 5.8+` + `Vite 6+` + `Vue Router 4.5+` + `Pinia 3+`
- **OpenAPI 客户端**：`openapi-typescript`（从 `http://localhost:54921/openapi/v1.json` 生成 `src/api/schema.d.ts`）+ `openapi-fetch`（轻量强类型请求封装；所有业务类型由 `src/api/types.ts` 从 `schema.d.ts` 派生，严禁手写重复 DTO）
- **组件库与图标**：**`Naive UI`** + `lucide-vue-next`（浅色默认 + 顶栏一键切换暗黑；不引入 ECharts、重型 Cron 插件或流程连线画布）

```text
web/
├── .nvmrc                                   # Node.js 22+（与 package.json engines.node >= 22.0.0 对齐）
├── index.html
├── package.json                             # dev / type-check / build / preview / api:gen (54921)
├── tsconfig.json
├── vite.config.ts                           # 代理 /api, /openapi, /scalar, /health 至 http://localhost:54921
└── src/
    ├── main.ts
    ├── App.vue
    ├── api/
    │   ├── authToken.ts                     # Bearer Token 本地持久化存取器（etlkit.auth.token）
    │   ├── schema.d.ts                      # 由 npm run api:gen 自动生成（严禁手改）
    │   ├── types.ts                         # 从 schema.d.ts 派生的 DTO/枚举别名（零重复手写类型）
    │   ├── problemDetails.ts                # RFC 9457 ProblemDetails 解析与分层脱敏错误文案（含 401/403/429）
    │   └── client.ts                        # openapi-fetch 实例 + GET/POST 动词断言 + Bearer 认证与 401 拦截
    ├── styles/
    │   ├── tokens.css                       # 浅色/暗黑 Design System CSS 令牌与 tabular-nums 等宽规范
    │   └── layout.css                       # 200px 侧边栏、48px 顶栏、全宽防裁切表格与抽屉公共样式
    ├── theme/
    │   └── naiveTheme.ts                    # Naive UI 浅色/暗黑 GlobalThemeOverrides 映射
    ├── constants/
    │   ├── auth.ts                          # 三角色 RBAC 标签/色系/选项元数据（Admin/Operator/Viewer）
    │   ├── engines.ts                       # 5 库默认端口/Schema/徽章色、安全参数白名单与黑名单
    │   ├── metadataDb.ts                    # 5 种平台元数据库（SQLite/PG/MySQL/SQL Server/Oracle）配置元数据与结构化校验
    │   └── syncPolicies.ts                  # SyncMode、SyncSourceKind、SchemaSyncPolicy、浏览器默认时区构造、Oracle/高精度策略、过滤与自定义只读 SQL 词法预检
    ├── utils/
    │   └── feedback.ts                      # 全局 Naive UI message 桥接（供路由守卫与 401 拦截器复用）
    ├── composables/
    │   ├── useAdaptivePolling.ts            # 2s 串行轮询 + 页面后台降频 + 终态自动停止
    │   ├── useClipboard.ts                  # 一键复制与反馈封装
    │   └── useFormatters.ts                 # UTC/本地时间、千分位数值、耗时与相对心跳格式化
    ├── router/
    │   └── index.ts                         # 路由表与认证/RBAC 全局守卫（/login、/users、requiresAdmin/Write）
    ├── stores/
    │   ├── auth.ts                          # Bearer 会话、bootstrap-status、三角色派生与跨 Store 清理
    │   ├── health.ts                        # /health 15s 轮询与 activeRuns 计数
    │   ├── environments.ts                  # Dev/Test/Prod 环境列表与全局当前 environmentKey
    │   ├── datasources.ts                   # 数据源缓存与按引擎统计
    │   └── ui.ts                            # 浅色/暗黑主题与表格密度持久化
    ├── layout/
    │   ├── AppRoot.vue                      # standalone 独立路由与认证后壳层分发器（绑定 401 回调）
    │   └── AppShell.vue                     # 200px 侧边栏（Admin 含用户管理）+ 48px 顶栏（含紧凑用户菜单）
    ├── views/
    │   ├── LoginView.vue                    # /login 首次部署初始化管理员与账号登录页
    │   ├── EnvironmentsView.vue             # /environments 环境与 ${VAR} 字典管理
    │   ├── DataSourcesView.vue              # /datasources 五库数据源列表与跨环境测通
    │   ├── JobsListView.vue                 # /jobs 同步作业列表（默认首页）
    │   ├── JobEditorView.vue                # /jobs/new & /jobs/:id/edit 多阶段 (ExecutionStage) 编排
    │   ├── RunsMonitorView.vue              # /runs 运行历史分页与状态筛选
    │   ├── RunDetailView.vue                # /runs/:runId 单次运行实时表级进度与取消
    │   └── UsersView.vue                    # /users 系统用户与三角色权限管理（仅 Admin）
    └── components/
        ├── auth/
        │   ├── ChangePasswordModal.vue      # 主动修改密码与 mustChangePassword 强制改密不可关闭弹窗
        │   └── MetadataDbSetupStep.vue      # 首次安装向导 Step 1：5 种平台元数据库切换、结构化表单与连通/空库检测
        ├── common/
        │   ├── CodeViewer.vue               # 等宽 SQL DDL / 诊断日志查看器（换行/复制/导出 .log）
        │   ├── EngineBadge.vue              # 5 库统一引擎徽章
        │   ├── EnvTag.vue                   # 环境徽章（Dev/Test/Prod 语义色）
        │   ├── KeyValueTable.vue            # 通用键值编辑器（支持白名单联想、黑名单拦截与 ${VAR}）
        │   ├── RunStatusBadge.vue           # 6 种 SyncRunStatus 语义状态徽章
        │   ├── SyncModeBadge.vue            # 统一中文 SyncMode 徽章（全量覆盖/增量追加/增量合并）
        │   └── VarInsertInput.vue           # 带 ${VAR} 快捷插入与非法字符提示的输入框
        ├── datasources/
        │   ├── BaseConnectionFields.vue     # 通用结构化基础连接字段区块（绑定当前引擎独立 ViewModel）
        │   ├── CommonDriverCollapse.vue     # 通用超时/批次/SSL 与引擎白名单扩展参数折叠面板
        │   ├── ConnectionTestResultBar.vue  # 连接测通结果与 Doris/MySQL capabilities 回显条
        │   ├── DataSourceFormDrawer.vue     # 结构化数据源抽屉（可检索引擎下拉，编辑态锁定类型，禁用遮罩误关）
        │   ├── engineFormModel.ts           # 五库独立强类型 ViewModel 工厂、水合器、校验器与序列化器
        │   └── engines/                     # 按 DbEngine 解耦的 5 个专属表单视图与注册表（零共享实例）
        │       ├── registry.ts
        │       ├── SqlServerFormView.vue
        │       ├── MySqlFormView.vue
        │       ├── DorisFormView.vue
        │       ├── OracleFormView.vue
        │       └── PostgresFormView.vue
        ├── jobs/
        │   ├── ColumnMappingTable.vue       # 源列 -> 目标列映射、PK/自增/ALWAYS 标记与类型覆盖表
        │   ├── JobShareModal.vue            # 480px 作业共享成员管理与 Admin 负责人过户弹窗
        │   ├── SchemaPlanModal.vue          # /api/schema/plan DDL 预览与 409 破坏性变更阻断弹窗
        │   ├── StageTaskCard.vue            # 分阶段同步任务行卡片（含自定义 SQL 徽章悬浮预览与内联只读快照）
        │   └── TaskConfigDrawer.vue         # 表/自定义 SQL 源端切换、只读 SQL 列结构解析、源库分组、目标过滤只读源与只读快照抽屉
        ├── runs/
        │   └── DiagnosticDrawer.vue         # 8 KB diagnosticExcerpt 等宽日志查看与导出抽屉
        └── users/
            ├── TransferAssetsModal.vue      # 460px 离职资产一键过户弹窗（/api/users/{id}/transfer-assets）
            ├── UserGrantsModal.vue          # 960px 宽屏多维组合筛选 + NDataTable 批量授权作业弹窗（/api/users/{id}/grants/sync）
            └── userGrantsHelpers.ts         # 授权弹窗源/目标数据源三级分组与归属/负责人/环境筛选助手
```

---

## 3. 核心交互实现准则

### Step 1: 契约同步、Bearer 认证拦截与三角色 RBAC (`client.ts` & `stores/auth.ts` & `LoginView` & `UsersView`)
1. 每次后端 OpenAPI 契约更新后，优先运行 `npm run api:gen` 从 `http://localhost:54921/openapi/v1.json` 重新生成 `src/api/schema.d.ts`，并在 `src/api/types.ts` 中维护零重复的派生别名（请求体与初始化响应优先从 `paths[...]` 派生以免疫后端 DTO 重命名）。
2. 统一在 `src/api/client.ts` 中通过 `methodGuardMiddleware` 断言仅放行 `GET`/`POST`，并叠加 `authMiddleware`：自动附加 `Authorization: Bearer <token>`（`localStorage` key `etlkit.auth.token`），并在非认证接口收到 `401` 时去重清空会话与业务缓存、停止健康轮询并重定向至 `/login?redirect=...`。
3. **启动去重检查、首次 2 步安装向导与独立登录壳层 (`useAuthStore` & `AppRoot.vue` & `LoginView.vue` & `MetadataDbSetupStep.vue`)**：
   - `ensureSessionChecked()` 通过单飞 Promise 去重先调 `GET /api/auth/bootstrap-status`（同步保存 `metadataProvider`、`isDatabaseConfigured`、`supportedMetadataProviders`），已初始化且有本地 Token 时再调 `GET /api/auth/me`；
   - `AppRoot.vue` 在 `route.meta.standalone === true` 时直接渲染 `<RouterView />`，未认证时绝不挂载 `AppShell`，彻底杜绝未授权业务 API 请求；
   - `LoginView.vue` 自动识别 `isInitialized === false`（`560px` 2 步安装向导：Step 1 经 `MetadataDbSetupStep.vue` 结构化选择并测试 SQLite/PostgreSQL/MySQL/SQL Server/Oracle 元数据库，调用 `POST /api/auth/setup/test-database` 校验连通性与空库态 -> Step 2 摘要回显目标库并创建初始管理员，提交 `POST /api/auth/setup` 含 `database` 免重启热切换生效）与 `isInitialized === true`（`420px` 简洁账号密码登录卡片，底部展示当前运行元数据库类型，区分展示 `401` 与 `429` 提示）；
   - 登出或会话失效时必须同步调用 `useEnvironmentStore().reset()`、`useDataSourceStore().reset()` 与 `useHealthStore().reset()`，严防切换账号残留上一会话数据。
4. **纯净 Viewer 视口、行级 `effectiveAccess` 边界、双向授权与离职过户 (`AppShell` & `Jobs` & `Users`)**：
   - `AppShell` 左侧菜单对 `Viewer` 仅展示 `同步作业` 与 `运行监控` 2 项，隐藏顶栏环境选择器与 `API 文档`；路由守卫对 `/datasources`、`/environments` 增加 `requiresOperator: true` 拦截 `Viewer` 回 `/jobs`；`AppShell` / `JobsListView` / `JobEditorView` 对 `Viewer`（及非编辑态）绝不调用 `/api/environments` 或 `/api/datasources`，确保首屏零 403；`useHealthStore` 在已认证时同步拉取 `GET /api/runs/active-count` 按用户可见范围精准驱动蓝点；
   - 全站按钮统一消费后端 DTO 下发的 `effectiveAccess`（`Admin` / `Owner` / `Operate` / `ReadOnly`）与 `constants/auth.ts` 助手（`canEditResource` / `canOperateResource` / `canShareResource`），严禁硬猜角色；
   - `EnvironmentsView` 仅 `Admin` 可写，`Operator` 只读查看并引用 `${VAR}`；`DataSourcesView` 提供 `全部 | 我的 | 公共` 筛选胶囊、公共数据源标签与归属人展示，仅 `Admin` 可在抽屉配置 `shareScope` 与 MySQL `trustedForLocalInfile`；`TaskConfigDrawer` 源库按公共/我的分组、目标库自动过滤 `SharedReadOnly`；
   - `JobsListView` 与 `JobEditorView` 提供 `全部 | 我创建的 | 共享给我` 胶囊、共享标签（`共享·只读`/`共享·运维`）、`JobShareModal.vue`（作业侧选人共享 + `Admin` 负责人过户），只读态直接渲染 `SyncTableTaskResponse` 内联数据源快照并隐藏 `DDL 预览`；
   - `/users`（`meta.requiresAdmin: true`）支持角色与状态（`全部状态`/`已启用`/`已停用`/`已锁定`）筛选，状态列提供行内 `NSwitch` 启停开关（停用走 `NPopconfirm` 二次确认调用 `POST /api/users/{id}/status`，启用直接生效，自身账号禁用并 Tooltip 提示）及锁定账号 `已锁定` 标签 + 一键 `解锁` 按钮（`POST /api/users/{id}/unlock`）；非 `Admin` 行配备 `960px` 宽屏 `UserGrantsModal.vue`（6 维组合筛选 + 按自有/公共/他人分组源/目标库下拉 + 批量操作条 + 固定表头 `NDataTable` 展示 `EngineBadge` 数据流向），`Admin`/`Operator` 行配备 `TransferAssetsModal.vue`，与删除 `409` 提示组成离职交接闭环。

### Step 2: 环境与数据源配置体验 (`EnvironmentsView` & `DataSourcesView`)
1. **`${VAR}` 变量联动提示**：在数据源的 `host`、`databaseName`、`defaultSchema`、`username` 及 `KeyValueTable` 安全扩展参数/映射值中统一复用 `VarInsertInput.vue`，提供当前 `EnvironmentProfile.variables` 快捷插入，严禁提供原始连接字符串输入框。
2. **密码只写、留空复用与环境防竞态**：
   - 新建数据源时推荐填写 `password`（支持无密码本地开发库留空）；
   - 编辑已有数据源且 `hasPassword === true` 时，密码框保持空白并显示 placeholder `"已加密，留空不修改"`，未改动时提交 `POST /api/datasources/{id}/update` 传 `password: null`，绝不回填 `"******"`；
   - **编辑态留空密码测通**：点击“测试连接”调用 `POST /api/datasources/test` 时，若处于编辑态且密码框留空，透传 `existingDataSourceId`（与 `/api/datasources/databases` 一致）由后端按安全门控校验后复用既有加密凭据；遇 `400` 安全门控拒绝时在抽屉内 `ConnectionTestResultBar` 与 Toast 同步展示原因；
   - **环境切换与删除一致性**：`EnvironmentsView` 使用递增 `detailSeq` + 卸载守卫防止快速切换环境或切至新建时慢响应串写表单；`useEnvironmentStore.reconcileSelectedKey()` 在删除最后一个环境后必须同步清空 `currentEnvironmentKey` 与 `localStorage`；
   - **HTTP 动词铁律**：前端所有接口调用均只使用 `GET` 与 `POST`（更新、删除、启停、取消分别调用 `/update`、`/delete`、`/enabled`、`/cancel`）。
3. **按引擎独立视图、键值双独立校验与视图模型 (`engineFormModel.ts` & `engines/*FormView.vue`)**：
   - 数据库类型采用支持 AutoComplete 过滤检索的 `NSelect`（匹配引擎名与别名如 `mssql`/`pg`/`doris`），**编辑模式严格锁定不可修改数据库类型**；
   - 切换数据库类型或重新打开抽屉时，均通过 `createEngineFormModel` / `hydrateEngineFormModel` 创建全新独立的 ViewModel 实例并按 `ENGINE_FORM_VIEWS` 销毁重建对应引擎视图，严禁跨引擎共享同一表单实例；`DataSourceFormDrawer` 的 `envStore.ensureLoaded()` 必须置于 `try/catch` 中防止后端不可达时卡死 `loadingDetail`；
   - `KeyValueTable.vue` 必须对 `validateKey` 与 `validateValue` 独立求值（严禁用 `else if` 短路值校验），分别为键输入框与值输入框绑定独立 `:status`，确保含分号/控制字符的参数值即时标红并阻断保存；
   - `DorisFormView.vue`：展示 `feHttpPort` (`8030`)、`beHttpPort` (`8040`)、`streamLoadTimeoutSeconds` (`600`)、`maxFilterRatio` (`0.0`)、`probeConnectTimeoutMilliseconds` (`1500`)、`twoPhaseCommit` (`false`) 及折叠项 `beHostMap`（默认支持 `1.5s` 自动回退 `feHost`）；彻底不渲染 `trustedForLocalInfile`；
   - `MySqlFormView.vue`：默认折叠并关闭 `trustedForLocalInfile`（开启时弹出安全提示说明仅对可信内网自建 MySQL 启用，云 RDS 保持关闭自动走安全多行 `INSERT`）；
   - `SqlServerFormView.vue` / `PostgresFormView.vue` / `OracleFormView.vue`：复用 `BaseConnectionFields.vue` 与 `CommonDriverCollapse.vue`（通用 SSL、超时、`batchSizeOverride` 与白名单 `extraSafeParameters`）。
4. **测通与库名自动检索 (`ConnectionTestResultBar.vue` & `BaseConnectionFields.vue`)**：
   - `POST /api/datasources/test` 与 `POST /api/datasources/{id}/test` 在常规数据库连接失败时返回 `200 OK` + `{ isSuccess: false, errorMessage }`，成功时展示 `serverVersion`、`latencyMs` 与引擎 `capabilities`（Doris `alive_be_count` 等、MySQL `local_infile` 等）；`POST /api/datasources/{id}/test` 与 `POST /api/jobs/{id}/trigger` 兼容 `?environmentKey=` 查询参数与可选 JSON `requestBody`；
   - `POST /api/datasources/databases` 支持在数据源表单中点击“查找”检索服务端可选数据库列表并切换为可搜索、可自由输入的下拉框（未查找或随时点击“手输”可回退至手动输入与 `${VAR}` 模式；编辑态留空密码时自动携带 `existingDataSourceId` 复用已加密凭据）。
5. **表单抽屉/弹窗独立实例与防误关护栏**：所有编辑型抽屉与确认弹窗（`DataSourceFormDrawer`、`TaskConfigDrawer`、`SchemaPlanModal`）严禁作为常驻单例跨次复用表单状态，必须由父级按独立会话 key（`v-if` + `:key` + `@after-leave` 销毁）在每次打开时挂载全新实例，并配置 `:mask-closable="false"` 防止点击空白遮罩丢失已填配置；保存成功后需先释放 `saving` 锁再显式关闭抽屉；`SchemaPlanModal` 在 `applying === true` 期间必须通过 `:closable="!applying"`、`:close-on-esc="!applying"` 与 `@update:show` 阻断所有关闭动作。

### Step 3: 表结构预览与同步作业编排 (`JobsListView` & `JobEditorView`)
1. **级联元数据加载、自定义只读 SQL 列探查、竞态防护与水位线防回退保真**：
   - **数据表模式 (`sourceKind === 'Table'`)**：选择源数据源 -> 加载表列表 (`GET /api/datasources/{id}/tables`) -> 选择表后加载列详情 (`GET .../schema`)，按大小写不敏感自动填充 `columnMappings`，高亮主键（`PK`）、自增（`AutoInc`）及 Oracle `isIdentityAlways`；
   - **自定义 SQL 模式 (`sourceKind === 'CustomSql'`)**：在 `TaskConfigDrawer` 源端区块顶部通过分段切换器切换至 `自定义 SQL 查询`（切换时平滑清空旧源 Schema、列映射、逻辑键与水位线），隐藏源 Schema/源表下拉，提供可选查询标识名称（留空自动回退展示 `[SQL] 目标表名`）与 `JetBrains Mono` 等宽 SQL 编辑器；实时调用 `validateCustomQuerySql` 镜像后端只读词法预检（非空、`<= 16384`、首词 `SELECT`/`WITH`、禁 `;`/`#`/`/*!`/未闭合引号注释/写与外带关键字、括号平衡）；点击「解析查询列」调用 `POST /api/datasources/{id}/query/schema`（独立 `querySchemaSeq` 防竞态）填充 `sourceSchemaInfo`、自动匹配目标列生成 `columnMappings` 并记录 `lastParsedQuerySql`，若解析后修改 SQL 则展示琥珀色脏态提示条；只读/Viewer 态等宽只读展示 `sourceQuerySql` 且不发任何实时库请求；
   - 切换源数据源或源表时必须清空旧 `logicalKeyColumns`、`watermarkColumn` 与 `columnMappings`（换源库同步清空 `sourceSchema`），并为源/目标表列表、表 Schema 与 SQL 列探查维护独立递增序号防止慢响应覆盖；目标 Schema 同样配备刷新按钮，确认保存任务时校验至少保留 1 个有效映射列且已纳入列的目标列名非空。编辑保存作业时，**强制原样回传已有 `task.id` 且提交 `lastWatermarkValue: null`**（本地仅用于 `TaskConfigDrawer` 只读展示），让后端直接继承数据库内最新的实时 `LastWatermarkValue`，防止保存表单意外回退并发运行推进的水位线；仅在用户显式开启 `resetWatermark: true` 并确认后才重置。
2. **无主键源表 / 自定义 SQL 防呆护栏**：自定义 SQL 结果集默认无物理主键（提示默认全量覆盖，指定逻辑主键列与水位线列后可解锁增量），数据表探查发现 `!sourceSchema.hasPrimaryKey` 且未配置 `logicalKeyColumns` 时同样自动锁定 `syncMode = FullOverwrite`，禁用 `IncrementalUpsert` **与** `IncrementalAppend`（对齐后端 `SyncTableTask.ValidateAgainstSourceSchema`）；当选择 `IncrementalAppend` 时标记 `watermarkColumn` 必填。
3. **路由切换重置、浏览器默认时区、保存并触发与 404 兜底 (`JobEditorView.vue` & `JobsListView.vue` & `syncPolicies.ts`)**：
   - `JobEditorView` 必须 `watch(jobId, ..., { immediate: true })`（配合递增 `loadSeq`）在切换作业或返回 `/jobs/new` 前完整重置表单/任务/阶段状态；初始 `form.timeZoneId` 与 `resetEditorState()` 统一调用 `getClientDefaultTimeZone()` 读取 Web Client 浏览器 IANA 时区（失败回退 `'UTC'`），时区下拉绑定 `computed(() => buildTimeZoneOptions(form.timeZoneId))` 并开启 `filterable`（自动置顶标注「当前浏览器时区」并动态补入编辑态非常用已保存时区，忠实回显服务端 `detail.timeZoneId`）；
   - 新建态“保存并触发”在 `POST /api/jobs` 成功并水合后、调用 `trigger` 前立即 `router.replace('/jobs/:id/edit')`，若触发失败明确提示“作业已保存，但触发失败”，防止再次保存触发 `409` 重名冲突；
   - 编辑态加载 `404`/异常时记录 `loadError`，展示 `<NEmpty>` 兜底与重试/返回按钮并禁用顶部保存与触发按钮；
   - `JobsListView` 的环境覆盖触发浮层使用受控 `openTriggerPopoverId`，点击任意触发项后立即关闭。
4. **可配置批次大小 (`BatchSize`)**：提供快捷分段 `1000`、`2000`（默认）、`5000`、`10000` 及自定义数值输入，并展示默认 `32 MiB`（`maxBatchBytes`）双阈值说明。
5. **分阶段拓扑编排 (`executionStage`)**：以 `StageTaskCard.vue` 按阶段分组列表（Stage 1 并行表 -> Stage 2 并行表）呈现父子表同步先后关系，不引入自由连线画布；自定义 SQL 任务在源名称旁展示蓝色/青色 `SQL` 标签并支持悬浮 `NTooltip` 等宽预览前 300 字符 SQL。
6. **DDL 预览、应用后重刷与破坏性变更 409 熔断 (`SchemaPlanModal.vue`)**：调用 `POST /api/schema/plan`（支持数据表与 `CustomSql` 透传 `sourceKind`/`sourceQuerySql`）借助 `CodeViewer.vue` 展示同构/异构 DDL 与 `effectiveTargetSchema`；`canProceed === true` 且含安全操作时由用户勾选确认后调用 `POST /api/schema/apply`（`allowDestructive: false`），执行成功后立即重新调用 `loadPlan()` 刷新最新结构对比态并通过 `@applied` 联动 `JobEditorView` 刷新已打开 `TaskConfigDrawer` 的目标表缓存；当 `canProceed === false`（含破坏性变更或策略阻断）时红框阻断并禁用自动执行（对齐后端 `409 Conflict` 熔断，无法绕过）。

### Step 4: 实时运行监控 (`RunsMonitorView` & `RunDetailView`)
1. **自适应轮询、卸载防复活与分页防竞态 (`useAdaptivePolling.ts` & `RunsMonitorView.vue`)**：仅当运行状态为 `Queued` 或 `Running` 时每 `2 秒` 串行轮询 `GET /api/runs/{runId}` 并显示 `2s 轮询` 与 `取消运行`（`POST /api/runs/{runId}/cancel`）；进入终态（`Succeeded` / `Failed` / `Cancelled` / `PartiallyFailed`）后立即停止定时器并隐藏轮询标签与取消按钮。`useAdaptivePolling` 必须维护永久 `disposed` 卸载熔断（卸载后 `start()`/`scheduleNext()` 均为无操作），`RunDetailView` 配合递增 `requestSeq` 与卸载守卫丢弃过期在途响应，杜绝轮询复活与 `visibilitychange` 监听泄漏；`RunsMonitorView` 分页/筛选通过递增 `loadSeq` 丢弃过期响应。
2. **全宽表格与 8 KB 诊断抽屉 (`DiagnosticDrawer.vue`)**：采用全视口遮罩覆盖（不挤压底层表列），复用 `CodeViewer.vue` 展示真实的 `errorSummary` 与 `diagnosticExcerpt`（支持自动换行、复制与导出 `.log`），表级明细清晰呈现 `newWatermarkValue` 与 `autoIncrementReseededTo`。

- `RunsMonitorView` / `RunDetailView` 之外，管理员专属 `TransferView.vue`（`/transfer`）同时支持无密码脱敏导出（`Omit`）与口令整包二次加密导出（`PassphraseEncrypted`，消费 `TransferBundle.encryptedPayload` 与 `payloadCounts` 在解密前展示模块条数并强制提示输入导出保护口令，兼容 `v1` 旧包）。

---

## 4. 验证与活体技能自更新步骤 (Mandatory Skill Self-Update Step)

1. 每次前端变更完成后，必须执行类型检查与生产构建验证（Node.js `>= 22.0.0`）：
   ```powershell
   cd web
   npm run type-check
   npm run build
   ```
2. **活体技能同步更新**：若新增了前端页面模块、组件复用模式、OpenAPI 客户端拦截约定或表单防呆规则，必须在同一次提交中同步更新本文件 `.agents/skills/vue3-frontend-blueprint/SKILL.md`、`docs/frontend-design.md` 与 `docs/openapi-contract.md` 第 4 节。
