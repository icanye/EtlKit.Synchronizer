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
3. **`IDENTITY_INSERT`、`DBCC CHECKIDENT` 与 `FullOverwrite` 约束保护**：
   - 同一个 `SqlConnection` 会话同一时刻只能有一张表处于 `SET IDENTITY_INSERT ON` 状态，务必放在 `try { ... } finally { try { SET IDENTITY_INSERT ... OFF; } catch { ... } }` 中，防止事务中止后 `finally` 抛次生异常覆盖 `MERGE` 根因异常。
   - `DBCC CHECKIDENT ('[s].[t]', RESEED, @max)` **不受事务回滚控制**，必须在事务 `CommitAsync` 成功之后单独执行。
   - `FullOverwrite` 执行 `SELECT TOP (0) * INTO` 不会复制 `DEFAULT` 约束与非主键二级索引，必须在置换上线前从 `sys.default_constraints` 与 `sys.indexes` 补全到影子表，并提前检查 `sys.foreign_keys` 拒绝被子表外键引用的表（避免 Error 3726）。
4. **增量水位线显式 `SqlDbType` 绑定**：
   - 严禁对 `DATETIME2`/`DATETIMEOFFSET`/`DATE` 使用 `AddWithValue("@watermark", DateTime)`（`SqlClient` 会降级为 3.33ms 精度的 `SqlDbType.DateTime` 导致重复拉取或永久漏数）；必须显式绑定 `SqlDbType.DateTime2` / `SqlDbType.DateTimeOffset` / `SqlDbType.Date` / `SqlDbType.Decimal`（`SqlDecimal`）。

---

## 3. MySQL (`MySqlConnector`) 关键细节

1. **连接级必设 `NO_AUTO_VALUE_ON_ZERO`**：
   - 打开写入连接后立即执行：
     ```sql
     SET SESSION sql_mode = CONCAT_WS(',', @@SESSION.sql_mode, 'NO_AUTO_VALUE_ON_ZERO');
     ```
   - 原因：没有该模式时，源表主键 `0` 会被 MySQL `INSERT` 和 `LOAD DATA` 当成自增占位符自动替换成新序列值，导致主键不一致！
2. **云 RDS `local_infile` 异常码即时捕获 (`3948` / `1148`) 与 `MySqlBulkCopy` 保留字/时区保护**：
   - 当 `TrustedForLocalInfile == true` 尝试 `MySqlBulkCopy` 时，`MySqlBulkCopyColumnMapping.DestinationColumn` 必须经过反引号转义（如 `` `order` ``）以防保留字触发 Error 1064；批次中的 `DateTimeOffset` 统一转为 UTC `DateTime`。
   - 除预先检查 `@@GLOBAL.local_infile` 外，必须捕获 `MySqlException ex when (ex.Number is 3948 or 1148)`，将数据源缓存降级为多行 `INSERT`，并对**当前内存中的同一 `RowBatch`** 立即重走多行参数化 `INSERT`。
3. **多行 `INSERT` 占位符、包大小分块与安全 `ADD COLUMN`**：
   - 单条语句最大行数：`maxRows = Math.Max(1, Math.Min(batch.RowCount, 60_000 / columnCount))`（留足安全余量避开 `65,535` `uint16` 占位符上限 Error `1390`）。
   - 单条语句最大估算字节：`Math.Min(4 * 1024 * 1024, maxAllowedPacket / 2)`（避开 Error `1153`）。
   - MySQL 8.0.20+ Upsert 推荐使用别名语法：`INSERT INTO \`t\` (...) VALUES (...) AS new_row ON DUPLICATE KEY UPDATE \`c1\` = new_row.\`c1\``（兼容 5.7 时可回退 `VALUES(\`c1\`)`）。
   - 增量加列 `ADD COLUMN` 若源列为 `NOT NULL` 且存在安全字面量默认值，必须完整拼接 `NOT NULL DEFAULT ...`；否则统一放宽为 `NULL`，绝不生成无 `DEFAULT` 的 `NOT NULL`。

---

## 4. Apache Doris (MySQL 协议读 + HTTP Stream Load 写) 关键细节

1. **严禁逐行或小批 SQL `INSERT`**：高频小批 SQL `INSERT` 会在 BE 产生海量 Rowset 版本，迅速触发 `-235 Too many versions` 导致集群拒绝写入。所有数据写入优先走 HTTP `PUT /api/{db}/{table}/_stream_load`（注意 `merge_type` 仅允许 `APPEND`/`DELETE`/`MERGE`，**严禁发送 `UPSERT`**；对 `UNIQUE KEY` 表而言 `merge_type: APPEND` 即原生按主键幂等 Upsert）。
2. **`307` 重定向丢鉴权、SSRF 防护与 `StreamContent` 关流 Bug**：
   - 必须从 `IHttpClientFactory` 获取 `AllowAutoRedirect = false` 的 `"DorisStreamLoad"` 客户端。
   - **禁止使用 `StreamContent` 承载需要跨 `307` 跳转重发的载荷**：首次 `HttpRequestMessage.Dispose()` 会连带关闭内部 `Stream`。必须将 NDJSON 序列化进字节缓冲区并包装为 **`ReadOnlyMemoryContent`**。
   - SSRF 校验必须先剥离 IPv6 方括号、将 IPv4-mapped IPv6（如 `[::ffff:169.254.169.254]`）通过 `MapToIPv4()` 还原为 IPv4，并拦截未指定地址 `0.0.0.0` / `::` 与云元数据地址；`BeHostMap` 解析显式 `:80` / `:443` 时禁止因 `Uri.IsDefaultPort == true` 而覆写为 `8040`。
