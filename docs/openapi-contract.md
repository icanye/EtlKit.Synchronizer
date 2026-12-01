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
  - `409 Conflict`：名称/Key/用户名（大小写不敏感）唯一键或数据库约束冲突（含并发五库 `DbUpdateException`：SQLite `19`、PostgreSQL `23505`/`23503`、MySQL `1062`/`1451`/`1452`、SQL Server `2601`/`2627`/`547`、Oracle `ORA-00001`/`ORA-02291`/`ORA-02292`）、重复调用首次初始化 `/api/auth/setup` 或系统初始化后调用 `/api/auth/setup/test-database`、目标元数据库已存在用户账号（防劫持）、尝试停用/降级/删除当前登录管理员自己或禁用/降级/删除最后一个启用管理员、修改已被任务引用的数据源 `engine`、修改存在活跃运行（`Queued`/`Running`）的同步作业、同一作业已有活跃运行实例、或检测到破坏性表结构变更（`IsDestructive = true`）阻断自动执行；
  - `422 Unprocessable Entity`：DataProtection 密钥环缺失或变更导致已保存数据源凭据无法解密（返回恢复 `App_Data/keys` 或重设密码的可诊断指引）；
  - `429 Too Many Requests`：同一账号连续登录失败 5 次触发 15 分钟防爆破锁定（附 `Retry-After` 响应头与中文提示）；
  - `502 Bad Gateway` / `504 Gateway Timeout`：目标/源数据库连接测试失败或 DDL 执行异常（在 `detail` 中返回已脱敏的数据库错误与诊断信息）。

---

## 1.5 原生身份认证与基于角色的访问控制 (RBAC)

