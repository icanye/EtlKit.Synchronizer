using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace EtlKit.Synchronizer.Engine.Adapters.Doris;

/// <summary>
/// Apache Doris 数据库方言元数据探查器与同构/异构建表 DDL 生成器（经 FE MySQL 协议端口 <c>:9030</c> 通信）。
/// 自动处理 <c>SHOW BACKENDS</c> 存活副本数自适应、<c>UNIQUE KEY</c> 键列强制前置、UTF-8 字节长度放大及自增起始种子预置。
/// </summary>
public sealed class DorisSchemaProvider : IDbDialectSchemaProvider
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<DorisSchemaProvider> _logger;

    /// <summary>
    /// 初始化 <see cref="DorisSchemaProvider"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">连接串安全构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public DorisSchemaProvider(
        IConnectionStringGuard connectionStringGuard,
        ILogger<DorisSchemaProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前提供程序对应的数据库引擎（<see cref="DbEngine.Doris"/>）。</summary>
    public DbEngine Engine => DbEngine.Doris;

    /// <summary>
    /// 使用 Doris 反引号规则安全转义标识符。
    /// </summary>
    /// <param name="identifier">待转义的库名、表名或列名。</param>
    /// <returns>反引号包裹的标识符。</returns>
    public string QuoteIdentifier(string identifier)
    {
        ValidateIdentifier(identifier);
        return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
    }

    /// <summary>
    /// 格式化可选带库名前缀的 Doris 表引用。
    /// </summary>
    /// <param name="schemaName">Doris 数据库名。</param>
    /// <param name="tableName">未转义的表名。</param>
    /// <returns>转义后的表名引用。</returns>
    public string FormatTableName(string? schemaName, string tableName)
    {
        ValidateIdentifier(tableName);
        return string.IsNullOrWhiteSpace(schemaName)
            ? QuoteIdentifier(tableName)
            : $"{QuoteIdentifier(schemaName)}.{QuoteIdentifier(tableName)}";
    }

    /// <summary>列出当前 Apache Doris FE 上当前账号可见的数据库清单（过滤内部元数据库并剥离旧版集群前缀）。</summary>
    public async Task<IReadOnlyList<string>> GetDatabasesAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var conn = new MySqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand("SHOW DATABASES;", conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        };

        var databases = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0)) continue;
            string rawName = reader.GetString(0);
            // Doris 1.x/部分 2.x 集群返回 "default_cluster:db_name"，此处剥离集群前缀返回纯库名。
            int colonIdx = rawName.IndexOf(':');
            string name = colonIdx >= 0 ? rawName[(colonIdx + 1)..] : rawName;
            if (string.IsNullOrWhiteSpace(name) ||
                name.Equals("information_schema", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("__internal_schema", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            databases.Add(name);
        }

        databases.Sort(StringComparer.OrdinalIgnoreCase);
        return databases;
    }

    /// <summary>
    /// 测试 Doris FE MySQL 协议连接，并通过 <c>SHOW BACKENDS</c> 探测存活 BE 节点数与推荐副本数。
    /// </summary>
    public async Task<ConnectionTestResult> TestConnectionAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var sw = Stopwatch.StartNew();

        try
        {
            string connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
            await using var conn = new MySqlConnection(connStr);
            await conn.OpenAsync(ct);

            string version = conn.ServerVersion;
            await using (var verCmd = new MySqlCommand("SELECT VERSION();", conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds })
            {
                object? v = await verCmd.ExecuteScalarAsync(ct);
                if (v is not null and not DBNull)
                {
                    version = Convert.ToString(v, CultureInfo.InvariantCulture) ?? version;
                }
            }

            int aliveBeCount = await ProbeAliveBackendsOnOpenConnectionAsync(conn, connection.EffectiveCommandTimeoutSeconds, ct);
            int replicationNum = Math.Clamp(aliveBeCount, 1, 3);
            sw.Stop();

            return new ConnectionTestResult
            {
                IsSuccess = true,
                ServerVersion = version,
                LatencyMs = sw.ElapsedMilliseconds,
                Capabilities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["alive_be_count"] = aliveBeCount.ToString(CultureInfo.InvariantCulture),
                    ["recommended_replication_num"] = replicationNum.ToString(CultureInfo.InvariantCulture),
                    ["fe_http_port"] = connection.Options.Doris.FeHttpPort.ToString(CultureInfo.InvariantCulture),
                    ["be_http_port"] = connection.Options.Doris.BeHttpPort.ToString(CultureInfo.InvariantCulture)
                }
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            _logger.LogWarning("Doris 连接测试失败（数据源 {DataSource}）。", connection);
            return new ConnectionTestResult
            {
                IsSuccess = false,
                LatencyMs = sw.ElapsedMilliseconds,
                ErrorMessage = SanitizeError(ex.Message, connection.DecryptedPassword)
            };
        }
    }

    /// <summary>
    /// 列出指定 Doris 数据库下的所有用户表。
    /// </summary>
    public async Task<IReadOnlyList<TableSummary>> GetTablesAsync(
        ResolvedConnectionContext connection,
        string? schemaName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string effectiveDb = ResolveDatabaseName(connection, schemaName);

        string connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_COMMENT, TABLE_ROWS
            FROM information_schema.tables
            WHERE TABLE_SCHEMA = @schema AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME ASC;
            """;

        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        cmd.Parameters.AddWithValue("@schema", effectiveDb);

        var list = new List<TableSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string db = reader.GetString(0);
            string tbl = reader.GetString(1);
            string? comment = reader.IsDBNull(2) ? null : reader.GetString(2);
            long? rows = reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);
            list.Add(new TableSummary(db, tbl, string.IsNullOrWhiteSpace(comment) ? null : comment, rows));
        }

        return list;
    }

    /// <summary>
    /// 探查指定 Doris 表的列类型、<c>UNIQUE KEY</c> 主键列顺序、自增属性及原生建表 DDL。
    /// </summary>
    public async Task<TableSchema?> InspectTableSchemaAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ValidateIdentifier(tableName);
        string effectiveDb = ResolveDatabaseName(connection, schemaName);

        string connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        const string existsSql = """
            SELECT TABLE_COMMENT
            FROM information_schema.tables
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table AND TABLE_TYPE = 'BASE TABLE';
            """;

        string? tableComment;
        await using (var checkCmd = new MySqlCommand(existsSql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds })
        {
            checkCmd.Parameters.AddWithValue("@schema", effectiveDb);
            checkCmd.Parameters.AddWithValue("@table", tableName);
            object? existsObj = await checkCmd.ExecuteScalarAsync(ct);
            if (existsObj is null)
            {
                return null;
            }
            tableComment = existsObj is DBNull ? null : Convert.ToString(existsObj, CultureInfo.InvariantCulture);
        }

        string? nativeDdl = await TryFetchShowCreateTableAsync(conn, effectiveDb, tableName, connection.EffectiveCommandTimeoutSeconds, ct);
        // Doris 在 information_schema.KEY_COLUMN_USAGE 中通常不记录 UNIQUE KEY 模型，需从 SHOW CREATE TABLE 与 COLUMN_KEY 联合解析主键顺序
        var uniqueKeyOrdinals = ParseUniqueKeyOrdinalsFromDdl(nativeDdl);

        const string colSql = """
            SELECT
                COLUMN_NAME,
                ORDINAL_POSITION,
                COLUMN_TYPE,
                DATA_TYPE,
                CHARACTER_MAXIMUM_LENGTH,
                NUMERIC_PRECISION,
                NUMERIC_SCALE,
                DATETIME_PRECISION,
                IS_NULLABLE,
                COLUMN_KEY,
                EXTRA,
                COLUMN_DEFAULT,
                COLUMN_COMMENT
            FROM information_schema.columns
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
            ORDER BY ORDINAL_POSITION ASC;
            """;

        var columns = new List<ColumnSchema>();
        int fallbackPkOrdinal = 0;

        await using (var colCmd = new MySqlCommand(colSql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds })
        {
            colCmd.Parameters.AddWithValue("@schema", effectiveDb);
            colCmd.Parameters.AddWithValue("@table", tableName);

            await using var reader = await colCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                string colName = reader.GetString(0);
                int ordinal = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                string columnType = reader.IsDBNull(2) ? reader.GetString(3) : reader.GetString(2);
                string dataType = reader.GetString(3);
                long? rawLen = reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture);
                int? numPrecision = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);
                int? numScale = reader.IsDBNull(6) ? null : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture);
                int? dtPrecision = reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture);
                bool isNullable = string.Equals(reader.GetString(8), "YES", StringComparison.OrdinalIgnoreCase);
                string columnKey = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);
                string extra = reader.IsDBNull(10) ? string.Empty : reader.GetString(10);
                string? colDefault = reader.IsDBNull(11) ? null : Convert.ToString(reader.GetValue(11), CultureInfo.InvariantCulture);
                string? colComment = reader.IsDBNull(12) ? null : reader.GetString(12);

                int? pkOrdinal = null;
                if (uniqueKeyOrdinals.TryGetValue(colName, out int parsedOrd))
                {
                    pkOrdinal = parsedOrd;
                }
                else if (uniqueKeyOrdinals.Count == 0 &&
                         (string.Equals(columnKey, "UNI", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(columnKey, "PRI", StringComparison.OrdinalIgnoreCase)))
                {
                    pkOrdinal = ++fallbackPkOrdinal;
                }

                bool isAutoInc = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase)
                    || IsColumnAutoIncrementInDdl(nativeDdl, colName);

                int? maxLength = dataType.Equals("string", StringComparison.OrdinalIgnoreCase) || dataType.Equals("text", StringComparison.OrdinalIgnoreCase)
                    ? -1
                    : rawLen switch
                    {
                        null => null,
                        >= 65_533 => -1,
                        var v => (int)v
                    };

                columns.Add(new ColumnSchema
                {
                    Name = colName,
                    Ordinal = ordinal,
                    NativeType = columnType,
                    CanonicalType = MapDorisToCanonical(dataType, columnType),
                    MaxLength = maxLength,
                    Precision = numPrecision ?? dtPrecision,
                    Scale = numScale ?? dtPrecision,
                    IsNullable = isNullable,
                    IsPrimaryKey = pkOrdinal.HasValue,
                    PrimaryKeyOrdinal = pkOrdinal,
                    IsAutoIncrement = isAutoInc,
                    DefaultExpression = colDefault,
                    Comment = string.IsNullOrWhiteSpace(colComment) ? null : colComment
                });
            }
        }

        return new TableSchema
        {
            Engine = DbEngine.Doris,
            SchemaName = effectiveDb,
            TableName = tableName,
            Comment = string.IsNullOrWhiteSpace(tableComment) ? null : tableComment,
            Columns = columns,
            NativeCreateTableDdl = nativeDdl
        };
    }

    /// <summary>
    /// 探查 Apache Doris 自定义只读 SQL 查询结果集的列结构：
    /// 由于 Doris FE MySQL 协议部分版本不支持直接对原查询应用 <see cref="CommandBehavior.SchemaOnly"/> 截断，
    /// 统一包装为 <c>SELECT * FROM (...) AS `_etl_meta` WHERE 1 = 0</c>（同时兼容 CTE）以保证严格零行扫描并提取列元数据。
    /// </summary>
    public async Task<TableSchema> InspectQuerySchemaAsync(
        ResolvedConnectionContext connection,
        string querySql,
        string? virtualTableName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string normalizedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(querySql);

        string connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        string zeroRowMetaSql = $"SELECT * FROM (\n{normalizedSql}\n) AS `_etl_meta` WHERE 1 = 0";
        IReadOnlyList<DbColumn> dbColumns;

        await using (var cmd = new MySqlCommand(zeroRowMetaSql, conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        })
        await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false))
        {
            dbColumns = (await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false)).ToList();
        }

        if (dbColumns.Count == 0)
        {
            // 若个别 Doris FE 版本在 SchemaOnly 行为下未下发列定义，以普通零行模式再执行一次相同 WHERE 1 = 0 查询。
            await using var fallbackCmd = new MySqlCommand(zeroRowMetaSql, conn)
            {
                CommandTimeout = connection.EffectiveCommandTimeoutSeconds
            };
            await using var fallbackReader = await fallbackCmd.ExecuteReaderAsync(CommandBehavior.Default, ct).ConfigureAwait(false);
            dbColumns = (await fallbackReader.GetColumnSchemaAsync(ct).ConfigureAwait(false)).ToList();
        }

        return SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.Doris,
            dbColumns,
            virtualTableName ?? "custom_query",
            MapDbColumnToSchema);
    }

    private static ColumnSchema MapDbColumnToSchema(DbColumn col)
    {
        string columnType = (col.DataTypeName ?? string.Empty).Trim();
        int sepIdx = columnType.IndexOfAny(['(', ' ']);
        string baseDataType = sepIdx > 0 ? columnType[..sepIdx] : columnType;

        CanonicalDataType canonical = string.IsNullOrWhiteSpace(baseDataType)
            ? SqlDialectHelper.MapClrTypeToCanonicalType(col.DataType)
            : MapDorisToCanonical(baseDataType, columnType);

        int? maxLength = null;
        if (canonical is CanonicalDataType.String or CanonicalDataType.Bytes or CanonicalDataType.Json)
        {
            maxLength = baseDataType.Equals("string", StringComparison.OrdinalIgnoreCase) ||
                        baseDataType.Equals("text", StringComparison.OrdinalIgnoreCase)
                ? -1
                : col.ColumnSize switch
                {
                    null or <= 0 => null,
                    >= 65_533 => -1,
                    var v => v
                };
        }

        int? precision = col.NumericPrecision is > 0 ? col.NumericPrecision : null;
        int? scale = col.NumericScale is >= 0 and <= 38 ? col.NumericScale : null;

        return new ColumnSchema
        {
            Name = col.ColumnName ?? string.Empty,
            NativeType = string.IsNullOrWhiteSpace(columnType) ? canonical.ToString().ToLowerInvariant() : columnType,
            CanonicalType = canonical,
            MaxLength = maxLength,
            Precision = precision,
            Scale = scale,
            IsNullable = col.AllowDBNull ?? true
        };
    }

    /// <summary>
    /// 查询非空 Doris 表中指定自增列的最大值（空表返回 <see langword="null"/>）。
    /// </summary>
    public async Task<long?> GetMaxAutoIncrementValueAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        string autoIncrementColumn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string effectiveDb = ResolveDatabaseName(connection, schemaName);
        string sql = $"SELECT MAX({QuoteIdentifier(autoIncrementColumn)}) FROM {FormatTableName(effectiveDb, tableName)};";

        string connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        object? result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 生成 Doris 同构克隆建表语句：重写目标表名、修正自增起始种子，并根据目标集群 <c>SHOW BACKENDS</c> 自适应调整副本数。
    /// </summary>
    public async Task<string> GenerateHomogeneousCreateTableDdlAsync(
        ResolvedConnectionContext sourceConnection,
        ResolvedConnectionContext targetConnection,
        TableSchema sourceSchema,
        string? targetSchemaName,
        string targetTableName,
        long? autoIncrementSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceConnection);
        ArgumentNullException.ThrowIfNull(targetConnection);
        ArgumentNullException.ThrowIfNull(sourceSchema);
        ValidateIdentifier(targetTableName);

        string? rawDdl = sourceSchema.NativeCreateTableDdl;
        if (string.IsNullOrWhiteSpace(rawDdl) && !string.IsNullOrWhiteSpace(sourceConnection.Host))
        {
            try
            {
                string srcConnStr = _connectionStringGuard.BuildSafeConnectionString(sourceConnection);
                await using var srcConn = new MySqlConnection(srcConnStr);
                await srcConn.OpenAsync(ct);
                string srcDb = ResolveDatabaseName(sourceConnection, sourceSchema.SchemaName);
                rawDdl = await TryFetchShowCreateTableAsync(srcConn, srcDb, sourceSchema.TableName, sourceConnection.EffectiveCommandTimeoutSeconds, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "获取源端 Doris SHOW CREATE TABLE 失败，将回退至元数据重构 DDL。");
            }
        }

        if (string.IsNullOrWhiteSpace(rawDdl))
        {
            var fallbackSchema = new TableSchema
            {
                Engine = DbEngine.Doris,
                SchemaName = targetSchemaName,
                TableName = targetTableName,
                Comment = sourceSchema.Comment,
                Columns = sourceSchema.Columns
            };
            return await GenerateHeterogeneousCreateTableDdlAsync(targetConnection, fallbackSchema, OracleEmptyStringPolicy.RelaxColumnNullability, autoIncrementSeed, ct);
        }

        int replicationNum = await ProbeReplicationNumSafeAsync(targetConnection, ct);
        string formattedTarget = FormatTableName(targetSchemaName, targetTableName);

        string rewritten = Regex.Replace(
            rawDdl,
            @"^\s*CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:`(?:[^`]|``)+`\.)?`(?:[^`]|``)+`",
            $"CREATE TABLE IF NOT EXISTS {formattedTarget}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // 自适应重写 Doris 1.x/2.x/3.x 的 replication_num 与 replication_allocation 副本配置，避免单节点 Docker 建表报副本不足错误
        rewritten = RewriteDorisReplicationProperties(rewritten, replicationNum);

        if (autoIncrementSeed.HasValue && sourceSchema.AutoIncrementColumn is not null)
        {
            long safeSeed = Math.Max(1L, autoIncrementSeed.Value);
            rewritten = Regex.Replace(
                rewritten,
                @"\bAUTO_INCREMENT(?:\s*\(\s*\d+\s*\))?",
                $"AUTO_INCREMENT({safeSeed})",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return rewritten.EndsWith(';') ? rewritten : $"{rewritten};";
    }

    /// <summary>
    /// 生成跨库异构目标 Doris 建表语句：
    /// 强制将所有 <c>UNIQUE KEY</c> 主键列提至列定义最前方，键列字符串收敛为 <c>VARCHAR(255)</c>，
    /// 非键列 <c>VARCHAR(N)</c> 按 UTF-8 三倍字节扩宽至 <c>VARCHAR(min(65533, N*3))</c> 或 <c>STRING</c>，
    /// 自增列生成 <c>BIGINT NOT NULL AUTO_INCREMENT(seed)</c>，并按存活 BE 数设置 <c>replication_num</c>。
    /// </summary>
    public async Task<string> GenerateHeterogeneousCreateTableDdlAsync(
        ResolvedConnectionContext targetConnection,
        TableSchema targetSchema,
        OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability,
        long? autoIncrementSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetConnection);
        ArgumentNullException.ThrowIfNull(targetSchema);

        int replicationNum = await ProbeReplicationNumSafeAsync(targetConnection, ct);
        return BuildHeterogeneousCreateTableDdl(targetConnection, targetSchema, replicationNum, autoIncrementSeed);
    }

    /// <summary>
    /// 对比期望目标表与现有 Doris 目标表结构，仅放行新增非键列与安全扩宽非键字符串列，拦截一切键列变更与缩窄操作。
    /// </summary>
    public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema)
    {
        ArgumentNullException.ThrowIfNull(desiredTargetSchema);
        ArgumentNullException.ThrowIfNull(existingTargetSchema);

        var diffs = new List<SchemaDiffItem>();
        string formattedTable = FormatTableName(existingTargetSchema.SchemaName, existingTargetSchema.TableName);

        var desiredKeys = desiredTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        var existingKeys = existingTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        if (desiredKeys.Count > 0 && !desiredKeys.SequenceEqual(existingKeys, StringComparer.OrdinalIgnoreCase))
        {
            diffs.Add(new SchemaDiffItem
            {
                DiffType = SchemaDiffType.PrimaryKeyMismatch,
                IsDestructive = true,
                Description = $"Doris 目标表 UNIQUE KEY 列 [{string.Join(", ", existingKeys)}] 与期望键列 [{string.Join(", ", desiredKeys)}] 不一致。"
            });
        }

        // 若源端本身即为 Doris（同构同步），desired.MaxLength 已是 UTF-8 字节长度，禁止再次 ×3 膨胀
        bool sourceIsDoris = (desiredTargetSchema.SourceEngine ?? desiredTargetSchema.Engine) == DbEngine.Doris;

        var existingMap = existingTargetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var desiredSet = new HashSet<string>(desiredTargetSchema.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var desired in desiredTargetSchema.Columns)
        {
            if (!existingMap.TryGetValue(desired.Name, out var existing))
            {
                if (desired.IsPrimaryKey)
                {
                    diffs.Add(new SchemaDiffItem
                    {
                        DiffType = SchemaDiffType.KeyColumnAlteration,
                        ColumnName = desired.Name,
                        IsDestructive = true,
                        Description = $"Doris 不支持向已存在的表动态追加新的 UNIQUE KEY 主键列 '{desired.Name}'。"
                    });
                    continue;
                }

                string dorisType = MapCanonicalToDorisType(desired, isKeyColumn: false, autoIncrementSeed: null, sourceMaxLengthIsUtf8Bytes: sourceIsDoris);
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.AddColumn,
                    ColumnName = desired.Name,
                    IsDestructive = false,
                    Description = $"新增 Doris 非键列 '{desired.Name}' ({dorisType})。",
                    SqlStatement = $"ALTER TABLE {formattedTable} ADD COLUMN {QuoteIdentifier(desired.Name)} {dorisType} NULL;"
                });
                continue;
            }

            EvaluateDorisColumnDiff(formattedTable, desired, existing, sourceIsDoris, diffs);
        }

        foreach (var existing in existingTargetSchema.Columns)
        {
            if (!desiredSet.Contains(existing.Name))
            {
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.DropColumn,
                    ColumnName = existing.Name,
                    IsDestructive = true,
                    Description = $"Doris 目标表存在多余列 '{existing.Name}'，已阻止破坏性自动删列。"
                });
            }
        }

        return diffs;
    }

    private string BuildHeterogeneousCreateTableDdl(
        ResolvedConnectionContext targetConnection,
        TableSchema targetSchema,
        int replicationNum,
        long? autoIncrementSeed)
    {
        if (targetSchema.Columns.Count == 0)
        {
            throw new InvalidOperationException($"目标表 '{targetSchema.TableName}' 至少需要包含一列。");
        }

        string? effectiveDb = !string.IsNullOrWhiteSpace(targetSchema.SchemaName)
            ? targetSchema.SchemaName
            : (!string.IsNullOrWhiteSpace(targetConnection.DefaultSchema) ? targetConnection.DefaultSchema : targetConnection.DatabaseName);
        string formattedTable = FormatTableName(effectiveDb, targetSchema.TableName);

        var pkColumns = targetSchema.PrimaryKeyColumns;
        bool hasUniqueKeys = pkColumns.Count > 0;

        // 铁律：Doris 要求所有 UNIQUE KEY / DUPLICATE KEY 列必须严格排在 CREATE TABLE 列定义最前面且顺序完全一致！
        // Stream Load 采用 NDJSON 按列名映射写入，因此物理列顺序前置不会影响上游列顺序。
        List<ColumnSchema> keyColumns = hasUniqueKeys
            ? pkColumns.ToList()
            : SelectDuplicateKeyColumns(targetSchema.Columns);

        var keyNameSet = new HashSet<string>(keyColumns.Select(k => k.Name), StringComparer.OrdinalIgnoreCase);
        var orderedColumns = new List<ColumnSchema>(targetSchema.Columns.Count);
        orderedColumns.AddRange(keyColumns);
        orderedColumns.AddRange(targetSchema.Columns.Where(c => !keyNameSet.Contains(c.Name)));

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {formattedTable} (");

        bool sourceIsDoris = targetSchema.SourceEngine == DbEngine.Doris;
        var colLines = new List<string>(orderedColumns.Count);
        foreach (var col in orderedColumns)
        {
            bool isKey = keyNameSet.Contains(col.Name);
            string dorisType = MapCanonicalToDorisType(col, isKey, autoIncrementSeed, sourceMaxLengthIsUtf8Bytes: sourceIsDoris);
            bool forceNotNull = col.IsAutoIncrement || (hasUniqueKeys && isKey);
            string nullClause = (!forceNotNull && col.IsNullable) ? "NULL" : "NOT NULL";
            string autoIncClause = BuildAutoIncrementClause(col, autoIncrementSeed);

            colLines.Add($"    {QuoteIdentifier(col.Name)} {dorisType} {nullClause}{autoIncClause}");
        }

        sb.AppendLine(string.Join(",\n", colLines));
        sb.AppendLine(")");

        string quotedKeyList = string.Join(", ", keyColumns.Select(k => QuoteIdentifier(k.Name)));
        sb.AppendLine(hasUniqueKeys
            ? $"UNIQUE KEY({quotedKeyList})"
            : $"DUPLICATE KEY({quotedKeyList})");

        sb.AppendLine($"DISTRIBUTED BY HASH({quotedKeyList}) BUCKETS AUTO");
        sb.AppendLine("PROPERTIES (");
        sb.AppendLine($"    \"replication_num\" = \"{Math.Clamp(replicationNum, 1, 3)}\"");
        sb.Append(");");

        return sb.ToString();
    }

    private void EvaluateDorisColumnDiff(
        string formattedTable,
        ColumnSchema desired,
        ColumnSchema existing,
        bool sourceIsDoris,
        List<SchemaDiffItem> diffs)
    {
        if (desired.CanonicalType == CanonicalDataType.String && existing.CanonicalType == CanonicalDataType.String)
        {
            int desiredBytes = ComputeDesiredDorisStringByteLength(desired, existing.IsPrimaryKey, sourceIsDoris);
            int existingBytes = existing.MaxLength is null or <= 0 ? int.MaxValue : existing.MaxLength.Value;

            // 仅当目标字符串列容量窄于源端所需字节宽度时才需扩宽或阻断；目标更宽（desiredBytes < existingBytes）属于完全安全场景，不得误判缩窄
            if (desiredBytes > existingBytes)
            {
                if (existing.IsPrimaryKey)
                {
                    diffs.Add(new SchemaDiffItem
                    {
                        DiffType = SchemaDiffType.KeyColumnAlteration,
                        ColumnName = desired.Name,
                        IsDestructive = true,
                        Description = $"Doris UNIQUE KEY 列 '{desired.Name}' 不允许自动扩宽类型长度。"
                    });
                }
                else
                {
                    string widenedType = desiredBytes == int.MaxValue ? "STRING" : $"VARCHAR({desiredBytes})";
                    string nullClause = existing.IsNullable ? "NULL" : "NOT NULL";
                    diffs.Add(new SchemaDiffItem
                    {
                        DiffType = SchemaDiffType.WidenColumn,
                        ColumnName = desired.Name,
                        IsDestructive = false,
                        Description = $"安全扩宽 Doris 非键字符串列 '{desired.Name}' 至 {widenedType}。",
                        SqlStatement = $"ALTER TABLE {formattedTable} MODIFY COLUMN {QuoteIdentifier(desired.Name)} {widenedType} {nullClause};"
                    });
                }
            }

            return;
        }

        // 统一复用 5x5 类型兼容性与 Decimal(p, s) 精度缩窄校验（兼容 DateTimeUtc->DateTimeUnspecified、Guid/TimeOnly/Bytes->String、Int16/Int32 AutoInc->Int64、Float/Double Key->Decimal、Int128->Decimal）
        if (!SqlDialectHelper.AreColumnsCompatibleWithoutNarrowing(desired, existing, DbEngine.Doris))
        {
            diffs.Add(new SchemaDiffItem
            {
                DiffType = existing.IsPrimaryKey ? SchemaDiffType.KeyColumnAlteration : SchemaDiffType.TypeNarrowingOrMismatch,
                ColumnName = desired.Name,
                IsDestructive = true,
                Description = $"Doris 列 '{desired.Name}' 类型不兼容或目标精度窄于源端（期望 {desired.CanonicalType}，现有 {existing.NativeType}）。"
            });
        }
    }

    private async Task<int> ProbeReplicationNumSafeAsync(ResolvedConnectionContext targetConnection, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetConnection.Host))
        {
            return 1;
        }

        try
        {
            string connStr = _connectionStringGuard.BuildSafeConnectionString(targetConnection);
            await using var conn = new MySqlConnection(connStr);
            await conn.OpenAsync(ct);
            int aliveCount = await ProbeAliveBackendsOnOpenConnectionAsync(conn, targetConnection.EffectiveCommandTimeoutSeconds, ct);
            return Math.Clamp(aliveCount, 1, 3);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 在离线 DDL 预览或无 ADMIN/NODE_PRIV 权限场景下安全回退为单副本，确保不阻断建表语句生成
            _logger.LogDebug(ex, "探测 Doris SHOW BACKENDS 失败，回退使用安全默认副本数 replication_num = 1。");
            return 1;
        }
    }

    private static async Task<int> ProbeAliveBackendsOnOpenConnectionAsync(
        MySqlConnection conn,
        int timeoutSeconds,
        CancellationToken ct)
    {
        try
        {
            await using var cmd = new MySqlCommand("SHOW BACKENDS;", conn) { CommandTimeout = timeoutSeconds };
            await using var reader = await cmd.ExecuteReaderAsync(ct);

            int aliveOrdinal = -1;
            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (string.Equals(reader.GetName(i), "Alive", StringComparison.OrdinalIgnoreCase))
                {
                    aliveOrdinal = i;
                    break;
                }
            }

            if (aliveOrdinal < 0)
            {
                return 1;
            }

            int aliveCount = 0;
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(aliveOrdinal))
                {
                    string val = Convert.ToString(reader.GetValue(aliveOrdinal), CultureInfo.InvariantCulture) ?? string.Empty;
                    if (val.Equals("true", StringComparison.OrdinalIgnoreCase) || val == "1")
                    {
                        aliveCount++;
                    }
                }
            }

            return Math.Max(1, aliveCount);
        }
        catch (MySqlException)
        {
            return 1;
        }
    }

    private async Task<string?> TryFetchShowCreateTableAsync(
        MySqlConnection conn,
        string dbName,
        string tableName,
        int timeoutSeconds,
        CancellationToken ct)
    {
        string sql = $"SHOW CREATE TABLE {FormatTableName(dbName, tableName)};";
        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct) && reader.FieldCount >= 2 && !reader.IsDBNull(1))
        {
            return reader.GetString(1);
        }
        return null;
    }

    private static Dictionary<string, int> ParseUniqueKeyOrdinalsFromDdl(string? ddl)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(ddl))
        {
            return result;
        }

        var match = Regex.Match(ddl, @"\bUNIQUE\s+KEY\s*\(([^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return result;
        }

        string inside = match.Groups[1].Value;
        int ord = 0;
        foreach (Match idMatch in Regex.Matches(inside, @"`((?:[^`]|``)+)`|([A-Za-z0-9_]+)"))
        {
            string colName = idMatch.Groups[1].Success
                ? idMatch.Groups[1].Value.Replace("``", "`", StringComparison.Ordinal)
                : idMatch.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(colName) && !result.ContainsKey(colName))
            {
                result[colName] = ++ord;
            }
        }

        return result;
    }

    private static bool IsColumnAutoIncrementInDdl(string? ddl, string columnName)
    {
        if (string.IsNullOrWhiteSpace(ddl)) return false;
        string escaped = Regex.Escape(columnName.Replace("`", "``", StringComparison.Ordinal));
        return Regex.IsMatch(ddl, $@"`{escaped}`[^\r\n,]*\bAUTO_INCREMENT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string RewriteDorisReplicationProperties(string ddl, int replicationNum)
    {
        int clamped = Math.Clamp(replicationNum, 1, 3);
        bool replaced = false;

        if (Regex.IsMatch(ddl, "\"replication_num\"\\s*=\\s*\"\\d+\"", RegexOptions.IgnoreCase))
        {
            ddl = Regex.Replace(ddl, "\"replication_num\"\\s*=\\s*\"\\d+\"", $"\"replication_num\" = \"{clamped}\"", RegexOptions.IgnoreCase);
            replaced = true;
        }

        if (Regex.IsMatch(ddl, "(\"replication_allocation\"\\s*=\\s*\"[^\"]*?:\\s*)\\d+(\")", RegexOptions.IgnoreCase))
        {
            ddl = Regex.Replace(ddl, "(\"replication_allocation\"\\s*=\\s*\"[^\"]*?:\\s*)\\d+(\")", $"${{1}}{clamped}${{2}}", RegexOptions.IgnoreCase);
            replaced = true;
        }

        if (!replaced && Regex.IsMatch(ddl, @"PROPERTIES\s*\(", RegexOptions.IgnoreCase))
        {
            ddl = Regex.Replace(
                ddl,
                @"PROPERTIES\s*\(",
                $"PROPERTIES (\n\"replication_num\" = \"{clamped}\",",
                RegexOptions.IgnoreCase);
        }

        return ddl;
    }

    private static List<ColumnSchema> SelectDuplicateKeyColumns(IReadOnlyList<ColumnSchema> columns)
    {
        // 无主键表（仅限 FullOverwrite）选用前 1~3 个可排序标量列作为 DUPLICATE KEY；避开 Doris 禁止做 Key 的浮点、JSON、二进制与超长文本
        var candidates = columns
            .Where(c => c.CanonicalType is CanonicalDataType.Int16 or CanonicalDataType.Int32 or CanonicalDataType.Int64
                or CanonicalDataType.Int128 or CanonicalDataType.DateOnly or CanonicalDataType.DateTimeUnspecified
                or CanonicalDataType.DateTimeUtc or CanonicalDataType.Guid or CanonicalDataType.Boolean
                || (c.CanonicalType == CanonicalDataType.String && c.MaxLength is > 0 and <= 255))
            .Take(3)
            .ToList();

        if (candidates.Count == 0)
        {
            candidates.Add(columns[0]);
        }

        return candidates;
    }

    private static string BuildAutoIncrementClause(ColumnSchema col, long? autoIncrementSeed)
    {
        if (!col.IsAutoIncrement)
        {
            return string.Empty;
        }

        // Doris 不支持 ALTER TABLE 重置自增序列，建表时按源表最大 ID 预置 AUTO_INCREMENT(seed)
        return autoIncrementSeed.HasValue
            ? $" AUTO_INCREMENT({Math.Max(1L, autoIncrementSeed.Value)})"
            : " AUTO_INCREMENT";
    }

    private static string MapCanonicalToDorisType(
        ColumnSchema col,
        bool isKeyColumn,
        long? autoIncrementSeed,
        bool sourceMaxLengthIsUtf8Bytes = false)
    {
        if (col.IsAutoIncrement)
        {
            // Doris 强制要求 AUTO_INCREMENT 列类型必须为 BIGINT NOT NULL
            return "BIGINT";
        }

        return col.CanonicalType switch
        {
            CanonicalDataType.Boolean => "BOOLEAN",
            CanonicalDataType.Int16 => "SMALLINT",
            CanonicalDataType.Int32 => "INT",
            CanonicalDataType.Int64 => "BIGINT",
            CanonicalDataType.Int128 => "LARGEINT",
            CanonicalDataType.Float => isKeyColumn ? "DECIMAL(38, 8)" : "FLOAT",
            CanonicalDataType.Double => isKeyColumn ? "DECIMAL(38, 10)" : "DOUBLE",
            CanonicalDataType.Decimal => $"DECIMAL({Math.Clamp(col.Precision ?? 28, 1, 38)}, {Math.Clamp(col.Scale ?? 6, 0, Math.Min(38, Math.Clamp(col.Precision ?? 28, 1, 38)))})",
            CanonicalDataType.String => FormatDorisStringType(col, isKeyColumn, sourceMaxLengthIsUtf8Bytes),
            CanonicalDataType.Bytes => isKeyColumn ? "VARCHAR(255)" : "STRING",
            CanonicalDataType.DateOnly => "DATE",
            CanonicalDataType.TimeOnly => "VARCHAR(32)",
            CanonicalDataType.DateTimeUnspecified or CanonicalDataType.DateTimeUtc => "DATETIME(6)",
            CanonicalDataType.Guid => "VARCHAR(36)",
            CanonicalDataType.Json => isKeyColumn ? "VARCHAR(255)" : "JSON",
            _ => isKeyColumn ? "VARCHAR(255)" : "STRING"
        };
    }

    private static string FormatDorisStringType(ColumnSchema col, bool isKeyColumn, bool sourceMaxLengthIsUtf8Bytes)
    {
        int byteLen = ComputeDesiredDorisStringByteLength(col, isKeyColumn, sourceMaxLengthIsUtf8Bytes);
        return byteLen == int.MaxValue ? "STRING" : $"VARCHAR({byteLen})";
    }

    private static int ComputeDesiredDorisStringByteLength(ColumnSchema col, bool isKeyColumn, bool sourceMaxLengthIsUtf8Bytes)
    {
        // Doris VARCHAR(N) 按 UTF-8 字节计量：
        // - 同构 Doris->Doris 源 MaxLength 已是字节长度，直接复用不再乘 3；
        // - 异构其他库->Doris 源 MaxLength 为字符数，按 3 字节/字符扩容（Key 列封顶 VARCHAR(255)，非 Key 超 65533 升级为 STRING）。
        long factor = sourceMaxLengthIsUtf8Bytes ? 1L : 3L;
        if (isKeyColumn)
        {
            return col.MaxLength is > 0
                ? (int)Math.Clamp((long)col.MaxLength.Value * factor, 1L, 255L)
                : 255;
        }

        if (col.MaxLength is null or <= 0)
        {
            return int.MaxValue;
        }

        long expandedBytes = (long)col.MaxLength.Value * factor;
        return expandedBytes <= 65_533L ? (int)expandedBytes : int.MaxValue;
    }

    private static CanonicalDataType MapDorisToCanonical(string dataType, string columnType) =>
        dataType.ToLowerInvariant() switch
        {
            "boolean" or "bool" => CanonicalDataType.Boolean,
            "tinyint" when columnType.StartsWith("tinyint(1)", StringComparison.OrdinalIgnoreCase) => CanonicalDataType.Boolean,
            "tinyint" or "smallint" => CanonicalDataType.Int16,
            "int" or "integer" => CanonicalDataType.Int32,
            "bigint" => CanonicalDataType.Int64,
            "largeint" => CanonicalDataType.Int128,
            "float" => CanonicalDataType.Float,
            "double" => CanonicalDataType.Double,
            "decimal" or "decimalv2" or "decimalv3" or "numeric" => CanonicalDataType.Decimal,
            "date" or "datev2" => CanonicalDataType.DateOnly,
            "datetime" or "datetimev2" => CanonicalDataType.DateTimeUnspecified,
            "json" or "jsonb" or "variant" => CanonicalDataType.Json,
            _ => CanonicalDataType.String
        };

    private static string ResolveDatabaseName(ResolvedConnectionContext connection, string? schemaOverride)
    {
        string db = !string.IsNullOrWhiteSpace(schemaOverride)
            ? schemaOverride
            : (!string.IsNullOrWhiteSpace(connection.DefaultSchema) ? connection.DefaultSchema : connection.DatabaseName);
        ValidateIdentifier(db);
        return db;
    }

    private static void ValidateIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"非法的 Doris 标识符: '{identifier}'。", nameof(identifier));
        }
    }

    private static string SanitizeError(string message, string secret) =>
        string.IsNullOrEmpty(secret) ? message : message.Replace(secret, "******", StringComparison.Ordinal);
}
