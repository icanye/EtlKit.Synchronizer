# EtlKit.Synchronizer

基于 **`.NET 9`** + **`EtlKit 2.1.0`** + **原生 `Microsoft.Extensions.DependencyInjection`** 构建的简洁、高吞吐跨数据库同步引擎与 OpenAPI 服务，支持 **SQL Server、MySQL、Apache Doris、Oracle、PostgreSQL** 五种数据库的任意 `5x5`（同构与异构）全量及增量互导。

---

## 核心特性

- **`5x5` 全矩阵数据库互导 + 自定义 SQL 同步**：以 `O(N)` 键控适配器架构（5 套 `IDbDialectSchemaProvider` + 5 套 `IDbSourceReader` + 5 套 `IDbTargetWriter`）覆盖全部 25 种源目组合，同时支持物理源表与自定义只读 SQL（`SELECT` / `WITH` CTE 多表联查）结果集零行探查、自动建表及增量水位线同步。
- **高吞吐有界内存流式管道**：基于开源 MIT 许可的 `EtlKit 2.1.0`（TPL Dataflow）传输定界 `RowBatch`，同时受**行数阈值**（支持 `1000` / `2000` / `5000` 等前端可配 `BatchSize`）与 **字节上限**（默认 `32 MB`）双重背压保护，杜绝大字段（`BLOB`/`CLOB`/`VARCHAR(MAX)`）引发的 OOM。
- **严格主键与自增键一致性**：全量覆盖、增量追加、增量 Upsert 全模式保留源库显式主键与自增列值（含 `ID = 0` 边界），并在同步完成后自动校准目标库自增高水位序列。
- **表结构同步与即时建表**：支持同构数据库无损原生 DDL 克隆、异构数据库 `5x5` 类型自适应建表，以及安全的增量列演进（`ADD COLUMN`）与破坏性变更熔断预览。
- **云数据库与容器网络自适应**：
  - **Apache Doris**：自动处理 FE `:8030` -> BE `:8040` 的 `307 Temporary Redirect` 鉴权保留、Docker/NAT 内网 IP `1.5s` 快速探测回退 `feHost`、确定性 `label` 幂等重试，以及基于 `SHOW BACKENDS` 的副本数自适应。
  - **云 MySQL (RDS)**：自动检测并捕获 `local_infile` 禁用异常（Error `3948` / `1148`），无缝降级至遵守 `65,535` 参数上限与包大小限制的多行参数化 `INSERT` / `ON DUPLICATE KEY UPDATE`。
- **五引擎元数据库与免重启初始化热切换**：平台自身 9 张元数据/认证/授权表支持 **SQLite（默认开箱即用，自动启用 WAL 模式）、PostgreSQL、MySQL、SQL Server、Oracle** 五种关系型数据库；首次部署向导支持结构化连接测试（`POST /api/auth/setup/test-database`，初始化后即 `409` 封堵）、加密落盘 `App_Data/bootstrap.json`、自动建 9 表及运行期免重启热切换。
- **前后端彻底解耦**：后端纯正 `Microsoft DI` + 原生调度编排器（`Cronos` + `Channel` + 分阶段 `Parallel.ForEachAsync` + `Polly`，无 `Elsa` 冗余依赖），通过 `.NET 9` 原生 OpenAPI 暴露完整控制面契约，供 Phase 2 独立 `Vue 3 (latest)` 前端调用。

---

## 目录结构（精简四层后端 + 独立前端规划）

