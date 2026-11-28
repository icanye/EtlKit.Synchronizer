# 五库底层驱动怪癖与自适应配方手册 (Five-DB Quirks Reference)

本文件是 `db-adapter-playbook` 的底层技术参考，汇总五种数据库在 `.NET 9` 下的连接白名单、读写陷阱、错误码处理与精确 SQL 配方。

---

## 1. `IConnectionStringGuard` 安全参数白名单与黑名单

所有连接串必须通过官方 `*ConnectionStringBuilder` 构造，**绝对禁止**拼接原始字符串或放行以下危险键：

| 引擎 | Builder 类型 | 强制拦截的高危键（黑名单示例） | 推荐默认安全底座 |
| :--- | :--- | :--- | :--- |
| **`SqlServer`** | `SqlConnectionStringBuilder` | `Integrated Security`, `Trusted_Connection`, `AttachDBFilename`, `Authentication` | `Encrypt = ctx.UseSsl`, `TrustServerCertificate = ctx.TrustServerCertificate`, `MultipleActiveResultSets = false` |
| **`MySql`** | `MySqlConnectionStringBuilder` | 未授权 `AllowLoadLocalInfile`, `ServerRsaPublicKeyFile`, `SslCa`/`SslCert`/`SslKey` 本地路径 | `CharacterSet = "utf8mb4"`, `AllowZeroDateTime = true`, `ConvertZeroDateTime = true`, `TreatTinyAsBoolean = false`, `AllowUserVariables = true`, `AllowLoadLocalInfile = ctx.TrustedForLocalInfile` |
| **`Doris`** (FE SQL) | `MySqlConnectionStringBuilder` | `AllowLoadLocalInfile` (始终 `false`) | 连接 FE 查询端口（默认 `9030`），`CharacterSet = "utf8mb4"` |
| **`Oracle`** | `OracleConnectionStringBuilder` | `TNS_ADMIN`, `Wallet_Location`, `DBA Privilege`, `Proxy User Id` | 使用 Easy Connect Plus `//{host}:{port}/{serviceName}` |
| **`Postgres`** | `NpgsqlConnectionStringBuilder` | `Passfile`, `SslCert`, `SslKey`, `RootCertificate`, `Options` 危险启动参数 | `Encoding = "UTF8"`, `Timezone = "UTC"`（或保持会话一致） |

---

## 2. SQL Server (`Microsoft.Data.SqlClient`) 关键细节

1. **`SqlBulkCopy.ColumnMappings` 区分大小写**：
   - 即便数据库使用 `CI_AS` 不区分大小写排序规则，`SqlBulkCopy` 客户端内部字典比对目标列名时仍然**严格区分大小写**。映射目标列名必须取自 `sys.columns` 探查出的真实列名。
2. **保留显式自增与 `NULL` 值**：
   - 构造选项必须包含：`SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock`（写影子表或临时表时开启 `TableLock` 走最小日志 Minimal Logging 提升吞吐）。
   - 开启 `EnableStreaming = true`，将 `RowBatch` 包装为轻量级 `DbDataReader` 喂给 `WriteToServerAsync(reader, ct)`。
3. **`IDENTITY_INSERT` 与 `DBCC CHECKIDENT` 顺序**：
   - 同一个 `SqlConnection` 会话同一时刻只能有一张表处于 `SET IDENTITY_INSERT ON` 状态，务必放在 `try { ... } finally { SET IDENTITY_INSERT ... OFF; }` 中。
   - `DBCC CHECKIDENT ('[s].[t]', RESEED, @max)` **不受事务回滚控制**，必须在事务 `CommitAsync` 成功之后单独执行。

---

## 3. MySQL (`MySqlConnector`) 关键细节

1. **连接级必设 `NO_AUTO_VALUE_ON_ZERO`**：
   - 打开写入连接后立即执行：
     ```sql
     SET SESSION sql_mode = CONCAT_WS(',', @@SESSION.sql_mode, 'NO_AUTO_VALUE_ON_ZERO');
     ```
   - 原因：没有该模式时，源表主键 `0` 会被 MySQL `INSERT` 和 `LOAD DATA` 当成自增占位符自动替换成新序列值，导致主键不一致！
2. **云 RDS `local_infile` 异常码即时捕获 (`3948` / `1148`)**：
   - 当 `TrustedForLocalInfile == true` 尝试 `MySqlBulkCopy` 时，除预先检查 `@@GLOBAL.local_infile` 外，必须捕获 `MySqlException ex when (ex.Number is 3948 or 1148)`，将数据源缓存降级为多行 `INSERT`，并对**当前内存中的同一 `RowBatch`** 立即重走多行参数化 `INSERT`。
