using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Adapters.SqlServer;

/// <summary>
/// Microsoft SQL Server 方言元数据探查器、标识符安全转义器与同构/异构 DDL 生成器。
/// </summary>
public sealed class SqlServerSchemaProvider : IDbDialectSchemaProvider
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<SqlServerSchemaProvider> _logger;

    /// <summary>
    /// 初始化 <see cref="SqlServerSchemaProvider"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public SqlServerSchemaProvider(
        IConnectionStringGuard connectionStringGuard,
        ILogger<SqlServerSchemaProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前方言提供程序对应的数据库引擎（<see cref="DbEngine.SqlServer"/>）。</summary>
    public DbEngine Engine => DbEngine.SqlServer;

    /// <summary>
    /// 使用 SQL Server 方括号规则转义单个标识符，并将内部的右方括号 <c>]</c> 双写转义为 <c>]]</c>。
    /// </summary>
    /// <param name="identifier">待转义的原始标识符。</param>
    /// <returns>方言安全转义后的标识符。</returns>
    public string QuoteIdentifier(string identifier) => QuoteSqlServerIdentifier(identifier);

    /// <summary>供同程序集 SQL Server 读写器直接调用的静态方括号安全转义方法。</summary>
    internal static string QuoteSqlServerIdentifier(string identifier)
    {
        SqlDialectHelper.ValidateIdentifier(identifier, nameof(identifier));
        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    /// <summary>格式化包含 Schema 的 SQL Server 完整表名（默认 Schema 为 <c>dbo</c>）。</summary>
    public string FormatTableName(string? schemaName, string tableName)
    {
        string effectiveSchema = string.IsNullOrWhiteSpace(schemaName) ? "dbo" : schemaName;
        return $"{QuoteIdentifier(effectiveSchema)}.{QuoteIdentifier(tableName)}";
    }

    /// <summary>测试目标 SQL Server 连接可用性并读取实例版本横幅。</summary>
    public async Task<ConnectionTestResult> TestConnectionAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var sw = Stopwatch.StartNew();

        try
        {
            await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = new SqlCommand("SELECT @@VERSION;", conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
            string? banner = Convert.ToString(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            sw.Stop();
            return new ConnectionTestResult
            {
                IsSuccess = true,
                ServerVersion = banner?.Split('\n')[0].Trim() ?? conn.ServerVersion,
                LatencyMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            string safeMessage = SqlDialectHelper.SanitizeErrorMessage(ex.Message, connection.DecryptedPassword);
            _logger.LogWarning("SQL Server 数据源 '{DataSource}' 连通性测试失败: {Message}", connection.DataSourceName, safeMessage);
            return new ConnectionTestResult
            {
                IsSuccess = false,
                LatencyMs = sw.ElapsedMilliseconds,
                ErrorMessage = $"SQL Server 连接失败：{safeMessage}"
            };
        }
    }

    /// <summary>列出当前 SQL Server 实例中处于在线状态的数据库清单（用户库优先，排除 tempdb/model/msdb）。</summary>
    public async Task<IReadOnlyList<string>> GetDatabasesAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // 仅返回 state = 0 (ONLINE) 且具备访问权限的数据库，业务库排在 master 之前方便下拉选择。
        const string sql = """
            SELECT name
            FROM sys.databases
            WHERE state = 0
              AND name NOT IN ('tempdb', 'model', 'msdb')
              AND HAS_DBACCESS(name) = 1
            ORDER BY CASE WHEN name = 'master' THEN 1 ELSE 0 END, name;
            """;

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };

        var databases = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                databases.Add(reader.GetString(0));
            }
        }

        return databases;
    }

    /// <summary>列出指定 Schema 下的所有用户表及估算行数。</summary>
    public async Task<IReadOnlyList<TableSummary>> GetTablesAsync(
        ResolvedConnectionContext connection,
        string? schemaName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string? filterSchema = string.IsNullOrWhiteSpace(schemaName) ? connection.DefaultSchema : schemaName;

        const string sql = """
            SELECT
                s.name, t.name, CAST(ep.value AS NVARCHAR(1000)), SUM(p.rows)
            FROM sys.tables t
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            LEFT JOIN sys.partitions p ON t.object_id = p.object_id AND p.index_id IN (0, 1)
            LEFT JOIN sys.extended_properties ep ON ep.major_id = t.object_id AND ep.minor_id = 0 AND ep.name = 'MS_Description'
            WHERE t.is_ms_shipped = 0 AND (@schema IS NULL OR s.name = @schema)
            GROUP BY s.name, t.name, CAST(ep.value AS NVARCHAR(1000))
            ORDER BY s.name, t.name;
            """;

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        cmd.Parameters.AddWithValue("@schema", (object?)filterSchema ?? DBNull.Value);

        var result = new List<TableSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new TableSummary(
                reader.GetString(0),
                reader.GetString(1),
                await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetString(2),
                await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetInt64(3)));
        }

        return result;
    }

    /// <summary>探查单张 SQL Server 表的完整列定义、复合主键顺序与自增属性；表不存在时返回 <see langword="null"/>。</summary>
    public async Task<TableSchema?> InspectTableSchemaAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SqlDialectHelper.ValidateIdentifier(tableName, nameof(tableName));
        string effectiveSchema = string.IsNullOrWhiteSpace(schemaName)
            ? (string.IsNullOrWhiteSpace(connection.DefaultSchema) ? "dbo" : connection.DefaultSchema)
            : schemaName;

        const string sql = """
            SELECT
                s.name, t.name, c.name, c.column_id, ty.name,
                c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity,
                ic.key_ordinal, dc.definition, CAST(ep.value AS NVARCHAR(1000))
            FROM sys.tables t
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            INNER JOIN sys.columns c ON t.object_id = c.object_id
            INNER JOIN sys.types ty ON c.user_type_id = ty.user_type_id
            LEFT JOIN sys.indexes i ON t.object_id = i.object_id AND i.is_primary_key = 1
            LEFT JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id AND c.column_id = ic.column_id
            LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            LEFT JOIN sys.extended_properties ep ON ep.major_id = t.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description'
            WHERE s.name = @schema AND t.name = @table
            ORDER BY c.column_id;
            """;

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        cmd.Parameters.AddWithValue("@schema", effectiveSchema);
        cmd.Parameters.AddWithValue("@table", tableName);

        var columns = new List<ColumnSchema>();
        string? actualSchema = null;
        string? actualTable = null;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            actualSchema ??= reader.GetString(0);
            actualTable ??= reader.GetString(1);

            string typeName = reader.GetString(4).ToLowerInvariant();
            short rawMaxBytes = reader.GetInt16(5);
            byte precision = reader.GetByte(6);
            byte scale = reader.GetByte(7);
            int? pkOrdinal = await reader.IsDBNullAsync(10, ct).ConfigureAwait(false) ? null : (int)reader.GetByte(10);

            // SQL Server sys.columns.max_length 对 nvarchar/nchar 按 UTF-16 字节数记录（-1 代表 MAX），需折半还原字符数
            int? charOrByteLen = rawMaxBytes == -1 ? -1 : (typeName is "nvarchar" or "nchar" ? rawMaxBytes / 2 : rawMaxBytes);

            columns.Add(new ColumnSchema
            {
                Name = reader.GetString(2),
                Ordinal = reader.GetInt32(3),
                NativeType = FormatSqlServerNativeType(typeName, charOrByteLen, precision, scale),
                CanonicalType = MapToCanonicalType(typeName),
                MaxLength = typeName is "varchar" or "nvarchar" or "char" or "nchar" or "varbinary" or "binary" ? charOrByteLen : null,
                Precision = precision > 0 ? precision : null,
                Scale = scale > 0 || typeName is "decimal" or "numeric" ? scale : null,
                IsNullable = reader.GetBoolean(8),
                IsAutoIncrement = reader.GetBoolean(9),
                IsPrimaryKey = pkOrdinal is > 0,
                PrimaryKeyOrdinal = pkOrdinal,
                DefaultExpression = await reader.IsDBNullAsync(11, ct).ConfigureAwait(false) ? null : reader.GetString(11),
                Comment = await reader.IsDBNullAsync(12, ct).ConfigureAwait(false) ? null : reader.GetString(12)
            });
        }

        return columns.Count == 0
            ? null
            : new TableSchema { Engine = DbEngine.SqlServer, SchemaName = actualSchema ?? effectiveSchema, TableName = actualTable ?? tableName, Columns = columns };
    }

    /// <summary>在不扫描表数据的前提下，通过 <see cref="CommandBehavior.SchemaOnly"/> 探查 SQL Server 自定义查询的结果集列结构。</summary>
    public async Task<TableSchema> InspectQuerySchemaAsync(
        ResolvedConnectionContext connection,
        string querySql,
        string? virtualTableName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string normalizedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(querySql);

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(normalizedSql, conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        };

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false);
        var dbColumns = await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false);

        return SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.SqlServer,
            dbColumns.ToList(),
            virtualTableName ?? "custom_query",
            MapDbColumnToSchema);
    }

    private static ColumnSchema MapDbColumnToSchema(DbColumn col)
    {
        string rawType = (col.DataTypeName ?? string.Empty).Trim().ToLowerInvariant();
        int dotIdx = rawType.LastIndexOf('.');
        string baseType = dotIdx >= 0 ? rawType[(dotIdx + 1)..] : rawType;
        int parenIdx = baseType.IndexOf('(');
        if (parenIdx >= 0)
        {
            baseType = baseType[..parenIdx].Trim();
        }

        CanonicalDataType canonical = string.IsNullOrWhiteSpace(baseType)
            ? SqlDialectHelper.MapClrTypeToCanonicalType(col.DataType)
            : MapToCanonicalType(baseType);

        int? maxLength = null;
        if (canonical is CanonicalDataType.String or CanonicalDataType.Bytes or CanonicalDataType.Json)
        {
            maxLength = col.ColumnSize switch
            {
                null => null,
                <= 0 or >= 1_000_000 => -1,
                var v => v
            };
        }

        int? precision = col.NumericPrecision is > 0 ? col.NumericPrecision : null;
        int? scale = col.NumericScale is >= 0 && col.NumericScale != 255 ? col.NumericScale : null;
        string nativeType = string.IsNullOrWhiteSpace(baseType)
            ? canonical.ToString().ToLowerInvariant()
            : FormatSqlServerNativeType(baseType, maxLength, (byte)Math.Clamp(precision ?? 0, 0, 255), (byte)Math.Clamp(scale ?? 0, 0, 255));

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

    /// <summary>查询自增列当前最大值（空表返回 <see langword="null"/>，存在 <c>0</c> 值时精确返回 <c>0</c>）。</summary>
    public async Task<long?> GetMaxAutoIncrementValueAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        string autoIncrementColumn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string sql = $"SELECT CONVERT(BIGINT, MAX({QuoteIdentifier(autoIncrementColumn)})) FROM {FormatTableName(schemaName, tableName)};";

        await using var conn = new SqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>生成 SQL Server 同构无损建表语句，完整保留原生类型、默认值、主键顺序与自增属性。</summary>
    public Task<string> GenerateHomogeneousCreateTableDdlAsync(
        ResolvedConnectionContext sourceConnection,
        ResolvedConnectionContext targetConnection,
        TableSchema sourceSchema,
        string? targetSchemaName,
        string targetTableName,
        long? autoIncrementSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceSchema);
        return Task.FromResult(BuildCreateTableDdl(targetSchemaName, targetTableName, sourceSchema.Columns, useNativeType: true, autoIncrementSeed));
    }

    /// <summary>按标准中间类型映射矩阵生成跨库创建 SQL Server 目标表的 DDL。</summary>
    public Task<string> GenerateHeterogeneousCreateTableDdlAsync(
        ResolvedConnectionContext targetConnection,
        TableSchema targetSchema,
        OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability,
        long? autoIncrementSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetSchema);
        return Task.FromResult(BuildCreateTableDdl(targetSchema.SchemaName, targetSchema.TableName, targetSchema.Columns, useNativeType: false, autoIncrementSeed));
    }

    /// <summary>对比期望结构与既有目标表，仅放行新增列与非主键字符串安全扩宽，其余冲突一律标记为破坏性阻断。</summary>
    public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema)
    {
        string qualifiedTable = FormatTableName(existingTargetSchema.SchemaName, existingTargetSchema.TableName);
        return SqlDialectHelper.BuildRelationalSchemaDiffs(
            desiredTargetSchema,
            existingTargetSchema,
            DbEngine.SqlServer,
            desiredCol => $"ALTER TABLE {qualifiedTable} ADD {QuoteIdentifier(desiredCol.Name)} {MapCanonicalToSqlServerType(desiredCol)} NULL;",
            (existingCol, desiredCap) =>
            {
                string widened = desiredCap > 4000 ? "NVARCHAR(MAX)" : $"NVARCHAR({desiredCap})";
                string nullClause = existingCol.IsNullable ? "NULL" : "NOT NULL";
                return $"ALTER TABLE {qualifiedTable} ALTER COLUMN {QuoteIdentifier(existingCol.Name)} {widened} {nullClause};";
            });
    }

    private string BuildCreateTableDdl(
        string? schemaName,
        string tableName,
        IReadOnlyList<ColumnSchema> columns,
        bool useNativeType,
        long? autoIncrementSeed)
    {
        string effectiveSchema = string.IsNullOrWhiteSpace(schemaName) ? "dbo" : schemaName;
        string quotedSchema = QuoteIdentifier(effectiveSchema);
        string qualifiedTable = FormatTableName(effectiveSchema, tableName);

        var sb = new StringBuilder(512);
        sb.AppendLine($"IF SCHEMA_ID(N'{effectiveSchema.Replace("'", "''", StringComparison.Ordinal)}') IS NULL EXEC(N'CREATE SCHEMA {quotedSchema.Replace("'", "''", StringComparison.Ordinal)}');");
        sb.AppendLine($"CREATE TABLE {qualifiedTable} (");

        var defs = new List<string>(columns.Count + 1);
        foreach (var col in columns.OrderBy(c => c.Ordinal))
        {
            string sqlType = useNativeType && !string.IsNullOrWhiteSpace(col.NativeType) ? col.NativeType : MapCanonicalToSqlServerType(col);
            bool canIdentity = col.IsAutoIncrement && col.CanonicalType is CanonicalDataType.Int16 or CanonicalDataType.Int32 or CanonicalDataType.Int64 or CanonicalDataType.Decimal;
            string identityClause = canIdentity ? $" IDENTITY({autoIncrementSeed ?? 1}, 1)" : string.Empty;
            string nullClause = col.IsNullable && !col.IsPrimaryKey && !canIdentity ? "NULL" : "NOT NULL";
            string defaultClause = useNativeType && !canIdentity && !string.IsNullOrWhiteSpace(col.DefaultExpression)
                ? $" DEFAULT {col.DefaultExpression}"
                : string.Empty;

            defs.Add($"    {QuoteIdentifier(col.Name)} {sqlType}{identityClause} {nullClause}{defaultClause}");
        }

        var pkCols = columns
            .Where(c => c.IsPrimaryKey)
            .OrderBy(c => c.PrimaryKeyOrdinal ?? int.MaxValue)
            .ThenBy(c => c.Ordinal)
            .Select(c => QuoteIdentifier(c.Name))
            .ToList();

        // 使用无名表级 PRIMARY KEY 定义，避免同一 Schema 下正式表与影子表发生约束重名冲突
        if (pkCols.Count > 0)
        {
            defs.Add($"    PRIMARY KEY ({string.Join(", ", pkCols)})");
        }

        sb.AppendLine(string.Join("," + Environment.NewLine, defs));
        sb.Append(");");
        return sb.ToString();
    }

    private static string MapCanonicalToSqlServerType(ColumnSchema col) => col.CanonicalType switch
    {
        CanonicalDataType.Boolean => "BIT",
        CanonicalDataType.Int16 => "SMALLINT",
        CanonicalDataType.Int32 => "INT",
        CanonicalDataType.Int64 => "BIGINT",
        CanonicalDataType.Int128 => "DECIMAL(38, 0)",
        CanonicalDataType.Float => "REAL",
        CanonicalDataType.Double => "FLOAT(53)",
        CanonicalDataType.Decimal => $"DECIMAL({Math.Clamp(col.Precision ?? 18, 1, 38)}, {Math.Clamp(col.Scale ?? 4, 0, Math.Clamp(col.Precision ?? 18, 1, 38))})",
        // SQL Server 聚集主键索引键总长上限为 900 字节（NVARCHAR(450)），因此对主键文本列安全封顶
        CanonicalDataType.String when col.IsPrimaryKey => $"NVARCHAR({(col.MaxLength is > 0 and <= 450 ? col.MaxLength.Value : 255)})",
        CanonicalDataType.String => col.MaxLength is > 0 and <= 4000 ? $"NVARCHAR({col.MaxLength.Value})" : "NVARCHAR(MAX)",
        CanonicalDataType.Bytes => col.IsPrimaryKey ? "VARBINARY(450)" : "VARBINARY(MAX)",
        CanonicalDataType.DateOnly => "DATE",
        CanonicalDataType.TimeOnly => "TIME(6)",
        CanonicalDataType.DateTimeUnspecified => "DATETIME2(6)",
        CanonicalDataType.DateTimeUtc => "DATETIMEOFFSET(6)",
        CanonicalDataType.Guid => "UNIQUEIDENTIFIER",
        _ => "NVARCHAR(MAX)"
    };

    private static string FormatSqlServerNativeType(string typeName, int? length, byte precision, byte scale) => typeName switch
    {
        "varchar" or "nvarchar" or "char" or "nchar" or "varbinary" or "binary" =>
            length == -1 ? $"{typeName}(max)" : $"{typeName}({length ?? 255})",
        "decimal" or "numeric" => $"{typeName}({precision}, {scale})",
        "datetime2" or "datetimeoffset" or "time" => $"{typeName}({scale})",
        _ => typeName
    };

    private static CanonicalDataType MapToCanonicalType(string typeName) => typeName switch
    {
        "bit" => CanonicalDataType.Boolean,
        "tinyint" or "smallint" => CanonicalDataType.Int16,
        "int" => CanonicalDataType.Int32,
        "bigint" => CanonicalDataType.Int64,
        "real" => CanonicalDataType.Float,
        "float" => CanonicalDataType.Double,
        "decimal" or "numeric" or "money" or "smallmoney" => CanonicalDataType.Decimal,
        "date" => CanonicalDataType.DateOnly,
        "time" => CanonicalDataType.TimeOnly,
        "datetimeoffset" => CanonicalDataType.DateTimeUtc,
        "datetime" or "datetime2" or "smalldatetime" => CanonicalDataType.DateTimeUnspecified,
        "uniqueidentifier" => CanonicalDataType.Guid,
        "binary" or "varbinary" or "image" or "rowversion" or "timestamp" => CanonicalDataType.Bytes,
        "json" => CanonicalDataType.Json,
        _ => CanonicalDataType.String
    };
}