```text
EtlKit.Synchronizer/
├── AGENTS.md                              # 工作区最高工程治理规范、安全与数据一致性护栏
├── README.md                              # 项目总览、快速启动与文档/技能导航
├── Directory.Build.props                  # 统一 net9.0、RollForward=LatestMajor 与编译属性
├── nuget.config                           # 显式声明 nuget.org 官方源
├── EtlKit.Synchronizer.sln                # .NET 解决方案文件
├── src/
│   ├── EtlKit.Synchronizer.Core/          # Layer 1: 领域枚举、配置/元数据模型、RowBatch 与核心接口
│   ├── EtlKit.Synchronizer.Engine/        # Layer 2: EtlKit 批次管道、RowNormalizer、Schema 同步与 5 库读写适配器
│   ├── EtlKit.Synchronizer.Infrastructure/# Layer 3: SQLite WAL 持久化、凭据加密、安全连接串卫士与原生调度编排器
│   └── EtlKit.Synchronizer.Api/           # Layer 4: RESTful OpenAPI 端点、Scalar 交互文档与宿主启动入口
├── tests/
│   └── EtlKit.Synchronizer.Tests/         # xUnit 单元与契约集成测试套件
├── docs/
│   ├── architecture.md                    # 四层架构、数据面/控制面边界、9 表元数据与行级权限模型及 DI 生命周期映射
│   ├── database-matrix.md                 # 五库驱动读写、主键/自增校准 SQL、DDL 映射与自适应回退全集
│   ├── openapi-contract.md                # OpenAPI 端点契约、原生 Bearer 认证/行级权限/作业授权、${VAR} 插值与 Vue 3 对接指南
│   └── frontend-design.md                 # Phase 2 独立前端控制台最终设计规格书（含接口映射、认证/RBAC 与 Stitch 原型清单）
├── .agents/
│   └── skills/                            # 随项目演进持续迭代的 Antigravity 活体工程技能 (Living Skills)
│       ├── db-adapter-playbook/           # 五库读写器与 Schema 适配器开发/排障手册
│       ├── backend-feature-evolution/     # 后端模型、管道、编排器与 OpenAPI 演进手册
│       └── vue3-frontend-blueprint/       # Phase 2 Vue 3 (latest) 前端脚手架与契约联调蓝图
└── web/                                   # Phase 2 独立前端控制台（Vue 3.5+ + TypeScript + Vite 6 + Pinia + Naive UI）
```

---

## 快速开始（构建、测试与运行）

本项目目标框架为 **`.NET 9` (`net9.0`)**，并在 `Directory.Build.props` 中配置了 `<RollForward>LatestMajor</RollForward>`，因此在仅安装 `.NET 9 SDK` 或更高版本（如 `.NET 10 SDK`）的机器上均可直接构建与运行，无需额外安装旧版运行时。

### 1. 还原与编译

```powershell
dotnet restore EtlKit.Synchronizer.sln
dotnet build EtlKit.Synchronizer.sln -c Release
```

### 2. 运行自动化测试

```powershell
dotnet test EtlKit.Synchronizer.sln -c Release --no-build
```

### 3. 启动后端 OpenAPI 服务

```powershell
dotnet run --project src/EtlKit.Synchronizer.Api/EtlKit.Synchronizer.Api.csproj
```

默认本地数据文件（SQLite WAL 元数据库 `synchronizer.db`、加密元数据库引导文件 `bootstrap.json` 与 DataProtection 密钥环）会自动初始化在应用数据目录 `App_Data/` 下，零外部依赖即可启动；也可在首次引导向导中免重启热切换至 PostgreSQL / MySQL / SQL Server / Oracle 元数据库。

### 4. 启动独立前端控制台（Phase 2 `web/`，需 Node.js `v22+`）

后端 API 启动后（默认 `http://localhost:54921`），在新终端运行前端开发服务（访问 `http://127.0.0.1:5173`，Vite 已自动代理 `/api`、`/openapi`、`/scalar`、`/health`）：

```powershell
cd web
npm install
npm run dev
```

常用前端契约同步与构建校验命令：

```powershell
npm run api:gen      # 从 http://localhost:54921/openapi/v1.json 重新生成 src/api/schema.d.ts
npm run type-check   # vue-tsc 严格类型检查
npm run build        # 类型检查 + Vite 生产构建
```

### 5. Docker 前后端合一镜像部署（内置 `wwwroot` 托管 + GHCR 自动构建）

仓库根目录提供了多阶段 [Dockerfile](Dockerfile)、[docker-compose.yml](docker-compose.yml) 与 GitHub Actions 自动构建流水线（`.github/workflows/docker-publish.yml`），会将 `web/dist` 内嵌至 `.NET 9` API 的 `wwwroot/` 目录，单容器即可同时提供 Web 控制台与 OpenAPI 服务：