- **认证方案（零重型框架）**：采用原生 .NET 9 `Bearer` 认证方案（`Authorization: Bearer <accessToken>`），服务端签发 256 位随机不透明令牌，仅在 `AuthSessions.TokenHash` 持久化其 `SHA-256` 摘要，支持登出、改密、重置密码、禁用/删除用户时即时吊销。OpenAPI v1 文档已声明 `components.securitySchemes.Bearer`，可在 `/scalar/v1` 直接配置令牌调试。
- **密码存储与防爆破**：使用 `Rfc2898DeriveBytes.Pbkdf2`（SHA-256、`100,000` 次迭代、16 字节随机盐、32 字节摘要，格式 `v1$100000$<saltB64>$<hashB64>`）与 `CryptographicOperations.FixedTimeEquals` 恒定时间比对；连续 5 次登录失败锁定账号 15 分钟（返回 `429 Too Many Requests`）。
- **首次部署引导、多引擎元数据库热切换与可选配置种子**：未配置 `Auth:SeedAdminUsername` / `Auth:SeedAdminPassword` 时严禁注入默认弱密码，前端先查询 `GET /api/auth/bootstrap-status`（含 `metadataProvider`、`isDatabaseConfigured`、`supportedMetadataProviders`）并在 `isInitialized === false` 时进入两步引导向导：可选先调用 `POST /api/auth/setup/test-database` 探测 SQLite / PostgreSQL / MySQL / SQL Server / Oracle 目标元数据库连通性与既有用户状态，再调用 `POST /api/auth/setup`（附带可选 `database` 结构化配置，严禁裸连接串）自动建 9 表、加密落盘 `App_Data/bootstrap.json`、创建首个 `Admin` 并执行运行期免重启热切换。初始化完成后，`/api/auth/setup/test-database` 与 `/api/auth/setup` 均永久返回 `409 Conflict` 封堵 SSRF 与重复初始化风险。容器部署或自动化测试可通过 `Auth:SeedAdminUsername` + `Auth:SeedAdminPassword`（长度 `8..128`）在空用户表时自动初始化管理员。会话有效时长由 `Auth:SessionHours` 配置（默认 `12` 小时，范围 `1..720`）。
- **默认拒绝（Default-Deny）、三角色 RBAC 与行级数据权限（`IResourceAccessGuard`）**：全站启用 `FallbackPolicy = RequireAuthenticatedUser()`，仅 `/health`、`/api/auth/bootstrap-status`、`/api/auth/setup/test-database`（初始化后即返 `409`）、`/api/auth/setup`（初始化后即返 `409`）、`/api/auth/login`、`/openapi/{documentName}.json`、`/scalar/**`、`/`、`/swagger` 显式允许匿名访问：
  - **`Viewer`（只读观察员，纯净定向授权）**：默认空视野，仅可访问 `GET /api/auth/me`、`POST /api/auth/logout`、`POST /api/auth/change-password`，以及被 `SyncJobGrants` 显式授权的指定 `SyncJob`（`GET /api/jobs`、`GET /api/jobs/{id}`，子表自带源/目标数据源名称与引擎快照）和对应运行监控/脱敏日志（`GET /api/runs`、`GET /api/runs/{runId}`、`GET /api/runs/active-count`）。访问 `/api/environments*`、`/api/datasources*`、`/api/schema/*`、`/api/auth/shareable-users`、`/api/users*` 一律返回 `403 Forbidden`；未获授权的作业或运行 ID 一律返回 `404 Not Found`（防 GUID 枚举）；
  - **`Operator`（运维操作员，策略 `RequireOperator`）**：
    - **环境**：仅可只读查询 `GET /api/environments*`（写环境需 `Admin`，否则 `403`）；
    - **数据源**：仅可见自有数据源（`OwnerUserId == me`，`EffectiveAccess = Owner`）与管理员发布的公共数据源（`SharedReadOnly` -> `ReadOnly` 仅可作源端；`SharedReadWrite` -> `Operate` 可作源/目）；不可见他人私有库（返 `404`）；不可修改/删除/复用他人公共库凭据（返 `403`）；不可提交 `shareScope != Private` 或 `trustedForLocalInfile == true`（返 `403`）；
    - **作业与共享**：可见自有作业（`Owner`）及经 `SyncJobGrants` 共享给自己的作业（`Operate` / `ReadOnly`）。自有作业可完整增删改、触发与自助共享给已启用成员（通过 `GET /api/auth/shareable-users` 选人）；持有 `Operate` 替班授权的作业仅可查看、手动触发、取消运行与启停 Cron 调度，**不可修改配置、不可删除、不可再转授，且绝不继承原创建者私有数据源的引用权**；
    - **降级实时熔断**：若某 `Operator` 被管理员降级为 `Viewer`，其既有 `Operate` 授权实时按 `min(UserRole, Permission)` 封顶为 `ReadOnly`；
  - **`Admin`（系统管理员，策略 `RequireAdmin`）**：拥有全站所有环境、数据源（含 `SharedReadOnly`/`SharedReadWrite` 与 `TrustedForLocalInfile`）、作业、运行日志、作业/用户双向授权分配、离职资产一键过户以及 `/api/users*` 管理权限。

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

