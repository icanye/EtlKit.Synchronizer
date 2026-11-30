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
using Oracle.ManagedDataAccess.Client;

namespace EtlKit.Synchronizer.Engine.Adapters.Oracle;

/// <summary>
/// Oracle Database (12.2+) 方言元数据探查器、双引号大小写保真转义器与同构/异构 DDL 生成器。
/// </summary>
public sealed partial class OracleSchemaProvider : IDbDialectSchemaProvider
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<OracleSchemaProvider> _logger;

    [GeneratedRegex(@"\bGENERATED\s+ALWAYS\s+AS\s+IDENTITY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedAlwaysRegex();

    [GeneratedRegex(@"\bTABLESPACE\s+""?[^""\s]+""?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TablespaceClauseRegex();

    [GeneratedRegex(
        @"^\s*CREATE\s+TABLE\s+(?:(?:""(?:[^""]|"""")+""|[A-Za-z0-9_$#]+)\s*\.\s*)?(?:""(?:[^""]|"""")+""|[A-Za-z0-9_$#]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateTableHeaderRegex();

    [GeneratedRegex(
        @"\bCONSTRAINT\s+(?:""(?:[^""]|"""")+""|[A-Za-z0-9_$#]+)\s+(?=(?:PRIMARY\s+KEY|UNIQUE|CHECK|NOT\s+NULL)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedConstraintPrefixRegex();

    [GeneratedRegex(@"\bSTART\s+WITH\s+\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdentityStartWithRegex();

    [GeneratedRegex(@"\bGENERATED\s+BY\s+DEFAULT\s+AS\s+IDENTITY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedByDefaultRegex();

    /// <summary>
    /// 初始化 <see cref="OracleSchemaProvider"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public OracleSchemaProvider(
        IConnectionStringGuard connectionStringGuard,
        ILogger<OracleSchemaProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前方言提供程序对应的数据库引擎（<see cref="DbEngine.Oracle"/>）。</summary>
    public DbEngine Engine => DbEngine.Oracle;

    /// <summary>使用 Oracle 双引号规则转义标识符（保留原始大小写，内部 <c>"</c> 转义为 <c>""</c>）。</summary>
    public string QuoteIdentifier(string identifier) => QuoteOracleIdentifier(identifier);

    /// <summary>供同程序集 Oracle 读写器复用的静态双引号安全转义方法。</summary>
    internal static string QuoteOracleIdentifier(string identifier)
    {
        SqlDialectHelper.ValidateIdentifier(identifier, nameof(identifier));
        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>格式化包含 Owner/Schema 的 Oracle 完整表名。</summary>
    public string FormatTableName(string? schemaName, string tableName) =>
        string.IsNullOrWhiteSpace(schemaName)
            ? QuoteIdentifier(tableName)
            : $"{QuoteIdentifier(schemaName)}.{QuoteIdentifier(tableName)}";

    /// <summary>测试目标 Oracle 连接并查询数据库版本信息。</summary>
    public async Task<ConnectionTestResult> TestConnectionAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var sw = Stopwatch.StartNew();

        try
        {
            await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
            await conn.OpenAsync(ct).ConfigureAwait(false);

            string? banner;
            try
            {
                await using var vCmd = new OracleCommand("SELECT BANNER FROM V$VERSION WHERE ROWNUM = 1", conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
                banner = Convert.ToString(await vCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }
            catch (OracleException)
            {
                // 普通应用账号无 V$VERSION 视图权限时回退查询 DUAL
                await using var dualCmd = new OracleCommand("SELECT 'Oracle ' || SYS_CONTEXT('USERENV', 'DB_NAME') FROM DUAL", conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
                banner = Convert.ToString(await dualCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }

            sw.Stop();
            return new ConnectionTestResult
            {
                IsSuccess = true,
                ServerVersion = banner ?? conn.ServerVersion,
                LatencyMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            string safeMessage = SqlDialectHelper.SanitizeErrorMessage(ex.Message, connection.DecryptedPassword);
            _logger.LogWarning("Oracle 数据源 '{DataSource}' 连通性测试失败: {Message}", connection.DataSourceName, safeMessage);
            return new ConnectionTestResult
            {
                IsSuccess = false,
                LatencyMs = sw.ElapsedMilliseconds,
                ErrorMessage = $"Oracle 连接失败：{safeMessage}"
            };
        }
    }

    /// <summary>
    /// 探查当前 Oracle 连接可见的开放 PDB 或当前服务名（Oracle Easy Connect 需先提供初始服务名建连）。
    /// </summary>
    public async Task<IReadOnlyList<string>> GetDatabasesAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var databases = new List<string>();
        try
        {
            await using var pdbCmd = new OracleCommand(
                "SELECT NAME FROM V$PDBS WHERE OPEN_MODE LIKE 'READ%' ORDER BY NAME",
                conn)
            {
                CommandTimeout = connection.EffectiveCommandTimeoutSeconds
            };
            await using var reader = await pdbCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    databases.Add(reader.GetString(0));
                }
            }
        }
        catch (OracleException)
        {
            // 普通应用账号无 V$PDBS 动态视图权限时，回退返回当前会话连接的服务名。
            await using var svcCmd = new OracleCommand(
                "SELECT SYS_CONTEXT('USERENV', 'SERVICE_NAME') FROM DUAL",
                conn)
            {
                CommandTimeout = connection.EffectiveCommandTimeoutSeconds
            };
            string? currentService = Convert.ToString(await svcCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(currentService))
            {
                databases.Add(currentService.Trim());
            }
        }

        return databases;
    }

    /// <summary>列出指定 Owner 下的全部可见关系表摘要。</summary>
    public async Task<IReadOnlyList<TableSummary>> GetTablesAsync(
        ResolvedConnectionContext connection,
        string? schemaName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string owner = ResolveEffectiveOwner(connection, schemaName);

        const string sql = """
            SELECT t.OWNER, t.TABLE_NAME, tc.COMMENTS, t.NUM_ROWS
            FROM ALL_TABLES t
            LEFT JOIN ALL_TAB_COMMENTS tc ON tc.OWNER = t.OWNER AND tc.TABLE_NAME = t.TABLE_NAME
            WHERE UPPER(t.OWNER) = UPPER(:owner)
            ORDER BY t.TABLE_NAME
            """;

        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new OracleCommand(sql, conn) { BindByName = true, CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        cmd.Parameters.Add(new OracleParameter("owner", owner));

        var list = new List<TableSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new TableSummary(
                reader.GetString(0),
                reader.GetString(1),
                await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetString(2),
                await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : Convert.ToInt64(reader.GetDecimal(3), CultureInfo.InvariantCulture)));
        }

        return list;
    }

    /// <summary>探查单张 Oracle 表的列元数据、复合主键顺序及 <c>ALL_TAB_IDENTITY_COLS</c> 自增模式。</summary>
    public async Task<TableSchema?> InspectTableSchemaAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SqlDialectHelper.ValidateIdentifier(tableName, nameof(tableName));
        string owner = ResolveEffectiveOwner(connection, schemaName);

        // 必须 INNER JOIN ALL_TABLES 排除视图，且优先执行精确大小写匹配；
        // 仅当精确匹配无结果时才回退大小写无关匹配并限定单张物理表，杜绝同 Schema 下 "Orders" 与 "ORDERS" 串表合并。
        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);

        var exactResult = await QueryTableColumnsAsync(conn, owner, tableName, exactMatch: true, connection.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
        if (exactResult is not null)
        {
            return exactResult;
        }

        return await QueryTableColumnsAsync(conn, owner, tableName, exactMatch: false, connection.EffectiveCommandTimeoutSeconds, ct).ConfigureAwait(false);
    }

    /// <summary>在不扫描业务行的前提下，通过 <see cref="CommandBehavior.SchemaOnly"/> 探查 Oracle 自定义查询结果集的列元数据。</summary>
    public async Task<TableSchema> InspectQuerySchemaAsync(
        ResolvedConnectionContext connection,
        string querySql,
        string? virtualTableName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string normalizedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(querySql);

        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        // ODP.NET 执行单条 SQL 严禁带末尾分号（CustomQuerySqlGuard 已剥离），SchemaOnly 仅解析游标元数据不拉取数据行。
        await using var cmd = new OracleCommand(normalizedSql, conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        };

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false);
        var dbColumns = await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false);

        return SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.Oracle,
            dbColumns.ToList(),
            virtualTableName ?? "custom_query",
            MapDbColumnToSchema);
    }

    private static ColumnSchema MapDbColumnToSchema(DbColumn col)
    {
        string rawType = (col.DataTypeName ?? string.Empty).Trim().ToUpperInvariant();
        int? precision = col.NumericPrecision is > 0 and <= 38 ? col.NumericPrecision : null;
        // ODP.NET 对聚合/无刻度 NUMBER 表达式常返回 NumericScale = -127，此时视为无固定小数位交由 Decimal 承载。
        int? scale = col.NumericScale is >= 0 and <= 38 ? col.NumericScale : null;
        CanonicalDataType canonical = MapOracleQueryTypeToCanonical(rawType, precision, scale, col.DataType);

        int? maxLength = null;
        if (canonical is CanonicalDataType.String or CanonicalDataType.Bytes or CanonicalDataType.Json)
        {
            maxLength = col.ColumnSize switch
            {
                null or <= 0 or >= 1_000_000 => null,
                var v => v
            };
        }

        string nativeType = string.IsNullOrWhiteSpace(rawType)
            ? canonical.ToString().ToUpperInvariant()
            : FormatOracleNativeType(rawType, maxLength, precision, scale);

        return new ColumnSchema
        {
            Name = col.ColumnName ?? string.Empty,
            NativeType = nativeType,
            CanonicalType = canonical,
            MaxLength = maxLength,
            Precision = precision,
            Scale = scale,
            IsNullable = col.AllowDBNull ?? true
        };
    }

    private static CanonicalDataType MapOracleQueryTypeToCanonical(
        string rawType,
        int? precision,
        int? scale,
        Type? clrType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return SqlDialectHelper.MapClrTypeToCanonicalType(clrType);
        }

        return rawType switch
        {
            "INT16" => CanonicalDataType.Int16,
            "INT32" => CanonicalDataType.Int32,
            "INT64" => CanonicalDataType.Int64,
            "SINGLE" or "BINARYFLOAT" or "BINARY_FLOAT" => CanonicalDataType.Float,
            "DOUBLE" or "BINARYDOUBLE" or "BINARY_DOUBLE" or "FLOAT" => CanonicalDataType.Double,
            "DECIMAL" or "NUMBER" => MapOracleToCanonicalType("NUMBER", precision, scale),
            "TIMESTAMPTZ" or "TIMESTAMPLTZ" => CanonicalDataType.DateTimeUtc,
            "TIMESTAMP" or "DATE" => CanonicalDataType.DateTimeUnspecified,
            "RAW" or "BLOB" or "LONG RAW" or "BFILE" => CanonicalDataType.Bytes,
            "JSON" => CanonicalDataType.Json,
            _ when rawType.Contains("TIME ZONE", StringComparison.OrdinalIgnoreCase) => CanonicalDataType.DateTimeUtc,
            _ when rawType.StartsWith("TIMESTAMP", StringComparison.OrdinalIgnoreCase) => CanonicalDataType.DateTimeUnspecified,
            "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR" or "CLOB" or "NCLOB" or "LONG" or "XMLTYPE" => CanonicalDataType.String,
            _ => SqlDialectHelper.MapClrTypeToCanonicalType(clrType)
        };
    }

    internal static string BuildInspectTableColumnsSql(bool exactMatch) => exactMatch
        ? """
            SELECT
                c.OWNER, c.TABLE_NAME, c.COLUMN_NAME, c.COLUMN_ID, c.DATA_TYPE,
                c.CHAR_LENGTH, c.DATA_LENGTH, c.DATA_PRECISION, c.DATA_SCALE,
                c.NULLABLE, ic.GENERATION_TYPE, pk.POSITION, cc.COMMENTS
            FROM ALL_TABLES t
            INNER JOIN ALL_TAB_COLUMNS c ON c.OWNER = t.OWNER AND c.TABLE_NAME = t.TABLE_NAME
            LEFT JOIN ALL_TAB_IDENTITY_COLS ic ON ic.OWNER = c.OWNER AND ic.TABLE_NAME = c.TABLE_NAME AND ic.COLUMN_NAME = c.COLUMN_NAME
            LEFT JOIN (
                SELECT acc.OWNER, acc.TABLE_NAME, acc.COLUMN_NAME, acc.POSITION
                FROM ALL_CONSTRAINTS ac
                INNER JOIN ALL_CONS_COLUMNS acc ON acc.OWNER = ac.OWNER AND acc.CONSTRAINT_NAME = ac.CONSTRAINT_NAME
                WHERE ac.CONSTRAINT_TYPE = 'P'
            ) pk ON pk.OWNER = c.OWNER AND pk.TABLE_NAME = c.TABLE_NAME AND pk.COLUMN_NAME = c.COLUMN_NAME
            LEFT JOIN ALL_COL_COMMENTS cc ON cc.OWNER = c.OWNER AND cc.TABLE_NAME = c.TABLE_NAME AND cc.COLUMN_NAME = c.COLUMN_NAME
            WHERE t.OWNER = :owner
              AND t.TABLE_NAME = :tbl
            ORDER BY c.COLUMN_ID
            """
        : """
            SELECT
                c.OWNER, c.TABLE_NAME, c.COLUMN_NAME, c.COLUMN_ID, c.DATA_TYPE,
                c.CHAR_LENGTH, c.DATA_LENGTH, c.DATA_PRECISION, c.DATA_SCALE,
                c.NULLABLE, ic.GENERATION_TYPE, pk.POSITION, cc.COMMENTS
            FROM ALL_TABLES t
            INNER JOIN ALL_TAB_COLUMNS c ON c.OWNER = t.OWNER AND c.TABLE_NAME = t.TABLE_NAME
            LEFT JOIN ALL_TAB_IDENTITY_COLS ic ON ic.OWNER = c.OWNER AND ic.TABLE_NAME = c.TABLE_NAME AND ic.COLUMN_NAME = c.COLUMN_NAME
            LEFT JOIN (
                SELECT acc.OWNER, acc.TABLE_NAME, acc.COLUMN_NAME, acc.POSITION
                FROM ALL_CONSTRAINTS ac
                INNER JOIN ALL_CONS_COLUMNS acc ON acc.OWNER = ac.OWNER AND acc.CONSTRAINT_NAME = ac.CONSTRAINT_NAME
                WHERE ac.CONSTRAINT_TYPE = 'P'
            ) pk ON pk.OWNER = c.OWNER AND pk.TABLE_NAME = c.TABLE_NAME AND pk.COLUMN_NAME = c.COLUMN_NAME
            LEFT JOIN ALL_COL_COMMENTS cc ON cc.OWNER = c.OWNER AND cc.TABLE_NAME = c.TABLE_NAME AND cc.COLUMN_NAME = c.COLUMN_NAME
            WHERE UPPER(t.OWNER) = UPPER(:owner)
              AND UPPER(t.TABLE_NAME) = UPPER(:tbl)
            ORDER BY
                CASE WHEN t.OWNER = :owner THEN 0 ELSE 1 END,
                CASE WHEN t.TABLE_NAME = UPPER(:tbl) THEN 0 ELSE 1 END,
                t.OWNER, t.TABLE_NAME, c.COLUMN_ID
            """;

    private static async Task<TableSchema?> QueryTableColumnsAsync(
        OracleConnection conn,
        string owner,
        string tableName,
        bool exactMatch,
        int timeoutSeconds,
        CancellationToken ct)
    {
        await using var cmd = new OracleCommand(BuildInspectTableColumnsSql(exactMatch), conn)
        {
            BindByName = true,
            CommandTimeout = timeoutSeconds
        };
        cmd.Parameters.Add(new OracleParameter("owner", owner));
        cmd.Parameters.Add(new OracleParameter("tbl", tableName));

        var columns = new List<ColumnSchema>();
        string? actualOwner = null;
        string? actualTable = null;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string rowOwner = reader.GetString(0);
            string rowTable = reader.GetString(1);

            if (actualOwner is null)
            {
                actualOwner = rowOwner;
                actualTable = rowTable;
            }
            else if (!string.Equals(actualOwner, rowOwner, StringComparison.Ordinal) ||
                     !string.Equals(actualTable, rowTable, StringComparison.Ordinal))
            {
                // 大小写无关回退命中多张大小写同名表时，严格只保留排序最优先的第一张物理表，杜绝串表合并列
                break;
            }

            string dataType = reader.GetString(4).ToUpperInvariant();
            int? charLen = await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? null : Convert.ToInt32(reader.GetDecimal(5), CultureInfo.InvariantCulture);
            int? byteLen = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : Convert.ToInt32(reader.GetDecimal(6), CultureInfo.InvariantCulture);
            int? precision = await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : Convert.ToInt32(reader.GetDecimal(7), CultureInfo.InvariantCulture);
            int? scale = await reader.IsDBNullAsync(8, ct).ConfigureAwait(false) ? null : Convert.ToInt32(reader.GetDecimal(8), CultureInfo.InvariantCulture);
            string? genType = await reader.IsDBNullAsync(10, ct).ConfigureAwait(false) ? null : reader.GetString(10).ToUpperInvariant();
            int? pkOrdinal = await reader.IsDBNullAsync(11, ct).ConfigureAwait(false) ? null : Convert.ToInt32(reader.GetDecimal(11), CultureInfo.InvariantCulture);
            int? effectiveLen = dataType is "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR" ? charLen : (dataType == "RAW" ? byteLen : null);

            columns.Add(new ColumnSchema
            {
                Name = reader.GetString(2),
                Ordinal = Convert.ToInt32(reader.GetDecimal(3), CultureInfo.InvariantCulture),
                NativeType = FormatOracleNativeType(dataType, effectiveLen, precision, scale),
                CanonicalType = MapOracleToCanonicalType(dataType, precision, scale),
                MaxLength = effectiveLen,
                Precision = precision,
                Scale = scale,
                IsNullable = string.Equals(reader.GetString(9), "Y", StringComparison.OrdinalIgnoreCase),
                IsPrimaryKey = pkOrdinal is > 0,
                PrimaryKeyOrdinal = pkOrdinal,
                IsAutoIncrement = genType is not null,
                IsIdentityAlways = string.Equals(genType, "ALWAYS", StringComparison.OrdinalIgnoreCase),
                Comment = await reader.IsDBNullAsync(12, ct).ConfigureAwait(false) ? null : reader.GetString(12)
            });
        }

        return columns.Count == 0
            ? null
            : new TableSchema { Engine = DbEngine.Oracle, SchemaName = actualOwner ?? owner, TableName = actualTable ?? tableName, Columns = columns };
    }

    /// <summary>查询 Oracle 自增列当前最大值（注意 ODP.NET 单条 SQL 语句末尾不加分号，避免 <c>ORA-00911</c>）。</summary>
    public async Task<long?> GetMaxAutoIncrementValueAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        string autoIncrementColumn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string owner = ResolveEffectiveOwner(connection, schemaName);
        string sql = $"SELECT MAX({QuoteIdentifier(autoIncrementColumn)}) FROM {FormatTableName(owner, tableName)}";

        await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new OracleCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        object? val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is null or DBNull ? null : Convert.ToInt64(val, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 生成 Oracle 同构克隆建表语句：优先调用 <c>DBMS_METADATA.GET_DDL</c> 剥离表空间与存储段参数，
    /// 并将 <c>GENERATED ALWAYS</c> 统一改写为 <c>GENERATED BY DEFAULT</c> 防止 <c>ORA-32795</c>。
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
        ArgumentNullException.ThrowIfNull(sourceSchema);
        string targetOwner = targetConnection is not null
            ? ResolveEffectiveOwner(targetConnection, targetSchemaName)
            : (targetSchemaName ?? sourceSchema.SchemaName ?? "SYSTEM");

        if (!string.IsNullOrWhiteSpace(sourceSchema.NativeCreateTableDdl))
        {
            return NormalizeMetadataDdl(sourceSchema.NativeCreateTableDdl, targetOwner, targetTableName, autoIncrementSeed);
        }

        if (sourceConnection is not null && !string.IsNullOrWhiteSpace(sourceConnection.Host))
        {
            try
            {
                await using var conn = new OracleConnection(_connectionStringGuard.BuildSafeConnectionString(sourceConnection));
                await conn.OpenAsync(ct).ConfigureAwait(false);

                const string setupPlSql = """
                    BEGIN
                        DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'STORAGE', FALSE);
                        DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'TABLESPACE', FALSE);
                        DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'SEGMENT_ATTRIBUTES', FALSE);
                        DBMS_METADATA.SET_TRANSFORM_PARAM(DBMS_METADATA.SESSION_TRANSFORM, 'SQLTERMINATOR', FALSE);
                    END;
                    """;

                await using (var initCmd = new OracleCommand(setupPlSql, conn) { CommandTimeout = sourceConnection.EffectiveCommandTimeoutSeconds })
                {
                    await initCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using var ddlCmd = new OracleCommand("SELECT DBMS_METADATA.GET_DDL('TABLE', :tbl, :owner) FROM DUAL", conn)
                {
                    BindByName = true,
                    CommandTimeout = sourceConnection.EffectiveCommandTimeoutSeconds
                };
                ddlCmd.Parameters.Add(new OracleParameter("tbl", sourceSchema.TableName));
                ddlCmd.Parameters.Add(new OracleParameter("owner", sourceSchema.SchemaName ?? ResolveEffectiveOwner(sourceConnection, null)));

                string? rawDdl = Convert.ToString(await ddlCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(rawDdl))
                {
                    return NormalizeMetadataDdl(rawDdl, targetOwner, targetTableName, autoIncrementSeed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "DBMS_METADATA.GET_DDL 提取受限，回退基于目录列定义拼装同构 Oracle CREATE TABLE");
            }
        }

        return BuildOracleCreateTableDdl(targetOwner, targetTableName, sourceSchema.Columns, true, OracleEmptyStringPolicy.RelaxColumnNullability, false, autoIncrementSeed);
    }

    /// <summary>生成异构创建 Oracle 目标表的标准 DDL（显式采用 <c>VARCHAR2(N CHAR)</c> 字符语义与 <c>GENERATED BY DEFAULT AS IDENTITY</c>）。</summary>
    public Task<string> GenerateHeterogeneousCreateTableDdlAsync(
        ResolvedConnectionContext targetConnection,
        TableSchema targetSchema,
        OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability,
        long? autoIncrementSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetSchema);
        string? owner = !string.IsNullOrWhiteSpace(targetSchema.SchemaName)
            ? targetSchema.SchemaName
            : (targetConnection is not null ? ResolveEffectiveOwner(targetConnection, null) : null);

        return Task.FromResult(BuildOracleCreateTableDdl(owner, targetSchema.TableName, targetSchema.Columns, false, oracleEmptyStringPolicy, true, autoIncrementSeed));
    }

    /// <summary>对比期望结构与既有 Oracle 目标表：自动修正 <c>GENERATED ALWAYS</c> 为 <c>BY DEFAULT</c>，放行安全加列与扩宽，阻断破坏性变更。</summary>
    public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema)
    {
        string qualifiedTable = FormatTableName(existingTargetSchema.SchemaName, existingTargetSchema.TableName);
        var diffs = SqlDialectHelper.BuildRelationalSchemaDiffs(
            desiredTargetSchema,
            existingTargetSchema,
            DbEngine.Oracle,
            desiredCol => $"ALTER TABLE {qualifiedTable} ADD ({QuoteIdentifier(desiredCol.Name)} {MapCanonicalToOracleType(desiredCol)} NULL)",
            (existingCol, desiredCap) => desiredCap <= 1000
                ? $"ALTER TABLE {qualifiedTable} MODIFY ({QuoteIdentifier(existingCol.Name)} VARCHAR2({desiredCap} CHAR))"
                : null);

        var desiredByName = desiredTargetSchema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var existingCol in existingTargetSchema.Columns)
        {
            if (!desiredByName.TryGetValue(existingCol.Name, out var desiredCol))
            {
                continue;
            }

            // 若既有 Oracle 表自增列为 GENERATED ALWAYS，显式同步主键会触发 ORA-32795，必须在写入前自动调整为 BY DEFAULT
            if (existingCol.IsIdentityAlways)
            {
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.AdjustIdentityMode,
                    ColumnName = existingCol.Name,
                    IsDestructive = false,
                    Description = $"将自增主键列 '{existingCol.Name}' 从 GENERATED ALWAYS 调整为 GENERATED BY DEFAULT。",
                    SqlStatement = $"ALTER TABLE {qualifiedTable} MODIFY ({QuoteIdentifier(existingCol.Name)} GENERATED BY DEFAULT AS IDENTITY)"
                });
            }

            if (desiredCol.CanonicalType == CanonicalDataType.String &&
                desiredCol.IsNullable && !existingCol.IsNullable && !existingCol.IsPrimaryKey)
            {
                diffs.Add(new SchemaDiffItem
                {
                    DiffType = SchemaDiffType.RelaxNullability,
                    ColumnName = existingCol.Name,
                    IsDestructive = false,
                    Description = $"放宽列 '{existingCol.Name}' 为可空以兼容空字符串映射。",
                    SqlStatement = $"ALTER TABLE {qualifiedTable} MODIFY ({QuoteIdentifier(existingCol.Name)} NULL)"
                });
            }
        }

        return diffs;
    }

    internal static string BuildOracleCreateTableDdl(
        string? owner,
        string tableName,
        IReadOnlyList<ColumnSchema> columns,
        bool useNativeType,
        OracleEmptyStringPolicy emptyStringPolicy,
        bool isHeterogeneous,
        long? autoIncrementSeed)
    {
        string qualifiedTable = string.IsNullOrWhiteSpace(owner)
            ? QuoteOracleIdentifier(tableName)
            : $"{QuoteOracleIdentifier(owner)}.{QuoteOracleIdentifier(tableName)}";

        var sb = new StringBuilder(512).AppendLine($"CREATE TABLE {qualifiedTable} (");
        var defs = new List<string>(columns.Count + 1);

        foreach (var col in columns.OrderBy(c => c.Ordinal))
        {
            string oraType = useNativeType && !string.IsNullOrWhiteSpace(col.NativeType) ? col.NativeType : MapCanonicalToOracleType(col);
            bool canIdentity = col.IsAutoIncrement &&
                               col.CanonicalType is CanonicalDataType.Int16 or CanonicalDataType.Int32 or CanonicalDataType.Int64 or CanonicalDataType.Decimal;

            // Oracle 建表统一采用 GENERATED BY DEFAULT AS IDENTITY，禁止 GENERATED ALWAYS 拒绝显式主键写入
            string identityClause = canIdentity ? $" GENERATED BY DEFAULT AS IDENTITY (START WITH {autoIncrementSeed ?? 1})" : string.Empty;
            bool relaxNull = isHeterogeneous && emptyStringPolicy == OracleEmptyStringPolicy.RelaxColumnNullability &&
                             !col.IsPrimaryKey && col.CanonicalType is CanonicalDataType.String or CanonicalDataType.Json;
            bool isNullable = !col.IsPrimaryKey && !canIdentity && (col.IsNullable || relaxNull);
            string nullClause = canIdentity ? string.Empty : (isNullable ? " NULL" : " NOT NULL");

            defs.Add($"    {QuoteOracleIdentifier(col.Name)} {oraType}{identityClause}{nullClause}");
        }

        var pkCols = columns
            .Where(c => c.IsPrimaryKey)
            .OrderBy(c => c.PrimaryKeyOrdinal ?? int.MaxValue)
            .ThenBy(c => c.Ordinal)
            .Select(c => QuoteOracleIdentifier(c.Name))
            .ToList();

        if (pkCols.Count > 0)
        {
            defs.Add($"    PRIMARY KEY ({string.Join(", ", pkCols)})");
        }

        // ODP.NET 执行单条 DDL 严禁携带末尾分号，否则报 ORA-00911 / ORA-00922
        sb.AppendLine(string.Join("," + Environment.NewLine, defs)).Append(')');
        return sb.ToString();
    }

    internal static string ResolveEffectiveOwner(ResolvedConnectionContext connection, string? schemaOverride) =>
        !string.IsNullOrWhiteSpace(schemaOverride)
            ? schemaOverride
            : (!string.IsNullOrWhiteSpace(connection.DefaultSchema) ? connection.DefaultSchema : connection.Username.ToUpperInvariant());

    /// <summary>
    /// 标准化 <c>DBMS_METADATA.GET_DDL</c> 返回的同构建表 DDL：
    /// 1. 强制改写 <c>GENERATED ALWAYS</c> 为 <c>GENERATED BY DEFAULT</c>；
    /// 2. 剥离跨环境表空间子句与具名约束名（避免同 Schema 克隆触发 <c>ORA-02264</c> 约束重名）；
    /// 3. 无论 <c>sourceOwner</c> 是否为空，均通过正则强制替换为目标 <c>"OWNER"."TABLE"</c>；
    /// 4. 若提供 <paramref name="autoIncrementSeed"/>，自动校准自增列的 <c>START WITH</c> 初始种子。
    /// </summary>
    internal string NormalizeMetadataDdl(string rawDdl, string targetOwner, string targetTable, long? autoIncrementSeed = null)
    {
        string normalized = rawDdl.Trim().TrimEnd('/', ';', ' ', '\r', '\n');
        normalized = GeneratedAlwaysRegex().Replace(normalized, "GENERATED BY DEFAULT AS IDENTITY");
        normalized = TablespaceClauseRegex().Replace(normalized, string.Empty);

        // 强制正则替换建表头部的目标属主与表名（彻底解决 sourceOwner 为空时跳过替换的问题）
        normalized = CreateTableHeaderRegex().Replace(
            normalized,
            $"CREATE TABLE {QuoteIdentifier(targetOwner)}.{QuoteIdentifier(targetTable)}",
            count: 1);

        // 剥离具名约束前缀（如 CONSTRAINT "PK_ORDERS" PRIMARY KEY -> PRIMARY KEY），避免同 Schema 克隆报 ORA-02264 名称冲突
        normalized = NamedConstraintPrefixRegex().Replace(normalized, string.Empty);

        if (autoIncrementSeed.HasValue)
        {
            long safeSeed = Math.Max(1L, autoIncrementSeed.Value);
            if (IdentityStartWithRegex().IsMatch(normalized))
            {
                normalized = IdentityStartWithRegex().Replace(normalized, $"START WITH {safeSeed}", count: 1);
            }
            else if (GeneratedByDefaultRegex().IsMatch(normalized))
            {
                normalized = GeneratedByDefaultRegex().Replace(
                    normalized,
                    $"GENERATED BY DEFAULT AS IDENTITY (START WITH {safeSeed})",
                    count: 1);
            }
        }

        return normalized.Trim();
    }

    private static string MapCanonicalToOracleType(ColumnSchema col) => col.CanonicalType switch
    {
        CanonicalDataType.Boolean => "NUMBER(1)",
        CanonicalDataType.Int16 => "NUMBER(5)",
        CanonicalDataType.Int32 => "NUMBER(10)",
        CanonicalDataType.Int64 => "NUMBER(19)",
        CanonicalDataType.Int128 => "NUMBER(38)",
        CanonicalDataType.Float => "BINARY_FLOAT",
        CanonicalDataType.Double => "BINARY_DOUBLE",
        CanonicalDataType.Decimal => $"NUMBER({Math.Clamp(col.Precision ?? 19, 1, 38)}, {Math.Clamp(col.Scale ?? 4, 0, Math.Clamp(col.Precision ?? 19, 1, 38))})",
        // Oracle 显式指定 CHAR 字符语义防止多字节 UTF-8 中文撑爆默认 BYTE 上限；超 1000 字符非键列升级 CLOB
        CanonicalDataType.String when col.IsPrimaryKey => $"VARCHAR2({(col.MaxLength is > 0 and <= 1000 ? col.MaxLength.Value : 255)} CHAR)",
        CanonicalDataType.String => col.MaxLength is > 0 and <= 1000 ? $"VARCHAR2({col.MaxLength.Value} CHAR)" : "CLOB",
        CanonicalDataType.Bytes => "BLOB",
        CanonicalDataType.DateOnly => "DATE",
        CanonicalDataType.TimeOnly => "VARCHAR2(32 CHAR)",
        CanonicalDataType.DateTimeUnspecified => "TIMESTAMP(6)",
        CanonicalDataType.DateTimeUtc => "TIMESTAMP(6) WITH TIME ZONE",
        CanonicalDataType.Guid => "VARCHAR2(36 CHAR)",
        _ => "CLOB"
    };

    private static string FormatOracleNativeType(string dataType, int? charOrByteLen, int? precision, int? scale) => dataType switch
    {
        "VARCHAR2" or "CHAR" => $"{dataType}({charOrByteLen ?? 255} CHAR)",
        "NVARCHAR2" or "NCHAR" or "RAW" => $"{dataType}({charOrByteLen ?? 255})",
        "NUMBER" when precision.HasValue && scale.HasValue => scale.Value == 0 ? $"NUMBER({precision.Value})" : $"NUMBER({precision.Value}, {scale.Value})",
        _ => dataType
    };

    /// <summary>
    /// 将 Oracle 原生类型与精度映射为标准中间类型：
    /// <c>NUMBER(5/10/19)</c> 值域分别超过 <see cref="short.MaxValue"/> / <see cref="int.MaxValue"/> / <see cref="long.MaxValue"/>，
    /// 故严格按 <c>&lt;=4 -&gt; Int16</c>、<c>&lt;=9 -&gt; Int32</c>、<c>&lt;=18 -&gt; Int64</c> 映射，其余归入 <see cref="CanonicalDataType.Decimal"/> 防止读取溢出。
    /// </summary>
    internal static CanonicalDataType MapOracleToCanonicalType(string dataType, int? precision, int? scale) => dataType switch
    {
        "NUMBER" when (scale is null or 0) && precision == 1 => CanonicalDataType.Boolean,
        "NUMBER" when (scale is null or 0) && precision is <= 4 => CanonicalDataType.Int16,
        "NUMBER" when (scale is null or 0) && precision is <= 9 => CanonicalDataType.Int32,
        "NUMBER" when (scale is null or 0) && precision is <= 18 => CanonicalDataType.Int64,
        "NUMBER" => CanonicalDataType.Decimal,
        "BINARY_FLOAT" => CanonicalDataType.Float,
        "BINARY_DOUBLE" or "FLOAT" => CanonicalDataType.Double,
        "RAW" or "BLOB" or "LONG RAW" => CanonicalDataType.Bytes,
        _ when dataType.Contains("WITH", StringComparison.OrdinalIgnoreCase) && dataType.Contains("TIME ZONE", StringComparison.OrdinalIgnoreCase) => CanonicalDataType.DateTimeUtc,
        _ when dataType == "DATE" || dataType.StartsWith("TIMESTAMP", StringComparison.OrdinalIgnoreCase) => CanonicalDataType.DateTimeUnspecified,
        "JSON" => CanonicalDataType.Json,
        _ => CanonicalDataType.String
    };
}