```bash
docker run -d --name etlkit-synchronizer \
  -p 8080:8080 \
  -v $(pwd)/App_Data:/app/App_Data \
  ghcr.io/icanye/etlkit.synchronizer:latest
```

启动后直接访问 `http://localhost:8080` 进入首次 2 步安装向导（可选 SQLite / PostgreSQL / MySQL / SQL Server / Oracle 元数据库并创建管理员）；OpenAPI 文档与 Scalar 调试台位于 `http://localhost:8080/scalar/v1`。

---

## OpenAPI 契约与 Scalar 交互式调试台

服务启动后（`launchSettings.json` 默认监听 `http://localhost:54921` / `https://localhost:54920`，以控制台实际输出端口为准）：

| 入口名称 | 相对路径 | 用途说明 |
| :--- | :--- | :--- |
| **默认根入口（自动跳转）** | `/`、`/scalar`、`/swagger` | 自动重定向至 `/scalar/v1` 交互式 API 预览台（`launchSettings.json` 默认自动打开 `scalar/v1`） |
| **Scalar API 调试台** | `/scalar/v1` | 可视化浏览并在线调试环境、数据源、表结构预览、同步作业与运行日志接口 |
| **OpenAPI 3.x JSON** | `/openapi/v1.json` | 标准 OpenAPI 规范文档，供 Phase 2 `Vue 3` 前端自动生成 TypeScript 客户端 |
| **健康检查** | `/health` | 服务存活与 SQLite 元数据库就绪探针 |

---

## 设计文档与活体技能索引 (Living Docs & Skills)

> **演进原则**：任何涉及数据库适配器、核心编排或 API 契约的代码变更，必须在同一次提交中同步更新对应的文档与 `.agents/skills/` 技能包（详见 `AGENTS.md` 第 5 节）。

### 设计规格文档 (`docs/`)
- **工程护栏总纲**：`AGENTS.md` — 代码人类可读写规范、安全红线、数据一致性铁律与活体技能演进机制。
- **系统架构设计**：`docs/architecture.md` — 四层职责边界、`EtlKit` `RowBatch` 流式管道、分阶段并发编排器、SQLite 9 表（6 业务表 + 2 认证表 + 1 作业授权表）ER 图与 `Microsoft DI` 生命周期表。
- **五库工程矩阵**：`docs/database-matrix.md` — SQL Server / MySQL / Doris / Oracle / PostgreSQL 驱动机制、主键与自增高水位校准 SQL、同构/异构 DDL 规则及 Doris `307` / 云 MySQL 自适应算法。
- **OpenAPI 接口契约**：`docs/openapi-contract.md` — 认证、用户管理、行级数据所有权隔离、公共数据源共享与作业授权 REST 接口定义、`${VAR}` 环境变量插值、密码只写脱敏与 Phase 2 `Vue 3` 对接规范。
- **前端控制台设计规格**：`docs/frontend-design.md` — Phase 2 `Vue 3 + Naive UI` 最终前端规格、端到端数据流向、53 入口（51 OpenAPI 端点）1:1 覆盖矩阵（含认证、用户管理、行级数据权限、作业共享与自定义 SQL 查询同步）与 Google Stitch 终稿资产清单。

### 工作区活体技能 (`.agents/skills/`)
- **`db-adapter-playbook`** (`.agents/skills/db-adapter-playbook/SKILL.md` + `references/five-db-quirks.md`)：新增、修改或排查任意五库 `IDbSourceReader` / `IDbTargetWriter` / `IDbDialectSchemaProvider` 时的标准作业手册与驱动避坑清单。
- **`backend-feature-evolution`** (`.agents/skills/backend-feature-evolution/SKILL.md`)：演进 `Core` 模型、`EtlKit` 管道节点、EF Core SQLite 表结构、`ISyncJobOrchestrator` 调度及 `.NET 9` OpenAPI 端点的分步指南。
- **`vue3-frontend-blueprint`** (`.agents/skills/vue3-frontend-blueprint/SKILL.md`)：构建与演进 `web/` 目录下 `Vue 3 (latest)` + TypeScript + Vite + Pinia 前端控制台及 OpenAPI 强类型客户端生成的架构蓝图。