3. **多行 `INSERT` 占位符与包大小分块**：
   - 单条语句最大行数：`maxRows = Math.Max(1, Math.Min(batch.RowCount, 60_000 / columnCount))`（留足安全余量避开 `65,535` `uint16` 占位符上限 Error `1390`）。
   - 单条语句最大估算字节：`Math.Min(4 * 1024 * 1024, maxAllowedPacket / 2)`（避开 Error `1153`）。
   - MySQL 8.0.20+ Upsert 推荐使用别名语法：`INSERT INTO \`t\` (...) VALUES (...) AS new_row ON DUPLICATE KEY UPDATE \`c1\` = new_row.\`c1\``（兼容 5.7 时可回退 `VALUES(\`c1\`)`）。

---

## 4. Apache Doris (MySQL 协议读 + HTTP Stream Load 写) 关键细节

1. **严禁逐行或小批 SQL `INSERT`**：高频小批 SQL `INSERT` 会在 BE 产生海量 Rowset 版本，迅速触发 `-235 Too many versions` 导致集群拒绝写入。所有数据写入优先走 HTTP `PUT /api/{db}/{table}/_stream_load`（注意 `merge_type` 仅允许 `APPEND`/`DELETE`/`MERGE`，**严禁发送 `UPSERT`**；对 `UNIQUE KEY` 表而言 `merge_type: APPEND` 即原生按主键幂等 Upsert）。
2. **`307` 重定向丢鉴权与 `StreamContent` 关流 Bug**：
   - 必须从 `IHttpClientFactory` 获取 `AllowAutoRedirect = false` 的 `"DorisStreamLoad"` 客户端。
   - **禁止使用 `StreamContent` 承载需要跨 `307` 跳转重发的载荷**：首次 `HttpRequestMessage.Dispose()` 会连带关闭内部 `Stream`。必须将 NDJSON 序列化进字节缓冲区并包装为 **`ReadOnlyMemoryContent`**。
3. **Docker / NAT / 远端防火墙 BE 端口不可达的四阶自适应回退**：
   - 向 FE `:8030` 发送带 `Expect: 100-continue` 的 `PUT` 后，解析 `307` 响应头 `Location: http://{beHost}:{bePort}/...`。
   - 先查 `BeHostMap`；若远端 FE 返回 `127.0.0.1:8040`（单机 `priority_networks=127.0.0.1`），安全护栏严禁发往客户端本机回环，直接改写为 `http://{feHost}:{bePort}/...` 探测；其余情况先校验非云元数据 SSRF 地址（拒绝 `169.254.169.254`），以 `1.5s` 超时探测 `beHost:bePort`，失败后改写 `feHost:bePort` 并携带**同一确定性 `label`** 重发。
   - **防火墙未开放 BE `:8040` 的兜底回退**：若直连与 `feHost:bePort` 探测均因网络超时/拒绝失败，`DorisStreamLoadClient` 抛出 `DorisBeUnreachableException`，由 `DorisTargetWriter` 缓存 10 分钟并无缝切换至 FE MySQL 协议（`:9030`）大块多行 `INSERT INTO ... WITH LABEL ... VALUES`（每条最多 5,000 行且 ≤ 2 MiB，与 Stream Load 保持相近的低 Rowset 版本数与确定性标签幂等）。
   - **DI 构造函数二义性避坑**：`DorisStreamLoadClient` 同时提供生产用 `IHttpClientFactory` 构造函数与单元测试用 `HttpClient` 构造函数；在 `EngineServiceCollectionExtensions` 中必须使用显式工厂委托 `services.AddSingleton<DorisStreamLoadClient>(sp => new DorisStreamLoadClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ILogger<DorisStreamLoadClient>>()))` 注册，切勿仅靠 `[ActivatorUtilitiesConstructor]` 搭配 `AddSingleton<DorisStreamLoadClient>()`（`ServiceProvider` 校验会因 `AddHttpClient` 同时注册了 `HttpClient` 而报构造二义性异常）。
4. **HTTP `200 OK` 假阳性校验**：
   - 反序列化返回 JSON，检查 `Status`：
     - `"Success"` -> 核对 `NumberFilteredRows`；
     - `"Label Already Exists"` 且 `ExistingJobStatus == "FINISHED"` -> 幂等跳过视为成功；
     - `"Fail"` / `"Publish Timeout"` -> 读取 `Message` 并在安全前提下抓取 `ErrorURL` 前 `8 KB` 文本记入 `DiagnosticExcerpt` 后抛出异常。