3. **Docker / NAT / 远端防火墙 BE 端口不可达的 TCP 独立探测与四阶自适应回退**：
   - 向 FE `:8030` 发送带 `Expect: 100-continue` 的 `PUT` 后，解析 `307` 响应头 `Location: http://{beHost}:{bePort}/...`。
   - 先查 `BeHostMap`；若远端 FE 返回 `127.0.0.1:8040`（单机 `priority_networks=127.0.0.1`），安全护栏严禁发往客户端本机回环，直接改写为 `http://{feHost}:{bePort}/...`。
   - **TCP 探测与大载荷 PUT 解耦**：未命中路由缓存时先以 `TcpClient.ConnectAsync`（`1.5s` 超时）独立探测 `beHost:bePort`（失败再探测 `feHost:bePort`），确认端口可达后再使用完整的 `StreamLoadTimeoutSeconds`（`600s`）执行 HTTP PUT，严禁将 `1.5s/3s` 探测超时直接套在整批 PUT 上引发健康集群误降级或 `DUPLICATE KEY` 重复写。
   - **防火墙未开放 BE `:8040` 的兜底回退**：若直连与 `feHost:bePort` TCP 探测均不可达，`DorisStreamLoadClient` 抛出 `DorisBeUnreachableException`，由 `DorisTargetWriter` 缓存 10 分钟并无缝切换至 FE MySQL 协议（`:9030`）大块多行 `INSERT INTO ... WITH LABEL ... VALUES`（每条最多 5,000 行且 ≤ 2 MiB）。
   - **DI 构造函数二义性避坑**：`DorisStreamLoadClient` 同时提供生产用 `IHttpClientFactory` 构造函数与单元测试用 `HttpClient` 构造函数；在 `EngineServiceCollectionExtensions` 中必须使用显式工厂委托注册。
4. **两阶段提交（`_stream_load_2pc`）与 HTTP `200 OK` 假阳性校验**：
   - 当 `Doris.TwoPhaseCommit = true` 时，解析每批响应中的 `TxnId`，整表所有批次预提交完成后（且在 `FullOverwrite` 的 `REPLACE WITH TABLE` 之前）逐一调用 `PUT /api/{db}/{table}/_stream_load_2pc`（`txn_id`、`txn_operation: commit`）；任一批次或提交失败时对所有未提交 `TxnId` 发送 `txn_operation: abort`。
   - 反序列化返回 JSON，检查 `Status`：
     - `"Success"` -> 核对 `NumberFilteredRows`；
     - `"Label Already Exists"` 且 `ExistingJobStatus == "FINISHED"` -> 幂等跳过视为成功；
     - `"Fail"` / `"Publish Timeout"` -> 读取 `Message` 并在安全前提下抓取 `ErrorURL` 前 `8 KB` 文本记入 `DiagnosticExcerpt` 后抛出异常。
5. **DDL 硬约束与同构长度不膨胀**：
   - `UNIQUE KEY(...)` 所有键列必须排在 `CREATE TABLE` 列列表最前面且顺序一致；
   - 字符串宽度在 Doris 中按 **UTF-8 字节**计算：仅当源端非 Doris 时将字符长度 `N` 映射为 `VARCHAR(min(65533, N * 3))`（超长非键列用 `STRING`，键列封顶 `VARCHAR(255)`）；**同构 Doris -> Doris 时 `MaxLength` 已是字节长度，禁止再次 ×3 膨胀**；
   - 通过 `SHOW BACKENDS` 统计存活 BE 节点数，设置 `"replication_num" = "min(3, aliveBeCount)"`；自增主键用 `BIGINT NOT NULL AUTO_INCREMENT(<sourceMaxId + 1>)`。

---

## 5. Oracle (`Oracle.ManagedDataAccess.Core`) 关键细节

1. **为什么默认使用 `ArrayBindCount` 而非 `OracleBulkCopy`**：
   - ODP.NET Core 至今未提供异步 `OracleBulkCopy.WriteToServerAsync`，且 Direct-Path Load 无法参与外部事务、对并发锁侵入重。
   - 使用 `cmd.ArrayBindCount = batch.RowCount`，为每列构造强类型数组参数并调用 `await cmd.ExecuteNonQueryAsync(ct)`，天然全异步、支持 `INSERT` 与 `MERGE INTO` 且完全受 `OracleTransaction` 保护。
   - 向 `OracleDbType.Decimal` 列绑定超 28 位数字字符串 / `Int128` / `BigInteger` 时必须转为 `OracleDecimal.Parse(...)`，严禁直接绑 `string` 触发 ODP.NET `.NET decimal` 溢出。
