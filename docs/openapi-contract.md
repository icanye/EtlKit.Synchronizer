# OpenAPI 契约与前后端对接规范 (OpenAPI v1 Contract)

本文档定义 `EtlKit.Synchronizer.Api` 暴露的 RESTful OpenAPI v1 契约、环境变量插值语法、敏感凭据脱敏规则，以及 Phase 2 独立前端（`web/`，`Vue 3 latest`）的工程集成规范。

---

## 1. 全局 API 约定

- **OpenAPI 规范文档地址**：`GET /openapi/v1.json`（由 `.NET 9` 原生 `Microsoft.AspNetCore.OpenApi` 生成）
- **Scalar 在线调试台地址**：`GET /scalar/v1`（根路径 `/`、`/scalar`、`/swagger` 默认自动重定向至 `/scalar/v1`，`launchSettings.json` 默认启动自动打开；所有端点在侧边栏统一按 `接口路径 · 中文注释` 展示并默认展开分组）
- **健康检查地址**：`GET /health`
- **HTTP 请求方法铁律（企业防火墙兼容）**：全站所有接口**严格限定仅使用 `GET` 与 `POST`**，**严禁使用 `PUT`、`PATCH`、`DELETE`**（防企业防火墙/WAF 拦截）。统一约定：查询走 `GET`，创建走 `POST /api/{resource}`，更新走 `POST /api/{resource}/{id}/update`，删除走 `POST /api/{resource}/{id}/delete`，业务动作走 `POST /api/{resource}/{id}/{action}`。
- **JSON 序列化约定**：
  - 属性命名统一使用 **`camelCase`**（如 `environmentKey`、`batchSize`）；
  - 所有枚举类型统一使用 **`JsonStringEnumConverter`** 序列化为可读字符串（如 `"SqlServer"`、`"FullOverwrite"`、`"AutoSyncSafeAdditive"`），方便前端表单直连与调试阅读；
  - 启用 **`JsonIgnoreCondition.WhenWritingNull`**：响应体中值为 `null` 的属性会被直接省略，前端必须按可选/`undefined` 安全读取可空字段；
  - 时间字段统一采用 **UTC ISO-8601** 格式（如 `"2026-11-25T03:30:00Z"`）。
- **标准错误响应（RFC 9457 `ProblemDetails`）**：全站启用 `RouteHandlerOptions.ThrowOnBadRequest = true`、`UseStatusCodePages()` 与自定义原生认证/授权挑战，确保所有校验失败、未认证、越权、锁定与异常均输出标准 `application/problem+json`（绝不返回空体或 302 重定向）：
  - `400 Bad Request`：DTO 参数校验失败、用户名格式不符（`^[A-Za-z0-9._-]{3,64}$`）、密码长度不满足 `8..128`、当前密码错误、非法枚举值/查询参数、畸形 JSON、非法连接选项、超长扩展键（`> 128` 字符）、编辑态复用凭据但篡改寻址/认证参数或降级 SSL、同阶段重复目标表、非法过滤 SQL（含 `#`/`UNION`/`SELECT`/`CALL`/文件 IO/不配平括号）、无主键表未指定 `logicalKeyColumns` 却配置增量模式、缺失 `${VAR}` 环境变量等；
  - `401 Unauthorized`：缺失或格式错误的 `Authorization: Bearer <token>` 请求头、会话无效/已过期/已被吊销、账号被禁用或登录凭据错误（附 `WWW-Authenticate: Bearer realm="EtlKit.Synchronizer"`）；
  - `403 Forbidden`：已认证但角色权限不足（如 `Viewer` 尝试写操作或 `Operator` 访问 `/api/users*`），或被禁用账号尝试登录；
  - `404 Not Found`：指定环境、数据源、作业、运行记录或用户不存在；
  - `409 Conflict`：名称/Key/用户名（大小写不敏感）唯一键或数据库约束冲突（含并发 `DbUpdateException`）、重复调用首次初始化 `/api/auth/setup`、尝试删除自己或禁用/降级/删除最后一个启用管理员、修改已被任务引用的数据源 `engine`、修改存在活跃运行（`Queued`/`Running`）的同步作业、同一作业已有活跃运行实例、或检测到破坏性表结构变更（`IsDestructive = true`）阻断自动执行；
  - `422 Unprocessable Entity`：DataProtection 密钥环缺失或变更导致已保存数据源凭据无法解密（返回恢复 `App_Data/keys` 或重设密码的可诊断指引）；
  - `429 Too Many Requests`：同一账号连续登录失败 5 次触发 15 分钟防爆破锁定（附 `Retry-After` 响应头与中文提示）；
  - `502 Bad Gateway` / `504 Gateway Timeout`：目标/源数据库连接测试失败或 DDL 执行异常（在 `detail` 中返回已脱敏的数据库错误与诊断信息）。