| 方法 | 路由 | 权限要求 | 功能说明 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/environments` | `RequireOperator` | 获取所有环境配置列表（如 `Dev`、`Test`、`Prod`；`Viewer` 返 `403`） |
| `GET` | `/api/environments/{key}` | `RequireOperator` | 按 `key` 获取单个环境详情（`Viewer` 返 `403`） |
| `POST` | `/api/environments` | `RequireAdmin` | 创建新环境配置（`Operator`/`Viewer` 返 `403`） |
| `POST` | `/api/environments/{key}/update` | `RequireAdmin` | 更新指定环境的变量字典、默认批次大小、并发度与超时配置 |
| `POST` | `/api/environments/{key}/delete` | `RequireAdmin` | 删除未被数据源或作业引用的环境配置 |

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

> 本分组全部端点统一要求 **`RequireOperator`**（`Viewer` 访问一律返 `403`）。响应 DTO `DataSourceResponse` 新增 `ownerUserId`、`ownerUsername`、`ownerDisplayName`、`shareScope`（`Private` / `SharedReadOnly` / `SharedReadWrite`）与 `effectiveAccess`（`ReadOnly` / `Operate` / `Owner` / `Admin`）。请求 DTO `UpsertDataSourceRequest` 新增可选 `shareScope`（非管理员提交非 `Private` 或 `options.trustedForLocalInfile === true` 返 `403`）。

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/datasources` | 获取当前用户可见的数据源列表（管理员全量，运维仅见自有及公共共享，支持 `?engine=Doris` 过滤） |
| `GET` | `/api/datasources/{id}` | 获取单个可见数据源详情（他人私有库返 `404` 防枚举） |
| `POST` | `/api/datasources` | 创建数据源（绑定 `OwnerUserId = me`，校验安全参数白名单与管理员特权项） |
| `POST` | `/api/datasources/{id}/update` | 更新数据源配置（仅管理员或所有者可编辑，他人私有返 `404`、公共共享返 `403`；`password` 为空则保留原密码；已被引用禁止变更 `engine` 返 `409`） |
| `POST` | `/api/datasources/{id}/delete` | 删除未被同步作业引用的数据源（仅管理员或所有者可删除） |
| `POST` | `/api/datasources/test` | 保存前临时测试数据源连接（携带 `existingDataSourceId` 仅管理员或所有者可复用密文，他人私有返 `404`、公共库返 `403`；非管理员不可提交 `trustedForLocalInfile: true`） |
| `POST` | `/api/datasources/databases` | 探查服务端可见数据库名列表（复用 `existingDataSourceId` 同源门控与所有权校验同 `/test`） |
| `POST` | `/api/datasources/{id}/test` | 测试已保存可见数据源在指定环境下的连通性（他人私有返 `404`） |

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

