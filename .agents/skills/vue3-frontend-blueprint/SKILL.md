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

本技能指导 Phase 2 独立前端工程（`web/`）的脚手架搭建、OpenAPI 强类型客户端生成以及四大业务控制台模块的交互演进，确保前端保持轻量简洁并与后端 `.NET 9` OpenAPI 契约严丝合缝。

## 1. 契约先行必读文档

开发或修改任何前端模块前，先核对最新后端接口契约：
- REST 端点、DTO 示例、`${VAR}` 插值与密码脱敏约定：[openapi-contract.md](../../../docs/openapi-contract.md)
- 实时 OpenAPI Schema 源：后端运行时的 `GET /openapi/v1.json`

---

## 2. 推荐技术栈与 `web/` 目录结构

保持前端依赖克制、类型严格、代码直观（所有 TypeScript 工具函数、Pinia Store 与核心组件 Props/复杂交互状态转换均使用清晰的中文 JSDoc / 行内注释说明原因）：
- **基础栈**：`Vue 3 (latest, >= 3.5)` (`<script setup lang="ts">`) + `TypeScript 5+` + `Vite 6+` + `Vue Router 4` + `Pinia`
- **OpenAPI 客户端**：`openapi-typescript`（生成 `schema.d.ts`）+ `openapi-fetch`（轻量级强类型请求封装，无需手写重复 Axios DTO 接口）
- **组件库**：`Naive UI` 或 `Element Plus`（聚焦表单校验、宽表列映射编辑与代码块展示，不引入重型流程图画布框架）

```text
web/
├── package.json
├── vite.config.ts               # 配置 /api, /openapi, /health 代理至后端端口
├── tsconfig.json
└── src/
    ├── api/
    │   ├── schema.d.ts          # 由 npm run api:gen 从 /openapi/v1.json 自动生成（勿手改）
    │   └── client.ts            # openapi-fetch 实例与统一 ProblemDetails 错误提示拦截
    ├── stores/
    │   ├── environments.ts      # Dev/Test/Prod 环境列表与当前选中环境上下文
    │   ├── datasources.ts       # 数据源缓存与连接测试状态
    │   └── activeRuns.ts        # 活跃运行轮询与状态通知
    ├── views/
    │   ├── EnvironmentsView.vue # 环境参数 (${VAR}) 与全局并发/批次默认值管理
    │   ├── DataSourcesView.vue  # 五库数据源配置、驱动高级参数抽屉与一键测通
    │   ├── JobEditorView.vue    # 多阶段 (ExecutionStage) 同步作业与表/列映射向导
    │   └── RunsMonitorView.vue  # 运行历史、表级进度条、错误诊断摘要与任务取消
    └── components/
        ├── DriverOptionsForm.vue    # 按 DbEngine 动态切换的安全驱动参数表单
        ├── ColumnMappingTable.vue   # 源列 -> 目标列映射、主键/自增标记与类型预览表格
        └── SchemaPlanModal.vue      # /api/schema/plan 生成的 DDL 与破坏性变更确认弹窗
```

---

## 3. 核心交互实现准则

### Step 1: 契约同步与类型生成 (`npm run api:gen`)
1. 每次后端 OpenAPI 契约更新后，优先运行 `openapi-typescript` 从 `/openapi/v1.json` 重新生成 `src/api/schema.d.ts`。
2. 统一在 `src/api/client.ts` 中解析后端返回的 RFC 9457 `ProblemDetails`（展示 `title` 与已脱敏的 `detail`），禁止直接吞掉异常或展示原始 `500` 堆栈。

### Step 2: 环境与数据源配置体验 (`EnvironmentsView` & `DataSourcesView`)
1. **`${VAR}` 变量联动提示**：在数据源的 `host`、`databaseName`、`username` 输入框旁提供当前 `EnvironmentProfile.variables` 快捷插入提示，严禁提供原始连接字符串输入框。
2. **密码只写与留空保留逻辑**：
   - 新建数据源时 `password` 必填；
   - 编辑已有数据源且 `hasPassword === true` 时，密码框留空并显示 placeholder `"已加密保存，留空则保持原密码不变"`，提交更新请求 `POST /api/datasources/{id}/update` 时传 `password: null`。
   - **HTTP 动词铁律**：前端所有接口调用均只使用 `GET` 与 `POST`（严禁发起 `PUT`/`PATCH`/`DELETE` 请求，更新、删除与启停分别调用 `/update`、`/delete`、`/enabled` 等 `POST` 端点）。