---

## 1.5 原生身份认证与基于角色的访问控制 (RBAC)

- **认证方案（零重型框架）**：采用原生 .NET 9 `Bearer` 认证方案（`Authorization: Bearer <accessToken>`），服务端签发 256 位随机不透明令牌，仅在 `AuthSessions.TokenHash` 持久化其 `SHA-256` 摘要，支持登出、改密、重置密码、禁用/删除用户时即时吊销。OpenAPI v1 文档已声明 `components.securitySchemes.Bearer`，可在 `/scalar/v1` 直接配置令牌调试。
- **密码存储与防爆破**：使用 `Rfc2898DeriveBytes.Pbkdf2`（SHA-256、`100,000` 次迭代、16 字节随机盐、32 字节摘要，格式 `v1$100000$<saltB64>$<hashB64>`）与 `CryptographicOperations.FixedTimeEquals` 恒定时间比对；连续 5 次登录失败锁定账号 15 分钟（返回 `429 Too Many Requests`）。
- **首次部署引导与可选配置种子**：未配置 `Auth:SeedAdminUsername` / `Auth:SeedAdminPassword` 时严禁注入默认弱密码，前端先查询 `GET /api/auth/bootstrap-status` 并在 `isInitialized === false` 时引导调用 `POST /api/auth/setup` 创建首个 `Admin`；容器部署或自动化测试可通过 `Auth:SeedAdminUsername` + `Auth:SeedAdminPassword`（长度 `8..128`）在空用户表时自动初始化管理员。会话有效时长由 `Auth:SessionHours` 配置（默认 `12` 小时，范围 `1..720`）。
- **默认拒绝（Default-Deny）与三角色权限矩阵**：全站启用 `FallbackPolicy = RequireAuthenticatedUser()`，仅 `/health`、`/api/auth/bootstrap-status`、`/api/auth/setup`、`/api/auth/login`、`/openapi/{documentName}.json`、`/scalar/**`、`/`、`/swagger` 显式允许匿名访问：
  - **`Viewer`（只读审计员）**：可访问 `GET /api/auth/me`、`POST /api/auth/logout`、`POST /api/auth/change-password`、`GET /api/environments*`、`GET /api/datasources*`（含表与 Schema 探查）、`POST /api/schema/plan`、`GET /api/jobs*`、`GET /api/runs*`；
  - **`Operator`（运维操作员，策略 `RequireOperator`）**：拥有 `Viewer` 全部只读权限，并可执行全部环境/数据源/作业增删改、数据源 `/test` 与 `/databases`、`POST /api/schema/apply`、作业 `/trigger` 与 `/enabled`、运行 `/cancel`；
  - **`Admin`（系统管理员，策略 `RequireAdmin`）**：拥有 `Operator` 全部权限及全部 `/api/users*` 用户与角色管理权限。

---

## 2. 环境变量插值 (`${VAR}`) 与密码脱敏规则

### 2.1 `${VAR}` 动态插值 (`IEnvironmentInterpolator`)
数据源配置中的 `host`、`databaseName`、`defaultSchema`、`username`、`options.extraSafeParameters` 的值以及 `options.doris.beHostMap` 的键值均支持 `${VAR_NAME}` 占位符语法：
- 当执行连接测试、表结构探查或同步作业时，后端按当前指定的 `environmentKey`（优先级：手动触发覆盖值 > `SyncJob.environmentKey` > `DataSourceProfile.environmentKey`）加载 `EnvironmentProfile.variables` 字典进行替换。
- 若存在未定义的 `${VAR_NAME}`，立即中止连接并返回 `400 ProblemDetails`，明确指出缺失的变量名列表。