2. **`FullOverwrite` 两阶段重命名保护**：
   - Oracle DDL 自动提交且无法回滚，严禁先 `DROP TABLE live PURGE`。必须执行 `ALTER TABLE live RENAME TO backup` -> `ALTER TABLE staging RENAME TO live`；第二步失败时以 `CancellationToken.None` 立即回滚 `backup -> live` 且绝不删除 `staging`；切换成功后以 `CancellationToken.None` 静默 `DROP TABLE backup PURGE`。
3. **自增主键 `ORA-32795` 防护、`NUMBER` 安全映射与同构 DDL 克隆**：
   - 建表统一使用 `GENERATED BY DEFAULT AS IDENTITY`；若既有目标表为 `GENERATED ALWAYS`，同步前先 `ALTER TABLE "S"."T" MODIFY ("ID" GENERATED BY DEFAULT AS IDENTITY)`；提交后校准 `START WITH LIMIT VALUE`。
   - `InspectTableSchemaAsync` 必须关联 `ALL_TABLES` 排除视图、优先精确大小写匹配防止 `"Orders"` / `"ORDERS"` 串表合并；`NUMBER(p, 0)` 映射收紧为 `<=4 -> Int16`、`<=9 -> Int32`、`<=18 -> Int64`、`>18 -> Decimal` 杜绝 `Convert.ToInt16/32/64` 溢出。
   - 同构 `NormalizeMetadataDdl` 使用正则强制替换目标表名、剥离具名约束前缀防止同 Schema 克隆触发 `ORA-02264` 并注入 `START WITH` 自增种子。
4. **空字符串 `"" == NULL` 与 `VARCHAR2(N CHAR)`**：
   - 建表显式使用字符语义 `VARCHAR2(N CHAR)`（`N > 1000` 升级为 `CLOB`），避免 UTF-8 多字节中文撑爆默认 `BYTE` 长度。
   - 严格按 `OracleEmptyStringPolicy` 处理源端 `""` 落入非空列的情况。

---

## 6. PostgreSQL (`Npgsql`) 关键细节

1. **`NpgsqlBinaryImporter` 严格类型匹配与跨库文本/Base64 兼容**：
   - 开启 `await using var importer = await conn.BeginBinaryImportAsync(copySql, ct);`。
   - 对每一列值：若 `val is null or DBNull` **必须调用 `await importer.WriteNullAsync(ct)`**；非空值必须按目标列精确的 `NpgsqlDbType` 写入（并对 `Bytea` 兼容 Base64/Hex 字符串，对 `Time`/`TimeTz` 兼容字符串/`TimeSpan`/`DateTimeOffset`），最后调用 `await importer.CompleteAsync(ct)`。
   - 读取 `timetz`（`time with time zone`）列时必须使用 `GetFieldValue<DateTimeOffset>` 而非 `GetFieldValue<TimeOnly>`。
   - `IncrementalUpsert` 临时表使用 `CREATE TEMP TABLE ... ON COMMIT DROP AS SELECT <mappedCols> FROM live WHERE FALSE;` 仅包含映射列，避免复制未映射列的 `NOT NULL` 约束却缺少默认值。
2. **`\0` 字节与 `DateTimeKind`**：
   - 任何含 `\0` 的字符串传入 Postgres 均会触发 `22021` 编码错误，由 `RowNormalizer` 统一剔除。
   - `NpgsqlDbType.TimestampTz` 仅接受 `DateTimeKind.Utc`；`NpgsqlDbType.Timestamp` 仅接受 `DateTimeKind.Unspecified`。
3. **三参数 `setval` 空表与 `ID = 0` 安全重置**：
   ```sql
   SELECT
       CASE WHEN MAX("id") IS NOT NULL AND MAX("id") >= 1 THEN setval(seq.seq_name, MAX("id")::bigint, true)
            ELSE setval(seq.seq_name, 1, false)
       END,
       MAX("id")::bigint
   FROM (SELECT pg_get_serial_sequence('"schema"."table"', 'id') AS seq_name) seq
   LEFT JOIN "schema"."table" ON TRUE
   WHERE seq.seq_name IS NOT NULL
   GROUP BY seq.seq_name;
   ```
   绝不对 `MAX(id) = 0` 或空表调用 `setval(seq, 0, true)`，否则会触发默认序列 `MINVALUE 1` 越界异常（`22023`）。
4. **系统目录探查两大陷阱（`42P08` 与 `int2vector` 0 起始下标）与 UTF-8 字节截断**：
   - `GetTablesAsync` 中可空 `@schema` 参数必须显式指定 `NpgsqlDbType.Text`，否则 `DBNull.Value` 会报 `42P08`。
   - `pg_catalog.pg_index.indkey` 是 **0 起始下标**的 `int2vector`，必须使用 `CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)` 保证严格的 1 起始主键序号。
   - 影子表名须按 UTF-8 字节预算（`<= 63` 字节）裁剪前缀，防止多字节中文表名被截断丢失 `__stg_` 随机后缀。
