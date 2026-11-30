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

namespace EtlKit.Synchronizer.Engine.Adapters.MySql;

/// <summary>
/// MySQL 数据库方言元数据探查器、标识符转义器及同构/异构 DDL 生成器。
/// 通过键控单例（<see cref="DbEngine.MySql"/>）注册，内部保持完全无状态。
/// </summary>
public sealed class MySqlSchemaProvider : IDbDialectSchemaProvider
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<MySqlSchemaProvider> _logger;

    /// <summary>
    /// 初始化 <see cref="MySqlSchemaProvider"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">连接串安全构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public MySqlSchemaProvider(
        IConnectionStringGuard connectionStringGuard,
        ILogger<MySqlSchemaProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前提供程序对应的数据库引擎（<see cref="DbEngine.MySql"/>）。</summary>
    public DbEngine Engine => DbEngine.MySql;

    /// <summary>
    /// 使用 MySQL 反引号安全转义单个 SQL 标识符，并将内部反引号翻倍转义。
    /// </summary>
    /// <param name="identifier">待转义的库名、表名或列名。</param>
    /// <returns>反引号包裹的安全标识符。</returns>
    public string QuoteIdentifier(string identifier)
    {
        ValidateIdentifier(identifier);
        return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
    }

    /// <summary>
    /// 格式化带库名前缀（可选）的 MySQL 表引用。
    /// </summary>
    /// <param name="schemaName">MySQL 数据库名（为空时仅输出表名）。</param>
    /// <param name="tableName">未转义的表名。</param>
    /// <returns>转义后的完整表引用。</returns>
    public string FormatTableName(string? schemaName, string tableName)
    {
        ValidateIdentifier(tableName);
        return string.IsNullOrWhiteSpace(schemaName)
            ? QuoteIdentifier(tableName)
            : $"{QuoteIdentifier(schemaName)}.{QuoteIdentifier(tableName)}";
    }

    /// <summary>列出当前 MySQL 实例中当前账号可见的用户数据库清单（过滤系统元数据库）。</summary>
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
            string name = reader.GetString(0);
            if (name.Equals("information_schema", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("performance_schema", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("sys", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("mysql", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            databases.Add(name);
        }

        databases.Sort(StringComparer.OrdinalIgnoreCase);
        return databases;
    }

    /// <summary>
    /// 测试 MySQL 连接可达性，并探测服务端版本、<c>local_infile</c> 与 <c>max_allowed_packet</c> 参数。
    /// </summary>
    /// <param name="connection">已解析的安全连接上下文。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>连接测试与能力探测结果。</returns>
    public async Task<ConnectionTestResult> TestConnectionAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var sw = Stopwatch.StartNew();

        try
        {
            var connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
            await using var conn = new MySqlConnection(connStr);
            await conn.OpenAsync(ct);

            await using var cmd = new MySqlCommand(
                "SELECT VERSION(), @@GLOBAL.local_infile, @@GLOBAL.max_allowed_packet;",
                conn)
            {
                CommandTimeout = connection.EffectiveCommandTimeoutSeconds
            };

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            string serverVersion = conn.ServerVersion;
            string localInfile = "0";
            string maxPacket = "0";

            if (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0)) serverVersion = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? serverVersion;
                if (!reader.IsDBNull(1)) localInfile = Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? "0";
                if (!reader.IsDBNull(2)) maxPacket = Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture) ?? "0";
            }

            sw.Stop();
            return new ConnectionTestResult
            {
                IsSuccess = true,
                ServerVersion = serverVersion,
                LatencyMs = sw.ElapsedMilliseconds,
                Capabilities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["local_infile"] = localInfile,
                    ["max_allowed_packet"] = maxPacket,
                    ["trusted_for_local_infile"] = connection.Options.TrustedForLocalInfile ? "true" : "false"
                }
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            _logger.LogWarning("MySQL 连接测试失败（数据源 {DataSource}）。", connection);
            return new ConnectionTestResult
            {
                IsSuccess = false,
                LatencyMs = sw.ElapsedMilliseconds,
                ErrorMessage = SanitizeError(ex.Message, connection.DecryptedPassword)
            };
        }
    }

    /// <summary>
    /// 列出指定 MySQL 数据库下的所有基础用户表（排除视图与系统库）。
    /// </summary>
    /// <param name="connection">已解析的连接上下文。</param>
    /// <param name="schemaName">可选数据库名覆盖。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表摘要列表。</returns>
    public async Task<IReadOnlyList<TableSummary>> GetTablesAsync(
        ResolvedConnectionContext connection,
        string? schemaName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string effectiveDb = ResolveDatabaseName(connection, schemaName);

        var connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_COMMENT, TABLE_ROWS
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @schema AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME ASC;
            """;

        await using var cmd = new MySqlCommand(sql, conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        };
        cmd.Parameters.AddWithValue("@schema", effectiveDb);

        var tables = new List<TableSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string db = reader.GetString(0);
            string name = reader.GetString(1);
            string? comment = reader.IsDBNull(2) ? null : reader.GetString(2);
            long? rows = reader.IsDBNull(3) ? null : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);
            tables.Add(new TableSummary(db, name, string.IsNullOrWhiteSpace(comment) ? null : comment, rows));
        }

        return tables;
    }

    /// <summary>
    /// 探查指定 MySQL 表的列定义、复合主键顺序、自增标识与原生建表语句。
    /// </summary>
    /// <param name="connection">已解析的连接上下文。</param>
    /// <param name="schemaName">可选数据库名覆盖。</param>
    /// <param name="tableName">未转义的表名。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若表存在则返回 <see cref="TableSchema"/>，否则返回 <see langword="null"/>。</returns>
    public async Task<TableSchema?> InspectTableSchemaAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ValidateIdentifier(tableName);
        string effectiveDb = ResolveDatabaseName(connection, schemaName);

        var connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        const string tableCheckSql = """
            SELECT TABLE_COMMENT
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table AND TABLE_TYPE = 'BASE TABLE';
            """;

        string? tableComment;
        await using (var checkCmd = new MySqlCommand(tableCheckSql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds })
        {
            checkCmd.Parameters.AddWithValue("@schema", effectiveDb);
            checkCmd.Parameters.AddWithValue("@table", tableName);
            var existsObj = await checkCmd.ExecuteScalarAsync(ct);
            if (existsObj is null)
            {
                return null;
            }
            tableComment = existsObj is DBNull ? null : Convert.ToString(existsObj, CultureInfo.InvariantCulture);
        }

        const string columnsSql = """
            SELECT
                c.COLUMN_NAME,
                c.ORDINAL_POSITION,
                c.COLUMN_TYPE,
                c.DATA_TYPE,
                c.CHARACTER_MAXIMUM_LENGTH,
                c.NUMERIC_PRECISION,
                c.NUMERIC_SCALE,
                c.DATETIME_PRECISION,
                c.IS_NULLABLE,
                c.EXTRA,
                c.COLUMN_DEFAULT,
                c.COLUMN_COMMENT,
                k.ORDINAL_POSITION AS PK_ORDINAL
            FROM information_schema.COLUMNS c
            LEFT JOIN information_schema.KEY_COLUMN_USAGE k
                ON k.TABLE_SCHEMA = c.TABLE_SCHEMA
               AND k.TABLE_NAME = c.TABLE_NAME
               AND k.COLUMN_NAME = c.COLUMN_NAME
               AND k.CONSTRAINT_NAME = 'PRIMARY'
            WHERE c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @table
            ORDER BY c.ORDINAL_POSITION ASC;
            """;

        var columns = new List<ColumnSchema>();
        await using (var colCmd = new MySqlCommand(columnsSql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds })
        {
            colCmd.Parameters.AddWithValue("@schema", effectiveDb);
            colCmd.Parameters.AddWithValue("@table", tableName);

            await using var reader = await colCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                string colName = reader.GetString(0);
                int ordinal = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                string columnType = reader.GetString(2);
                string dataType = reader.GetString(3);
                long? rawCharLen = reader.IsDBNull(4) ? null : Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture);
                int? numPrecision = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);
                int? numScale = reader.IsDBNull(6) ? null : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture);
                int? dtPrecision = reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture);
                bool isNullable = string.Equals(reader.GetString(8), "YES", StringComparison.OrdinalIgnoreCase);
                string extra = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);
                string? colDefault = reader.IsDBNull(10) ? null : Convert.ToString(reader.GetValue(10), CultureInfo.InvariantCulture);
                string? colComment = reader.IsDBNull(11) ? null : reader.GetString(11);
                int? pkOrdinal = reader.IsDBNull(12) ? null : Convert.ToInt32(reader.GetValue(12), CultureInfo.InvariantCulture);

                int? maxLength = rawCharLen switch
                {
                    null => null,
                    > 1_000_000 => -1, // LONGTEXT/LONGBLOB 无界文本标记为 -1
                    var v => (int)v
                };

                columns.Add(new ColumnSchema
                {
                    Name = colName,
                    Ordinal = ordinal,
                    NativeType = columnType,
                    CanonicalType = MapMySqlToCanonical(dataType, columnType),
                    MaxLength = maxLength,
                    Precision = numPrecision ?? dtPrecision,
                    Scale = numScale ?? dtPrecision,
                    IsNullable = isNullable,
                    IsPrimaryKey = pkOrdinal.HasValue,
                    PrimaryKeyOrdinal = pkOrdinal,
                    IsAutoIncrement = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
                    DefaultExpression = colDefault,
                    Comment = string.IsNullOrWhiteSpace(colComment) ? null : colComment
                });
            }
        }

        string? nativeDdl = await TryFetchShowCreateTableAsync(conn, effectiveDb, tableName, connection.EffectiveCommandTimeoutSeconds, ct);

        return new TableSchema
        {
            Engine = DbEngine.MySql,
            SchemaName = effectiveDb,
            TableName = tableName,
            Comment = string.IsNullOrWhiteSpace(tableComment) ? null : tableComment,
            Columns = columns,
            NativeCreateTableDdl = nativeDdl
        };
    }

    /// <summary>
    /// 探查 MySQL 自定义只读 SQL 查询的结果集列结构：优先使用 <see cref="CommandBehavior.SchemaOnly"/>，
    /// 若服务端或驱动返回空列集合则自动回退至零行子查询 <c>SELECT * FROM (...) AS `_etl_meta` WHERE 1 = 0</c>。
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

        IReadOnlyList<DbColumn> dbColumns;
        await using (var cmd = new MySqlCommand(normalizedSql, conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        })
        await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false))
        {
            dbColumns = (await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false)).ToList();
        }

        if (dbColumns.Count == 0)
        {
            // 部分 MySQL 版本/代理在 SchemaOnly 模式下不返回结果集列包，回退至 WHERE 1 = 0 包装查询确保零行扫描同时完整返回列定义。
            string fallbackSql = $"SELECT * FROM (\n{normalizedSql}\n) AS `_etl_meta` WHERE 1 = 0";
            await using var fallbackCmd = new MySqlCommand(fallbackSql, conn)
            {
                CommandTimeout = connection.EffectiveCommandTimeoutSeconds
            };
            await using var fallbackReader = await fallbackCmd.ExecuteReaderAsync(CommandBehavior.Default, ct).ConfigureAwait(false);
            dbColumns = (await fallbackReader.GetColumnSchemaAsync(ct).ConfigureAwait(false)).ToList();
        }

        return SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.MySql,
            dbColumns,
            virtualTableName ?? "custom_query",
            MapDbColumnToSchema);
    }

    private static ColumnSchema MapDbColumnToSchema(DbColumn col)
    {
        string columnType = (col.DataTypeName ?? string.Empty).Trim();
        string baseDataType = ExtractBaseSqlTypeName(columnType);
        CanonicalDataType canonical = string.IsNullOrWhiteSpace(baseDataType)
            ? SqlDialectHelper.MapClrTypeToCanonicalType(col.DataType)
            : MapMySqlToCanonical(baseDataType, columnType);

        int? maxLength = null;
        if (canonical is CanonicalDataType.String or CanonicalDataType.Bytes or CanonicalDataType.Json)
        {
            maxLength = col.ColumnSize switch
            {
                null or <= 0 => null,
                > 1_000_000 => -1,
                var v => v
            };
        }

        int? precision = col.NumericPrecision is > 0 ? col.NumericPrecision : null;
        int? scale = col.NumericScale is >= 0 and <= 30 ? col.NumericScale : null;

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

    private static string ExtractBaseSqlTypeName(string columnType)
    {
        if (string.IsNullOrWhiteSpace(columnType))
        {
            return string.Empty;
        }

        string trimmed = columnType.Trim();
        int sepIdx = trimmed.IndexOfAny(['(', ' ']);
        return sepIdx > 0 ? trimmed[..sepIdx] : trimmed;
    }

    /// <summary>
    /// 查询非空表上自增列的最大值（空表返回 <see langword="null"/>，存在 <c>ID = 0</c> 时准确返回 <c>0</c>）。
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

        var connStr = _connectionStringGuard.BuildSafeConnectionString(connection);
        await using var conn = new MySqlConnection(connStr);
        await conn.OpenAsync(ct);

        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        object? result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 基于 <c>SHOW CREATE TABLE</c> 生成 MySQL 同构无损建表语句，完整保留原生索引、字符集与注释。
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
        if (string.IsNullOrWhiteSpace(rawDdl))
        {
            var srcConnStr = _connectionStringGuard.BuildSafeConnectionString(sourceConnection);
            await using var conn = new MySqlConnection(srcConnStr);
            await conn.OpenAsync(ct);
            string srcDb = ResolveDatabaseName(sourceConnection, sourceSchema.SchemaName);
            rawDdl = await TryFetchShowCreateTableAsync(conn, srcDb, sourceSchema.TableName, sourceConnection.EffectiveCommandTimeoutSeconds, ct);
        }

        if (string.IsNullOrWhiteSpace(rawDdl))
        {
            var cloned = CloneSchemaForTarget(sourceSchema, targetSchemaName, targetTableName);
            return await GenerateHeterogeneousCreateTableDdlAsync(targetConnection, cloned, OracleEmptyStringPolicy.RelaxColumnNullability, autoIncrementSeed, ct);
        }

        string formattedTarget = FormatTableName(targetSchemaName, targetTableName);
        // 仅替换头部 CREATE TABLE `xxx` 表名标识，保留后续全部列、索引与表级属性
        string rewritten = Regex.Replace(
            rawDdl,
            @"^\s*CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:`(?:[^`]|``)+`\.)?`(?:[^`]|``)+`",
            $"CREATE TABLE IF NOT EXISTS {formattedTarget}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        if (autoIncrementSeed.HasValue && sourceSchema.AutoIncrementColumn is not null)
        {
            long safeSeed = Math.Max(1L, autoIncrementSeed.Value);
            if (Regex.IsMatch(rewritten, @"\bAUTO_INCREMENT\s*=\s*\d+", RegexOptions.IgnoreCase))
            {
                rewritten = Regex.Replace(rewritten, @"\bAUTO_INCREMENT\s*=\s*\d+", $"AUTO_INCREMENT={safeSeed}", RegexOptions.IgnoreCase);
            }
            else
            {
                rewritten = $"{rewritten.TrimEnd().TrimEnd(';')} AUTO_INCREMENT={safeSeed}";
            }
        }

        return rewritten.EndsWith(';') ? rewritten : $"{rewritten};";
    }

    /// <summary>
    /// 根据跨库统一类型元数据生成异构目标 MySQL 表的 <c>CREATE TABLE</c> 语句。
    /// </summary>
    public Task<string> GenerateHeterogeneousCreateTableDdlAsync(
        ResolvedConnectionContext targetConnection,
        TableSchema targetSchema,
        OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability,
        long? autoIncrementSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetConnection);
        ArgumentNullException.ThrowIfNull(targetSchema);

        string effectiveDb = ResolveDatabaseName(targetConnection, targetSchema.SchemaName);
        string formattedTable = FormatTableName(effectiveDb, targetSchema.TableName);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {formattedTable} (");

        var defs = new List<string>(targetSchema.Columns.Count + 1);
        foreach (var col in targetSchema.Columns)
        {
            string sqlType = MapCanonicalToMySqlType(col);
            string nullClause = col.IsNullable && !col.IsPrimaryKey ? "NULL" : "NOT NULL";
            string autoInc = col.IsAutoIncrement ? " AUTO_INCREMENT" : string.Empty;
            defs.Add($"    {QuoteIdentifier(col.Name)} {sqlType} {nullClause}{autoInc}");
        }

        var pkCols = targetSchema.PrimaryKeyColumns;
        if (pkCols.Count > 0)
        {
            string pkList = string.Join(", ", pkCols.Select(c => QuoteIdentifier(c.Name)));
            defs.Add($"    PRIMARY KEY ({pkList})");
        }

        sb.AppendLine(string.Join(",\n", defs));
        string seedClause = autoIncrementSeed is > 0 && targetSchema.AutoIncrementColumn is not null
            ? $" AUTO_INCREMENT={Math.Max(1L, autoIncrementSeed.Value)}"
            : string.Empty;
        sb.Append($") ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci{seedClause};");

        return Task.FromResult(sb.ToString());
    }

    /// <summary>
    /// 对比期望目标表结构与现有目标表结构，生成安全增量 <c>ALTER TABLE</c> 语句并拦截破坏性变更。
    /// </summary>
    public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema)
    {
        ArgumentNullException.ThrowIfNull(desiredTargetSchema);
        ArgumentNullException.ThrowIfNull(existingTargetSchema);

        var diffs = new List<SchemaDiffItem>();
        string formattedTable = FormatTableName(existingTargetSchema.SchemaName, existingTargetSchema.TableName);

        var desiredPks = desiredTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        var existingPks = existingTargetSchema.PrimaryKeyColumns.Select(c => c.Name).ToList();
        if (desiredPks.Count > 0 && !desiredPks.SequenceEqual(existingPks, StringComparer.OrdinalIgnoreCase))
        {
            diffs.Add(new SchemaDiffItem
            {
                DiffType = SchemaDiffType.PrimaryKeyMismatch,
                IsDestructive = true,
                Description = $"目标表主键列 [{string.Join(", ", existingPks)}] 与源表期望主键 [{string.Join(", ", desiredPks)}] 不一致。"
            });
        }

        var existingMap = existingTargetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var desiredSet = new HashSet<string>(desiredTargetSchema.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var desired in desiredTargetSchema.Columns)
        {
            if (!existingMap.TryGetValue(desired.Name, out var existing))
            {
                string sqlType = MapCanonicalToMySqlType(desired);
                // 新增列统一放宽为 NULL 或附带安全字面量 DEFAULT，绝不生成无 DEFAULT 的 NOT NULL 以免非空存量表执行 ADD COLUMN 报错
                string nullabilityAndDefault = BuildAddColumnNullabilityAndDefault(desired, sqlType);
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.AddColumn,
                    ColumnName = desired.Name,
                    IsDestructive = false,
                    Description = $"新增缺失列 '{desired.Name}' ({sqlType})。",
                    SqlStatement = $"ALTER TABLE {formattedTable} ADD COLUMN {QuoteIdentifier(desired.Name)} {sqlType} {nullabilityAndDefault};"
                });
                continue;
            }

            EvaluateColumnDiff(formattedTable, desired, existing, diffs);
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
                    Description = $"目标表存在多余列 '{existing.Name}'，为防止数据丢失已阻止自动删列。"
                });
            }
        }

        return diffs;
    }

    private static string BuildAddColumnNullabilityAndDefault(ColumnSchema desired, string sqlType)
    {
        if (desired.IsNullable || string.IsNullOrWhiteSpace(desired.DefaultExpression))
        {
            return "NULL";
        }

        // MySQL 对 TEXT/BLOB/JSON 列限制非表达式字面量 DEFAULT，安全退化为 NULL
        if (sqlType.Equals("LONGTEXT", StringComparison.OrdinalIgnoreCase) ||
            sqlType.Equals("LONGBLOB", StringComparison.OrdinalIgnoreCase) ||
            sqlType.Equals("JSON", StringComparison.OrdinalIgnoreCase))
        {
            return "NULL";
        }

        string trimmed = desired.DefaultExpression.Trim();
        if (trimmed.Contains(';') ||
            trimmed.Contains('#') ||
            trimmed.Contains("--", StringComparison.Ordinal) ||
            trimmed.Contains("/*", StringComparison.Ordinal) ||
            trimmed.Contains("*/", StringComparison.Ordinal) ||
            trimmed.Contains('\0'))
        {
            return "NULL";
        }

        if (desired.CanonicalType is CanonicalDataType.Boolean or CanonicalDataType.Int16 or CanonicalDataType.Int32
            or CanonicalDataType.Int64 or CanonicalDataType.Int128 or CanonicalDataType.Float
            or CanonicalDataType.Double or CanonicalDataType.Decimal)
        {
            if (decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            {
                return $"NOT NULL DEFAULT {trimmed}";
            }

            return "NULL";
        }

        if (desired.CanonicalType is CanonicalDataType.DateTimeUnspecified or CanonicalDataType.DateTimeUtc &&
            Regex.IsMatch(trimmed, @"^CURRENT_TIMESTAMP(?:\(\d\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return $"NOT NULL DEFAULT {trimmed}";
        }

        if (desired.CanonicalType is CanonicalDataType.String or CanonicalDataType.Guid or CanonicalDataType.TimeOnly or CanonicalDataType.DateOnly)
        {
            string literal = trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\''
                ? trimmed
                : $"'{trimmed.Replace("'", "''", StringComparison.Ordinal)}'";
            return $"NOT NULL DEFAULT {literal}";
        }

        return "NULL";
    }

    private void EvaluateColumnDiff(string formattedTable, ColumnSchema desired, ColumnSchema existing, List<SchemaDiffItem> diffs)
    {
        if (desired.CanonicalType == CanonicalDataType.String && existing.CanonicalType == CanonicalDataType.String)
        {
            int desiredLen = desired.MaxLength is null or <= 0 ? int.MaxValue : desired.MaxLength.Value;
            int existingLen = existing.MaxLength is null or <= 0 ? int.MaxValue : existing.MaxLength.Value;

            // 仅当目标字符串列长度窄于源端期望长度时才需扩宽或拦截；目标列更宽（desiredLen < existingLen）完全安全，绝不误判为缩窄
            if (desiredLen > existingLen)
            {
                if (existing.IsPrimaryKey)
                {
                    diffs.Add(new SchemaDiffItem
                    {
                        DiffType = SchemaDiffType.KeyColumnAlteration,
                        ColumnName = desired.Name,
                        IsDestructive = true,
                        Description = $"主键列 '{desired.Name}' 长度扩宽可能超出 InnoDB 索引前缀限制，需人工确认。"
                    });
                }
                else
                {
                    string widenedType = MapCanonicalToMySqlType(desired);
                    string nullClause = existing.IsNullable ? "NULL" : "NOT NULL";
                    diffs.Add(new SchemaDiffItem
                    {
                        DiffType = SchemaDiffType.WidenColumn,
                        ColumnName = desired.Name,
                        IsDestructive = false,
                        Description = $"安全扩宽字符串列 '{desired.Name}' 至 {widenedType}。",
                        SqlStatement = $"ALTER TABLE {formattedTable} MODIFY COLUMN {QuoteIdentifier(desired.Name)} {widenedType} {nullClause};"
                    });
                }
            }

            return;
        }

        // 统一复用 5x5 类型兼容性与 Decimal(p, s) 精度缩窄校验（兼容 DateTimeUtc->DateTimeUnspecified、Guid->CHAR(36)、Int128->DECIMAL(38,0)）
        if (!SqlDialectHelper.AreColumnsCompatibleWithoutNarrowing(desired, existing, DbEngine.MySql))
        {
            diffs.Add(new SchemaDiffItem
            {
                DiffType = existing.IsPrimaryKey ? SchemaDiffType.KeyColumnAlteration : SchemaDiffType.TypeNarrowingOrMismatch,
                ColumnName = desired.Name,
                IsDestructive = true,
                Description = $"列 '{desired.Name}' 类型不兼容或目标精度窄于源端（期望 {desired.CanonicalType}，现有 {existing.NativeType}）。"
            });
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

    private static CanonicalDataType MapMySqlToCanonical(string dataType, string columnType)
    {
        bool isUnsigned = columnType.Contains("unsigned", StringComparison.OrdinalIgnoreCase);
        return dataType.ToLowerInvariant() switch
        {
            "bool" or "boolean" => CanonicalDataType.Boolean,
            "tinyint" when columnType.StartsWith("tinyint(1)", StringComparison.OrdinalIgnoreCase) && !isUnsigned => CanonicalDataType.Boolean,
            "bit" when columnType.StartsWith("bit(1)", StringComparison.OrdinalIgnoreCase) => CanonicalDataType.Boolean,
            "tinyint" or "year" => CanonicalDataType.Int16,
            "smallint" => isUnsigned ? CanonicalDataType.Int32 : CanonicalDataType.Int16,
            "mediumint" or "int" or "integer" => isUnsigned ? CanonicalDataType.Int64 : CanonicalDataType.Int32,
            // BIGINT UNSIGNED 上限超过有符号 Int64，提升为 Int128 防止溢出
            "bigint" => isUnsigned ? CanonicalDataType.Int128 : CanonicalDataType.Int64,
            "float" => CanonicalDataType.Float,
            "double" or "real" => CanonicalDataType.Double,
            "decimal" or "numeric" or "dec" or "fixed" => CanonicalDataType.Decimal,
            "date" => CanonicalDataType.DateOnly,
            "time" => CanonicalDataType.TimeOnly,
            "timestamp" => CanonicalDataType.DateTimeUtc,
            "datetime" => CanonicalDataType.DateTimeUnspecified,
            "json" => CanonicalDataType.Json,
            "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" or "bit" => CanonicalDataType.Bytes,
            _ => CanonicalDataType.String
        };
    }

    private static string MapCanonicalToMySqlType(ColumnSchema col) => col.CanonicalType switch
    {
        CanonicalDataType.Boolean => "TINYINT(1)",
        CanonicalDataType.Int16 => "SMALLINT",
        CanonicalDataType.Int32 => "INT",
        CanonicalDataType.Int64 => "BIGINT",
        CanonicalDataType.Int128 => "DECIMAL(38, 0)",
        CanonicalDataType.Float => "FLOAT",
        CanonicalDataType.Double => "DOUBLE",
        CanonicalDataType.Decimal => $"DECIMAL({Math.Clamp(col.Precision ?? 28, 1, 65)}, {Math.Clamp(col.Scale ?? 6, 0, Math.Min(30, Math.Clamp(col.Precision ?? 28, 1, 65)))})",
        CanonicalDataType.String => FormatMySqlStringType(col),
        CanonicalDataType.Bytes => col.IsPrimaryKey ? "VARBINARY(255)" : "LONGBLOB",
        CanonicalDataType.DateOnly => "DATE",
        CanonicalDataType.TimeOnly => "TIME(6)",
        CanonicalDataType.DateTimeUnspecified or CanonicalDataType.DateTimeUtc => "DATETIME(6)",
        CanonicalDataType.Guid => "CHAR(36)",
        CanonicalDataType.Json => "JSON",
        _ => "LONGTEXT"
    };

    private static string FormatMySqlStringType(ColumnSchema col)
    {
        if (col.IsPrimaryKey)
        {
            // utf8mb4 下单列主键索引最大 3072 字节（768 字符），无界主键默认收敛为 VARCHAR(255)
            int pkLen = col.MaxLength is > 0 ? Math.Min(col.MaxLength.Value, 768) : 255;
            return $"VARCHAR({pkLen})";
        }

        return col.MaxLength is > 0 and <= 16_383
            ? $"VARCHAR({col.MaxLength.Value})"
            : "LONGTEXT";
    }

    private static string ResolveDatabaseName(ResolvedConnectionContext connection, string? schemaOverride)
    {
        string db = string.IsNullOrWhiteSpace(schemaOverride)
            ? (!string.IsNullOrWhiteSpace(connection.DefaultSchema) ? connection.DefaultSchema : connection.DatabaseName)
            : schemaOverride;
        ValidateIdentifier(db);
        return db;
    }

    private static TableSchema CloneSchemaForTarget(TableSchema source, string? targetSchema, string targetTable) =>
        new()
        {
            Engine = DbEngine.MySql,
            SchemaName = targetSchema,
            TableName = targetTable,
            Comment = source.Comment,
            Columns = source.Columns
        };

    private static void ValidateIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("SQL 标识符不能为空或仅包含空白字符。", nameof(identifier));
        }

        if (identifier.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"SQL 标识符 '{identifier}' 包含非法控制字符。", nameof(identifier));
        }
    }

    private static string SanitizeError(string message, string secret) =>
        string.IsNullOrEmpty(secret)
            ? message
            : message.Replace(secret, "******", StringComparison.Ordinal);
}