### 2.2 密码只写与响应脱敏 (`ICredentialProtector`)
- **严禁裸连接串**：所有请求 DTO 均不包含 `connectionString` 字段，连接串完全在服务端内存由 `IConnectionStringGuard` 按白名单安全生成。
- **创建数据源 (`POST /api/datasources`)**：传入明文 `password`，后端立即使用 `IDataProtectionProvider` 加密存储为 `EncryptedPassword`。
- **更新数据源 (`POST /api/datasources/{id}/update`)**：`password` 为可选可空字段；若前端传 `null` 或空字符串（表示用户未修改密码框），后端保留原有 `EncryptedPassword` 不变；若传入非空新值则重新加密覆盖。
- **编辑态凭据复用安全门控 (`POST /api/datasources/test` & `POST /api/datasources/databases`)**：两接口均支持可选字段 `existingDataSourceId`（分别定义于 `TestAdHocDataSourceRequest` 与 `DiscoverDatabasesRequest`，不污染新建/更新 DTO）。当 `password` 留空且传入 `existingDataSourceId` 时，**仅当** `engine`、`host`（Trim 忽略大小写）、有效 `port`、`username`（Trim）、`environmentKey` 均与数据库已保存记录一致且未将 `options.useSsl` 从 `true` 降级为 `false` 时，才允许复用既有 `EncryptedPassword`；一旦修改任一寻址/认证参数或关闭 SSL，后端立即拒绝并返回 `400 Bad Request`（要求重新输入密码），杜绝凭据向恶意端点外泄。
- **查询数据源 (`GET /api/datasources*`)**：响应体**永不返回 `password` 或 `encryptedPassword`**，仅返回 `"hasPassword": true` 与 `"maskedPassword": "******"`。

---

## 3. 核心资源端点清单

### 3.1 环境参数管理 (`/api/environments`)

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/environments` | 获取所有环境配置列表（如 `Dev`、`Test`、`Prod`） |
| `GET` | `/api/environments/{key}` | 按 `key` 获取单个环境详情 |
| `POST` | `/api/environments` | 创建新环境配置 |
| `POST` | `/api/environments/{key}/update` | 更新指定环境的变量字典、默认批次大小、并发度与超时配置 |
| `POST` | `/api/environments/{key}/delete` | 删除未被数据源或作业引用的环境配置 |

**请求/响应示例 (`POST /api/environments`)**：
```json
{
  "key": "Prod",
  "name": "生产环境",
  "variables": {
    "ORDER_DB_HOST": "10.20.1.15",
    "DORIS_FE_HOST": "10.20.2.30"
  },
  "defaultBatchSize": 5000,
  "maxParallelTables": 4,
  "defaultCommandTimeoutSeconds": 180
}
```

---

### 3.2 数据源与驱动参数管理 (`/api/datasources`)

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/datasources` | 获取所有数据源列表（密码已脱敏，支持 `?engine=Doris` 过滤） |
| `GET` | `/api/datasources/{id}` | 获取单个数据源及强类型驱动参数详情 |
| `POST` | `/api/datasources` | 创建数据源（密码加密入库，校验安全参数白名单） |
| `POST` | `/api/datasources/{id}/update` | 更新数据源配置（`password` 为空则保留原密码；已被任务引用时禁止变更 `engine`，返回 `409 Conflict`） |
| `POST` | `/api/datasources/{id}/delete` | 删除未被同步作业引用的数据源 |
| `POST` | `/api/datasources/test` | 保存前临时测试数据源连接可用性与服务端版本（请求模型 `TestAdHocDataSourceRequest`，支持 `existingDataSourceId` 在寻址/认证参数未变更且未降级 SSL 时复用既有加密凭据；常规数据库连接失败返回 `200` 及 `{ isSuccess: false, errorMessage }`） |
| `POST` | `/api/datasources/databases` | 按当前主机与账号凭据探查服务端可见数据库名列表（请求模型 `DiscoverDatabasesRequest`，未填库名时使用各引擎只读引导库 `master`/`postgres`/`information_schema`；支持 `existingDataSourceId` 受同源安全门控复用既有加密凭据） |
| `POST` | `/api/datasources/{id}/test` | 测试已保存数据源在指定 `?environmentKey=Prod` 或可选 JSON 请求体 `TestSavedDataSourceRequest`（`{ "environmentKey": "Prod" }`，完整兼容 Chunked/HTTP2 与空请求体）下的连通性（返回 `ConnectionTestResult`，含引擎专属 `capabilities`） |