> 本分组全部端点均收紧为 **`RequireOperator`**（`Viewer` 访问返 `403`）。

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/datasources/{id}/tables` | 列出可见数据源下的所有表（他人私有库返 `404`） |
| `GET` | `/api/datasources/{id}/tables/{tableName}/schema` | 探查可见数据源单表完整列结构、主键顺序、自增属性与当前最大自增值（他人私有库返 `404`） |
| `POST` | `/api/datasources/{id}/query/schema` | 探查可见数据源上自定义只读 SQL 查询结果集的列定义与标准中间类型（零行扫描，请求体 `InspectQuerySchemaRequest { querySql, environmentKey? }`，返回 `TableSchemaResponse`；非法 SQL 返 `400`、`Viewer` 返 `403`、他人私有库返 `404`） |
| `POST` | `/api/schema/plan` | 对比源表（或 `sourceKind = "CustomSql"` 自定义只读 SQL 结果集）与目标表 DDL 预演（校验源库 `CanUseAsSource` 与目标库可见性，他人私有返 `404`） |
| `POST` | `/api/schema/apply` | 在目标库执行经确认的安全建表或增量 `ALTER TABLE` 计划（支持 `Table` 与 `CustomSql` 两种源模式；校验源库 `CanUseAsSource` 与目标库 **`CanUseAsTarget`**，对 `SharedReadOnly` 目标库返 `403`，他人私有返 `404`，破坏性差异返 `409`） |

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

### 3.4 同步作业、共享授权与多表编排 (`/api/jobs`)

> `SyncJobSummaryResponse` / `SyncJobDetailResponse` 包含 `ownerUserId`、`ownerUsername`、`ownerDisplayName`、`effectiveAccess`，以及按作业去重排序的轻量源/目标数据源引用列表 `sourceDataSources` 与 `targetDataSources`（`JobDataSourceRefResponse[]`，仅含非敏感元数据 `id`、`name`、`engine`、`ownerUserId`、`shareScope`，绝不含 `host`/`port`/`username`/`password`，单次批量投影零 N+1，支撑列表页多维数据源筛选）；`SyncJobDetailResponse.tasks` 为 `SyncTableTaskResponse[]`，内联只读快照 `sourceDataSourceName`、`sourceEngine`、`targetDataSourceName`、`targetEngine`，确保 `Viewer` 无需调 `/api/datasources` 即可完整展示作业详情。Cron `timeZoneId` 跨平台兼容 `UTC`/`Etc/UTC`、Windows 时区名与浏览器标准 IANA 时区名（如 `Asia/Shanghai`、`America/New_York`、`Europe/London`、`Asia/Tokyo`）。

| 方法 | 路由 | 权限要求 | 功能说明 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/jobs` | 已认证全角色 | 获取当前用户可见的同步作业摘要（管理员全量；运维看自有 + 被授权；`Viewer` 仅看被授权且 `effectiveAccess` 封顶为 `ReadOnly`） |
| `GET` | `/api/jobs/{id}` | 已认证全角色 | 获取可见作业完整配置与 `SyncTableTaskResponse[]`（越权访问他人作业返 `404`） |
| `POST` | `/api/jobs` | `RequireOperator` | 创建同步作业（绑定 `OwnerUserId = me`，逐表校验源库 `CanUseAsSource` 与目标库 `CanUseAsTarget`，`SharedReadOnly` 作目标返 `403`，他人私有返 `404`） |
| `POST` | `/api/jobs/{id}/update` | `RequireOperator`（Admin/Owner） | 更新同步作业及子表任务（共享成员返 `403`，不可见返 `404`，活跃运行返 `409`；复核全部源/目标数据源权限） |
| `POST` | `/api/jobs/{id}/enabled` | `RequireOperator`（Admin/Owner/Operate） | 快捷启停作业定时调度（仅 `ReadOnly` 返 `403`，不可见返 `404`） |
| `POST` | `/api/jobs/{id}/delete` | `RequireOperator`（Admin/Owner） | 删除无活跃运行的同步作业（共享成员返 `403`，不可见返 `404`） |
| `POST` | `/api/jobs/{id}/trigger` | `RequireOperator`（Admin/Owner/Operate） | 立即手动触发一次同步作业（支持 `?environmentKey=Test` 或可选 `TriggerJobRequest`，返 `202`） |
| `GET` | `/api/jobs/{id}/grants` | `RequireOperator`（Admin/Owner） | 查询该作业的成员共享授权清单 `SyncJobGrantResponse[]` |
| `POST` | `/api/jobs/{id}/grants` | `RequireOperator`（Admin/Owner） | 新增或更新成员共享授权 `UpsertJobGrantRequest { userId, permission }` -> `200 SyncJobGrantResponse`（禁授给 Admin/Owner、禁用用户或给 Viewer 授 `Operate` 返 `400`） |
| `POST` | `/api/jobs/{id}/grants/{userId}/delete` | `RequireOperator`（Admin/Owner） | 撤销指定成员对本作业的共享授权，返 `204 No Content` |
| `POST` | `/api/jobs/{id}/transfer-owner` | `RequireAdmin` | 移交单个作业所有权 `TransferOwnerRequest { targetUserId }` -> `200 SyncJobSummaryResponse`（目标须为启用 Admin/Operator） |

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
      "sourceKind": "Table",
      "sourceQuerySql": null,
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
> 注：更新作业（`POST /api/jobs/{id}/update`）时务必原样回传已有任务的 `id`（且 `resetWatermark: false`），否则后端将视作新任务而无法继承原有的 `lastWatermarkValue`。当 `sourceKind` 设为 `"CustomSql"` 时，需提供通过只读安全校验的 `sourceQuerySql`（仅允许单条 `SELECT` / `WITH` 查询，上限 `16384` 字符），`sourceTable` 可留空由后端自动生成 `"[SQL] {targetTable}"` 展示别名。

---

### 3.5 运行历史、实时进度与任务取消 (`/api/runs`)