3. **按引擎动态裁剪驱动选项 (`DriverOptionsForm.vue`)**：
   - `Doris`：展示 `feHttpPort` (`8030`)、`beHttpPort` (`8040`)、`beHostMap` 键值编辑器（仅在复杂 NAT 需手工覆盖时填写，注明默认支持 `1.5s` 自动回退 `feHost`）、`streamLoadTimeoutSeconds`、`maxFilterRatio`；
   - `MySql`：默认折叠并关闭 `trustedForLocalInfile`（开启时弹出安全提示说明仅对可信内网自建 MySQL 启用，云 RDS 默认自动走多行 `INSERT`）；
   - `SqlServer` / `Postgres` / `Oracle`：按需展示 `useSsl`、`trustServerCertificate`、超时与 `batchSizeOverride`。

### Step 3: 表结构预览与同步作业编排 (`JobEditorView`)
1. **级联元数据加载**：选择源数据源 -> 加载表列表 (`GET /api/datasources/{id}/tables`) -> 选择表后加载列详情 (`GET .../schema`)，自动按大小写不敏感匹配填充初始 `columnMappings`，清晰高亮主键列（`PK`）与自增列（`Identity / AutoIncrement`）。
2. **无主键源表防呆护栏**：当探查发现源表所有列的 `isPrimaryKey` 均为 `false` 且用户未指定 `logicalKeyColumns` 时，前端自动将 `syncMode` 锁定为 `FullOverwrite`（禁用 `IncrementalUpsert` 并给出文字说明）。
3. **可配置批次大小 (`BatchSize`)**：提供快捷单选按钮 `1000`、`2000`（默认）、`5000` 及自定义数值输入，满足不同行宽吞吐调优。
4. **分阶段拓扑编排 (`executionStage`)**：以简洁直观的“阶段分组列表（Stage 1 并行表 -> Stage 2 并行表）”呈现父子表同步先后关系，避免复杂难维护的自由连线画布。
5. **DDL 预览与破坏性变更拦截 (`SchemaPlanModal.vue`)**：保存前或点击“预览目标表结构”时调用 `POST /api/schema/plan`，高亮展示即将执行的同构/异构 DDL；若 `hasDestructiveChanges === true`，以醒目红色警告阻断默认自动执行，需用户显式勾选确认后才调用 `POST /api/schema/apply`。

### Step 4: 实时运行监控 (`RunsMonitorView`)
1. **自适应轮询**：当页面存在状态为 `Queued` 或 `Running` 的作业时，每 `2 秒` 轮询 `GET /api/runs/{runId}` 刷新每张表的 `rowsRead`、`rowsWritten`、`batchesProcessed`、`autoIncrementReseededTo` 与 `lastHeartbeatUtc`；进入终态（`Succeeded` / `Failed` / `Cancelled` / `PartiallyFailed`）后立即停止定时器。
2. **错误诊断透明化**：失败表支持展开查看 `errorSummary` 与 `diagnosticExcerpt`（如后端抓取的 Doris `ErrorURL` 前 `8 KB` 数据明细），并提供一键“取消运行”按钮（`POST /api/runs/{runId}/cancel`）。

---

## 4. 验证与活体技能自更新步骤 (Mandatory Skill Self-Update Step)

1. 每次前端变更完成后，必须执行类型检查与生产构建验证：
   ```powershell
   cd web
   npm run type-check
   npm run build
   ```
2. **活体技能同步更新**：若新增了前端页面模块、组件复用模式、OpenAPI 客户端拦截约定或表单防呆规则，必须在同一次提交中同步更新本文件 `.agents/skills/vue3-frontend-blueprint/SKILL.md` 与 `docs/openapi-contract.md` 第 4 节。