**创建数据源请求示例 (`POST /api/datasources`)**：
```json
{
  "name": "生产 Doris 数仓",
  "engine": "Doris",
  "host": "${DORIS_FE_HOST}",
  "port": 9030,
  "databaseName": "ods_mall",
  "defaultSchema": null,
  "username": "sync_writer",
  "password": "StrongSecretPassword!",
  "environmentKey": "Prod",
  "options": {
    "commandTimeoutSeconds": 120,
    "connectTimeoutSeconds": 15,
    "batchSizeOverride": 5000,
    "useSsl": false,
    "trustServerCertificate": true,
    "trustedForLocalInfile": false,
    "extraSafeParameters": {},
    "doris": {
      "feHttpPort": 8030,
      "beHttpPort": 8040,
      "beHostMap": {},
      "twoPhaseCommit": false,
      "streamLoadTimeoutSeconds": 600,
      "maxFilterRatio": 0.0,
      "probeConnectTimeoutMilliseconds": 1500
    }
  }
}
```

---

### 3.3 元数据探查与表结构同步 (`/api/datasources/{id}/tables` & `/api/schema`)

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/datasources/{id}/tables` | 列出数据源下的所有表（支持 `?schema=dbo&environmentKey=Prod`） |
| `GET` | `/api/datasources/{id}/tables/{tableName}/schema` | 探查单表完整列结构、主键顺序、自增属性、规范化类型与当前最大自增值（支持 `?schema=dbo&environmentKey=Prod`） |
| `POST` | `/api/schema/plan` | 对比源表与目标表（或生成全新同构/异构 `CREATE TABLE` DDL），返回 `SchemaSyncPlan`（含 `effectiveTargetSchema`）及 `isDestructive` 风险评估 |
| `POST` | `/api/schema/apply` | 在目标库执行经确认的安全建表或增量 `ALTER TABLE` 计划（当 `canProceed === false` 即存在破坏性或策略阻断差异时，无论 `allowDestructive` 为何值均返回 `409 Conflict` 熔断） |

**表结构计划响应示例 (`POST /api/schema/plan`)**：
```json
{
  "sourceEngine": "SqlServer",
  "targetEngine": "Doris",
  "targetSchema": "ods_mall",
  "targetTable": "orders",
  "targetTableExists": false,
  "policy": "AutoSyncSafeAdditive",
  "isHomogeneous": false,
  "canProceed": true,
  "hasDestructiveChanges": false,
  "generatedCreateTableDdl": "CREATE TABLE IF NOT EXISTS `ods_mall`.`orders` (\n  `order_id` BIGINT NOT NULL AUTO_INCREMENT(105001),\n  `buyer_name` VARCHAR(384) NOT NULL,\n  `updated_at` DATETIME(6) NOT NULL\n)\nUNIQUE KEY(`order_id`)\nDISTRIBUTED BY HASH(`order_id`) BUCKETS AUTO\nPROPERTIES (\n  \"replication_num\" = \"1\"\n);",
  "safeActions": [
    {
      "diffType": "CreateTable",
      "columnName": null,
      "isDestructive": false,
      "description": "Create heterogeneous Doris UNIQUE KEY table with adaptive replication_num=1",
      "sqlStatement": "..."
    }
  ],
  "blockingDiffs": [],
  "diffs": [
    {
      "diffType": "CreateTable",
      "columnName": null,
      "isDestructive": false,
      "description": "Create heterogeneous Doris UNIQUE KEY table with adaptive replication_num=1",
      "sqlStatement": "..."
    }
  ],
  "effectiveTargetSchema": {
    "engine": "Doris",
    "schemaName": "ods_mall",
    "tableName": "orders",
    "columns": []
  },
  "warnings": []
}
```

---

### 3.4 同步作业与多表编排 (`/api/jobs`)

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/jobs` | 获取所有同步作业摘要、Cron 表达式、下次计划执行时间与最近一次运行状态（SQL 侧按作业分组投影最新标量摘要） |
| `GET` | `/api/jobs/{id}` | 获取作业完整配置及包含的所有 `SyncTableTask` 与列映射明细 |
| `POST` | `/api/jobs` | 创建同步作业（强制新生成子任务 ID、校验枚举/Cron/同阶段目标唯一性/过滤 SQL 防注入，并刷新调度器） |
| `POST` | `/api/jobs/{id}/update` | 更新同步作业及子表任务列表（作业处于 `Queued`/`Running` 活跃态时返回 `409 Conflict`；仅复用本作业内匹配任务 ID 并按含 Schema 规则安全继承水位线），实时热重载 Cron 调度计划 |
| `POST` | `/api/jobs/{id}/enabled` | 快捷启停作业定时调度（`{ "isEnabled": true }`） |
| `POST` | `/api/jobs/{id}/delete` | 删除同步作业（若有活跃运行先拒绝或提示取消） |
| `POST` | `/api/jobs/{id}/trigger` | 立即手动触发一次同步作业（支持 `?environmentKey=Test` 或可选 JSON 请求体 `TriggerJobRequest` `{ "environmentKey": "Test" }`，兼容 Chunked/HTTP2 与空请求体），返回 `202 Accepted` 及完整 `SyncRunSummaryResponse` |