| 方法 | 路由 | 权限要求 | 功能说明 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/runs` | 已认证全角色 | 分页查询当前用户可见作业范围内的运行历史（传入无权 `jobId` 筛选返回空页；支持 `?jobId=...&status=Running&page=1&pageSize=20`） |
| `GET` | `/api/runs/active-count` | 已认证全角色 | 仅统计当前用户可见作业范围内的排队/运行中活跃实例数，返回 `200 ActiveRunsCountResponse { activeRuns }` |
| `GET` | `/api/runs/{runId}` | 已认证全角色 | 查询单次可见运行的汇总指标与子表日志（越权访问不可见 `runId` 返 `404`） |
| `POST` | `/api/runs/{runId}/cancel` | `RequireOperator`（Admin/Owner/Operate） | 发送协作式取消信号（不可见返 `404`，仅 `ReadOnly` 返 `403`） |

---

### 3.6 身份认证与会话管理 (`/api/auth`)

| 方法 | 路由 | 权限要求 | 功能说明 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/auth/bootstrap-status` | 匿名 | 返回 `AuthBootstrapStatusResponse { isInitialized, sessionTimeoutHours, metadataProvider, isDatabaseConfigured, supportedMetadataProviders }`，供前端判断进入两步引导向导还是账号登录 |
| `POST` | `/api/auth/setup/test-database` | 匿名（初始化后返 `409`） | 校验结构化元数据库配置（`MetadataDatabaseSetupRequest`，拦截路径穿越与裸连接串返 `400`），实测目标库连通性并返回 `200 MetadataDatabaseTestResponse { isSuccess, provider, serverVersion, latencyMs, hasExistingUsers, errorMessage }`（错误经 `SecretRedactor` 脱敏）；系统已初始化时立即返回 `409 Conflict` 封堵 SSRF |
| `POST` | `/api/auth/setup` | 匿名（初始化后返 `409`） | 首次部署创建系统管理员（`SetupAdminRequest { username, displayName?, password, database? }`）；传入 `database` 时自动防劫持探测、建 9 表、加密落盘 `bootstrap.json`、热切换运行期元数据库并刷新调度器，同时认领存量未归属数据源（`SharedReadWrite`）与作业，返回立即在新库生效的 `201 AuthLoginResponse`；若当前库或目标库已存在用户返回 `409 Conflict` |
| `POST` | `/api/auth/login` | 匿名 | 用户名密码登录（`LoginRequest { username, password }`），返回 `200 AuthLoginResponse { accessToken, tokenType, expiresAtUtc, user }`；连续失败 5 次锁定 15 分钟返回 `429 Too Many Requests` |
| `POST` | `/api/auth/logout` | 已认证 | 立即吊销当前 Bearer 会话令牌，返回 `204 No Content` |
| `GET` | `/api/auth/me` | 已认证 | 返回当前登录用户的脱敏信息 `AuthUserResponse` |
| `POST` | `/api/auth/change-password` | 已认证 | 校验旧密码并更新密码，吊销该用户全部旧会话、置 `mustChangePassword = false` 并签发新 `200 AuthLoginResponse` |
| `GET` | `/api/auth/shareable-users` | `RequireOperator` | 返回可用于作业自助共享的已启用成员最小列表 `ShareableUserResponse[] { id, username, displayName, role }`（`Viewer` 返 `403`） |

---

### 3.7 用户账号、授权分配与资产过户 (`/api/users`)

> 本分组下全部端点均要求 **`RequireAdmin`** 策略（仅 `Admin` 角色可访问；`Operator` / `Viewer` 访问返回 `403 Forbidden` ProblemDetails）。`AuthUserResponse` 实时计算并返回防爆破锁定态 `isLockedOut`（`bool`）与 `lockoutEndUtc`（锁定有效期内为 UTC 时间，未锁定时省略），绝不包含 `passwordHash` 或失败计数。