5. **DDL 三大硬约束**：
   - `UNIQUE KEY(...)` 所有键列必须排在 `CREATE TABLE` 列列表最前面且顺序一致；
   - 字符串宽度在 Doris 中按 **UTF-8 字节**计算（字符长度 `N` 映射为 `VARCHAR(min(65533, N * 3))`，超长非键列用 `STRING`，键列封顶 `VARCHAR(255)`）；
   - 通过 `SHOW BACKENDS` 统计存活 BE 节点数，设置 `"replication_num" = "min(3, aliveBeCount)"`；自增主键用 `BIGINT NOT NULL AUTO_INCREMENT(<sourceMaxId + 1>)`。

---

## 5. Oracle (`Oracle.ManagedDataAccess.Core`) 关键细节

1. **为什么默认使用 `ArrayBindCount` 而非 `OracleBulkCopy`**：
   - ODP.NET Core 至今未提供异步 `OracleBulkCopy.WriteToServerAsync`，且 Direct-Path Load 无法参与外部事务、对并发锁侵入重。
   - 使用 `cmd.ArrayBindCount = batch.RowCount`，为每列构造强类型数组参数（`object?[]` / `int[]` / `string?[]`）并调用 `await cmd.ExecuteNonQueryAsync(ct)`，天然全异步、支持 `INSERT` 与 `MERGE INTO` 且完全受 `OracleTransaction` 保护。
2. **自增主键 `ORA-32795` 防护与高水位校准**：
   - 建表统一使用 `GENERATED BY DEFAULT AS IDENTITY`；若既有目标表为 `GENERATED ALWAYS`，同步前先 `ALTER TABLE "S"."T" MODIFY ("ID" GENERATED BY DEFAULT AS IDENTITY)`。
   - 提交后校准：`ALTER TABLE "S"."T" MODIFY ("ID" GENERATED BY DEFAULT AS IDENTITY (START WITH LIMIT VALUE))`。
3. **空字符串 `"" == NULL` 与 `VARCHAR2(N CHAR)`**：
   - 建表显式使用字符语义 `VARCHAR2(N CHAR)`（`N > 1000` 升级为 `CLOB`），避免 UTF-8 多字节中文撑爆默认 `BYTE` 长度。
   - 严格按 `OracleEmptyStringPolicy` 处理源端 `""` 落入非空列的情况。

---

## 6. PostgreSQL (`Npgsql`) 关键细节

1. **`NpgsqlBinaryImporter` 严格类型匹配**：
   - 开启 `await using var importer = await conn.BeginBinaryImportAsync(copySql, ct);`。
   - 对每一列值：若 `val is null or DBNull` **必须调用 `await importer.WriteNullAsync(ct)`**；非空值必须按目标列精确的 `NpgsqlDbType` 写入（并在写入前将整数/浮点数转换至精确匹配的 CLR 类型，如目标 `int8` 而源值为 `int` 时先 `Convert.ToInt64`），最后调用 `await importer.CompleteAsync(ct)`（若未调用 `CompleteAsync` 即 `Dispose`，Postgres 会自动回滚本次 `COPY`）。
2. **`\0` 字节与 `DateTimeKind`**：
   - 任何含 `\0` 的字符串传入 Postgres 均会触发 `22021` 编码错误，由 `RowNormalizer` 统一剔除。
   - `NpgsqlDbType.TimestampTz` 仅接受 `DateTimeKind.Utc`；`NpgsqlDbType.Timestamp` 仅接受 `DateTimeKind.Unspecified`。
3. **三参数 `setval` 空表安全重置**：
   ```sql
   SELECT setval(
       pg_get_serial_sequence('"schema"."table"', 'id'),
       COALESCE((SELECT MAX("id") FROM "schema"."table"), 1),
       (SELECT MAX("id") IS NOT NULL FROM "schema"."table")
   );
   ```
   绝不使用二参数 `setval(seq, COALESCE(MAX(id), 0))`，因为空表传入 `0` 会触发 `MINVALUE 1` 越界异常（`22023`）。
4. **系统目录探查两大陷阱（`42P08` 与 `int2vector` 0 起始下标）**：
   - `GetTablesAsync` 中可空 `@schema` 参数必须显式指定 `NpgsqlDbType.Text`（`cmd.Parameters.Add("@schema", NpgsqlDbType.Text).Value = (object?)filterSchema ?? DBNull.Value`），否则传入 `DBNull.Value` 时 PostgreSQL 无法推断 `(@schema IS NULL OR ...)` 的参数类型并抛出 `42P08: could not determine data type of parameter $1`。
   - `pg_catalog.pg_index.indkey` 是 **0 起始下标**的 `int2vector`，直接 `array_position(i.indkey, a.attnum)` 会导致第一主键列返回 `0` 而被误判为非主键；必须使用 `CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)` 保证严格的 1 起始主键序号。