**创建/更新同步作业请求示例 (`POST /api/jobs` / `POST /api/jobs/{id}/update`)**：
```json
{
  "name": "订单中心 SQLServer -> Doris 增量同步",
  "description": "每 5 分钟按 updated_at 水位线 Upsert 同步主表与明细表",
  "environmentKey": "Prod",
  "cronExpression": "*/5 * * * *",
  "timeZoneId": "UTC",
  "isEnabled": true,
  "maxParallelTables": 2,
  "maxRetryAttempts": 2,
  "continueOnStageFailure": false,
  "tasks": [
    {
      "id": "33333333-3333-3333-3333-333333333333",
      "executionStage": 1,
      "isEnabled": true,
      "sourceDataSourceId": "11111111-1111-1111-1111-111111111111",
      "sourceSchema": "dbo",
      "sourceTable": "Orders",
      "parameterizedFilterSql": null,
      "targetDataSourceId": "22222222-2222-2222-2222-222222222222",
      "targetSchema": null,
      "targetTable": "orders",
      "syncMode": "IncrementalUpsert",
      "schemaSyncPolicy": "AutoSyncSafeAdditive",
      "batchSize": 2000,
      "maxBatchBytes": 33554432,
      "watermarkColumn": "UpdatedAt",
      "lastWatermarkValue": null,
      "resetWatermark": false,
      "logicalKeyColumns": [],
      "columnMappings": [
        { "sourceColumn": "OrderId", "targetColumn": "order_id", "isIncluded": true },
        { "sourceColumn": "BuyerName", "targetColumn": "buyer_name", "isIncluded": true },
        { "sourceColumn": "UpdatedAt", "targetColumn": "updated_at", "isIncluded": true }
      ],
      "oracleEmptyStringPolicy": "RelaxColumnNullability",
      "highPrecisionNumericPolicy": "PassThroughAsStringOrRound"
    }
  ]
}
```
> 注：更新作业（`POST /api/jobs/{id}/update`）时务必原样回传已有任务的 `id`（且 `resetWatermark: false`），否则后端将视作新任务而无法继承原有的 `lastWatermarkValue`。

---

### 3.5 运行历史、实时进度与任务取消 (`/api/runs`)

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/runs` | 分页查询运行历史（支持 `?jobId=...&status=Running&page=1&pageSize=20`，`page >= 1`，`pageSize` 范围 `1..200`，返回 `PagedRunsResponse: { items, totalCount, page, pageSize }`） |
| `GET` | `/api/runs/{runId}` | 查询单次 `SyncRun` 汇总（含运行级 `errorSummary` / `diagnosticExcerpt`）及每张表的 `SyncTableRunLog` 实时读写行数、批次计数、推进水位线、序列校准值、心跳时间与错误诊断摘要 |
| `POST` | `/api/runs/{runId}/cancel` | 立即向正在排队或执行中的 `runId` 发送协作式取消信号，中断底层读写流，返回 `CancelRunResponse: { runId, cancelSignaled, status }`（需 `RequireOperator`） |

---

### 3.6 身份认证与会话管理 (`/api/auth`)

| 方法 | 路由 | 权限要求 | 功能说明 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/auth/bootstrap-status` | 匿名 | 返回 `AuthBootstrapStatusResponse { isInitialized, sessionTimeoutHours }`，供前端判断是进入初始化引导还是账号登录 |
| `POST` | `/api/auth/setup` | 匿名 | 首次部署创建系统管理员（`SetupAdminRequest { username, displayName?, password }`），返回 `201 AuthLoginResponse`；若已初始化返回 `409 Conflict` |
| `POST` | `/api/auth/login` | 匿名 | 用户名密码登录（`LoginRequest { username, password }`），返回 `200 AuthLoginResponse { accessToken, tokenType, expiresAtUtc, user }`；连续失败 5 次锁定 15 分钟返回 `429 Too Many Requests` |
| `POST` | `/api/auth/logout` | 已认证 | 立即吊销当前 Bearer 会话令牌，返回 `204 No Content` |
| `GET` | `/api/auth/me` | 已认证 | 返回当前登录用户的脱敏信息 `AuthUserResponse { id, username, displayName, role, isEnabled, mustChangePassword, createdAtUtc, lastLoginAtUtc? }` |
| `POST` | `/api/auth/change-password` | 已认证 | 校验旧密码并更新密码（`ChangePasswordRequest { currentPassword, newPassword }`），立即吊销该用户全部旧会话、置 `mustChangePassword = false` 并签发新 `200 AuthLoginResponse` |