| 方法 | 路由 | 功能说明 |
| :--- | :--- | :--- |
| `GET` | `/api/users` | 获取全部系统用户列表（返回 `AuthUserResponse[]`，含实时 `isLockedOut`/`lockoutEndUtc`，绝不包含 `passwordHash`） |
| `POST` | `/api/users` | 创建新用户（`CreateUserRequest`），用户名大小写不敏感唯一，返回 `201 AuthUserResponse` |
| `POST` | `/api/users/{id}/update` | 更新用户展示名、角色与启用状态；禁止管理员停用或降级自己，亦禁止禁用或降级最后一个启用 `Admin`（均返 `409`）；禁用时立即清除全部会话，重新启用时同步清理旧锁定态；将 `Operator` 降级为 `Viewer` 后其旧 `Operate` 授权实时按 `min(Role, Permission)` 封顶为只读 |
| `POST` | `/api/users/{id}/status` | 管理员快捷切换目标用户启用/停用状态（`SetUserEnabledRequest { isEnabled }` -> `200 AuthUserResponse`）；禁止自停与停用末管理员（`409`）；停用时立即删除 `AuthSessions` 中该用户全部活跃会话（在线即踢、登录返 `403`）；重新启用时同步清零 `FailedLoginAttempts` 与 `LockoutEndUtc` |
| `POST` | `/api/users/{id}/unlock` | 管理员一键解除连续登录失败触发的防爆破锁定（清零 `FailedLoginAttempts` 与 `LockoutEndUtc`），返回 `200 AuthUserResponse` |
| `POST` | `/api/users/{id}/reset-password` | 重置目标用户密码并立即吊销其全部会话，返回 `204 No Content` |
| `POST` | `/api/users/{id}/delete` | 删除目标用户并级联清理其会话与被授权的 `SyncJobGrants`（若名下仍持有数据源或同步作业返回 `409 Conflict` 提示先执行资产过户；禁止自删或删末管理员） |
| `GET` | `/api/users/{id}/grants` | 查询指定用户被授予的全部同步作业共享清单 `SyncJobGrantResponse[]` |
| `POST` | `/api/users/{id}/grants/sync` | 原子同步指定用户被授权作业列表 `SyncUserJobGrantsRequest { grants: [{ syncJobId, permission }] }` -> `200 SyncJobGrantResponse[]`（对 `Viewer` 拒绝 `Operate` 返 `400`） |
| `POST` | `/api/users/{id}/transfer-assets` | 单事务将指定用户名下全部数据源与作业一键过户给目标启用 `Admin`/`Operator`：`TransferUserAssetsRequest { targetUserId }` -> `200 TransferUserAssetsResponse { transferredDataSources, transferredJobs }` |

### 3.8 全局配置导入导出（仅 `Admin`）

| Method | Path | 描述 |
| :--- | :--- | :--- |
| `POST` | `/api/transfer/export` | 按勾选模块导出全局配置包 `TransferBundle`（格式版本 `v2`，永不含 `AuthSessions`）：`SecretMode = Omit`（无密码脱敏导出，明文 JSON、不含数据源密码、保留用户原 PBKDF2 哈希）；`SecretMode = PassphraseEncrypted`（口令整包二次加密，使用导出保护口令经 PBKDF2-SHA256 + AES-256-GCM 加密完整载荷写入 `encryptedPayload`，外层仅留元数据与各模块条数摘要 `payloadCounts`，零明文与零哈希暴露） |
| `POST` | `/api/transfer/preview` | 预检导入包（向后兼容 `v1`/`v2` 包；对整包加密包或旧版逐数据源加密包强制校验保护口令，返回各模块新建/覆盖/跳过统计及阻断错误，不修改数据库） |
| `POST` | `/api/transfer/import` | 单事务按拓扑顺序执行全局配置导入（保持原 GUID、所有导入作业强制置为未启用、数据源密码经目标机 `ICredentialProtector` 重新加密落库） |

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