---

### 3.7 用户账号与角色管理 (`/api/users`)

> 本分组下全部端点均要求 **`RequireAdmin`** 策略（仅 `Admin` 角色可访问；`Operator` / `Viewer` 访问返回 `403 Forbidden` ProblemDetails）。

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/users` | 获取全部系统用户列表（返回 `AuthUserResponse[]`，绝不包含 `passwordHash`） |
| `POST` | `/api/users` | 创建新用户（`CreateUserRequest { username, displayName?, password, role, mustChangePassword? }`），用户名大小写不敏感唯一，返回 `201 AuthUserResponse` |
| `POST` | `/api/users/{id}/update` | 更新用户展示名、角色与启用状态（`UpdateUserRequest { displayName, role, isEnabled }`）；禁止禁用或降级最后一个启用的 `Admin`（`409 Conflict`）；禁用用户时立即吊销其全部会话 |
| `POST` | `/api/users/{id}/reset-password` | 重置目标用户密码（`ResetUserPasswordRequest { newPassword, mustChangePassword? }`），默认置 `mustChangePassword = true`、清除锁定计数并立即吊销目标用户全部会话，返回 `204 No Content` |
| `POST` | `/api/users/{id}/delete` | 删除目标用户并清理其全部会话（禁止删除当前登录账号或最后一个启用的 `Admin`，返回 `409 Conflict`），返回 `204 No Content` |

---

## 4. Phase 2 独立前端 (`Vue 3 latest`) 集成指南

后端 Phase 1 稳定后，独立前端置于仓库根目录 `web/` 下，详细页面与交互设计见 [frontend-design.md](./frontend-design.md)，按以下规范与本契约无感咬合：

1. **已确认前端技术栈**：
   - 核心框架：`Vue 3.5+` (`<script setup lang="ts">`) + `Vite 6+` + `TypeScript 5+`
   - 状态与数据请求：`Pinia` + **`openapi-typescript` & `openapi-fetch`**
   - UI 组件库：**`Naive UI`**（适配高密度多列字段映射表格、轻量抽屉与 DDL/8 KB 日志等宽展示）
2. **契约驱动强类型代码生成（禁止手写重复接口类型）**：
   在 `web/package.json` 中配置脚本（对齐 `launchSettings.json` 默认 HTTP 端口 `54921`）：
   ```json
   {
     "scripts": {
       "api:gen": "openapi-typescript http://localhost:54921/openapi/v1.json -o src/api/schema.d.ts"
     }
   }
   ```
   一旦后端修改 DTO 或路由，执行 `npm run api:gen`，TypeScript 编译器即可在编译期捕获所有前后端字段不匹配问题。
3. **开发环境 Vite 代理配置**：
   在 `web/vite.config.ts` 中将 `/api`、`/openapi`、`/scalar`、`/health` 代理至 `http://localhost:54921`（支持 `VITE_API_TARGET` 覆盖），避免开发环境繁琐的 CORS 配置。
4. **前端关键交互约束**：
   - **密码框交互**：编辑数据源时若 `hasPassword === true`，密码输入框保持空白并显示占位提示“已加密，留空不修改”，未改动时提交 `password: null`；
   - **批次大小预设与自定义**：提供快捷分段选项 `1000` / `2000`（默认）/ `5000` / `10000` 及自定义输入；
   - **无主键表防呆联动**：当 `/api/datasources/{id}/tables/{table}/schema` 返回该源表无主键列且用户未指定 `logicalKeyColumns` 时，前端自动锁定为 `FullOverwrite` 并禁用 `IncrementalUpsert` 与 `IncrementalAppend`（与后端 `SyncTableTask.ValidateAgainstSourceSchema` 完全一致）；
   - **DDL 预览确认与 409 熔断**：调用 `/api/schema/plan` 返回 `canProceed === true` 且含安全操作时由用户勾选确认后再调用 `/api/schema/apply`；当 `canProceed === false`（存在破坏性或策略阻断差异）时以红色警示阻断自动执行。
