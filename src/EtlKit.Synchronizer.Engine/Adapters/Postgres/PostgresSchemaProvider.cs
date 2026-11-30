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
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace EtlKit.Synchronizer.Engine.Adapters.Postgres;

/// <summary>
/// PostgreSQL 方言元数据探查器、双引号标识符转义器与同构/异构 DDL 生成器。
/// </summary>
public sealed class PostgresSchemaProvider : IDbDialectSchemaProvider
{
    private readonly IConnectionStringGuard _connectionStringGuard;
    private readonly ILogger<PostgresSchemaProvider> _logger;

    /// <summary>
    /// 初始化 <see cref="PostgresSchemaProvider"/> 实例。
    /// </summary>
    /// <param name="connectionStringGuard">安全连接串构造卫士。</param>
    /// <param name="logger">日志记录器。</param>
    public PostgresSchemaProvider(
        IConnectionStringGuard connectionStringGuard,
        ILogger<PostgresSchemaProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionStringGuard);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionStringGuard = connectionStringGuard;
        _logger = logger;
    }

    /// <summary>当前方言提供程序对应的数据库引擎（<see cref="DbEngine.Postgres"/>）。</summary>
    public DbEngine Engine => DbEngine.Postgres;

    /// <summary>使用 PostgreSQL 双引号规则安全转义标识符（内部 <c>"</c> 转义为 <c>""</c>）。</summary>
    public string QuoteIdentifier(string identifier) => QuotePostgresIdentifier(identifier);

    /// <summary>供同程序集 PostgreSQL 读写器复用的静态双引号安全转义方法。</summary>
    internal static string QuotePostgresIdentifier(string identifier)
    {
        SqlDialectHelper.ValidateIdentifier(identifier, nameof(identifier));
        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>格式化包含 Schema 的 PostgreSQL 完整表名（默认 Schema 为 <c>public</c>）。</summary>
    public string FormatTableName(string? schemaName, string tableName)
    {
        string effectiveSchema = string.IsNullOrWhiteSpace(schemaName) ? "public" : schemaName;
        return $"{QuoteIdentifier(effectiveSchema)}.{QuoteIdentifier(tableName)}";
    }

    /// <summary>测试目标 PostgreSQL 连接并查询服务端版本信息。</summary>
    public async Task<ConnectionTestResult> TestConnectionAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var sw = Stopwatch.StartNew();

        try
        {
            await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT version();", conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
            string? version = Convert.ToString(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            sw.Stop();
            return new ConnectionTestResult
            {
                IsSuccess = true,
                ServerVersion = version ?? conn.PostgreSqlVersion.ToString(),
                LatencyMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            string safeMessage = SqlDialectHelper.SanitizeErrorMessage(ex.Message, connection.DecryptedPassword);
            _logger.LogWarning("PostgreSQL 数据源 '{DataSource}' 连通性测试失败: {Message}", connection.DataSourceName, safeMessage);
            return new ConnectionTestResult
            {
                IsSuccess = false,
                LatencyMs = sw.ElapsedMilliseconds,
                ErrorMessage = $"PostgreSQL 连接失败：{safeMessage}"
            };
        }
    }

    /// <summary>列出当前 PostgreSQL 实例中允许连接的非模板数据库清单（业务库排在 postgres 之前）。</summary>
    public async Task<IReadOnlyList<string>> GetDatabasesAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        const string sql = """
            SELECT datname
            FROM pg_catalog.pg_database
            WHERE datistemplate = false
              AND datallowconn = true
            ORDER BY CASE WHEN datname = 'postgres' THEN 1 ELSE 0 END, datname;
            """;

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };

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

    /// <summary>列出指定 Schema 下的所有用户普通表与分区主表。</summary>
    public async Task<IReadOnlyList<TableSummary>> GetTablesAsync(
        ResolvedConnectionContext connection,
        string? schemaName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string? filterSchema = string.IsNullOrWhiteSpace(schemaName) ? connection.DefaultSchema : schemaName;

        const string sql = """
            SELECT
                n.nspname, c.relname, obj_description(c.oid, 'pg_class'),
                CASE WHEN c.reltuples < 0 THEN NULL ELSE c.reltuples::bigint END
            FROM pg_catalog.pg_class c
            INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p') AND NOT c.relispartition
              AND n.nspname NOT IN ('pg_catalog', 'information_schema')
              AND n.nspname NOT LIKE 'pg_toast%'
              AND (@schema IS NULL OR n.nspname = @schema)
            ORDER BY n.nspname, c.relname;
            """;

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        // 必须显式指定 NpgsqlDbType.Text：当 filterSchema 为 null 时，无类型 DBNull 会使 PostgreSQL 无法推断 (@schema IS NULL OR ...) 中的参数类型并抛出 42P08。
        cmd.Parameters.Add("@schema", NpgsqlDbType.Text).Value = (object?)filterSchema ?? DBNull.Value;

        var list = new List<TableSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new TableSummary(
                reader.GetString(0),
                reader.GetString(1),
                await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetString(2),
                await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetInt64(3)));
        }

        return list;
    }

    /// <summary>探查单张 PostgreSQL 表的列定义、原生类型、复合主键顺序及 Identity/Serial 自增标志。</summary>
    public async Task<TableSchema?> InspectTableSchemaAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SqlDialectHelper.ValidateIdentifier(tableName, nameof(tableName));
        string effectiveSchema = string.IsNullOrWhiteSpace(schemaName)
            ? (string.IsNullOrWhiteSpace(connection.DefaultSchema) ? "public" : connection.DefaultSchema)
            : schemaName;

        const string sql = """
            SELECT
                n.nspname, c.relname, a.attname, a.attnum,
                pg_catalog.format_type(a.atttypid, a.atttypmod), t.typname,
                information_schema._pg_char_max_length(information_schema._pg_truetypid(a, t), information_schema._pg_truetypmod(a, t)),
                information_schema._pg_numeric_precision(information_schema._pg_truetypid(a, t), information_schema._pg_truetypmod(a, t)),
                information_schema._pg_numeric_scale(information_schema._pg_truetypid(a, t), information_schema._pg_truetypmod(a, t)),
                NOT a.attnotnull, a.attidentity::text,
                pg_catalog.pg_get_expr(ad.adbin, ad.adrelid),
                pk.pk_ordinal, col_description(c.oid, a.attnum)
            FROM pg_catalog.pg_class c
            INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            INNER JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            INNER JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_catalog.pg_attrdef ad ON ad.adrelid = c.oid AND ad.adnum = a.attnum
            LEFT JOIN LATERAL (
                -- pg_index.indkey 为 0 起始的 int2vector，直接调用 array_position 会导致首主键列返回 0 而被误判为非主键；
                -- 使用 unnest(...) WITH ORDINALITY 可保证跨版本返回严格的 1 起始主键序号。
                SELECT k.ord::int AS pk_ordinal
                FROM pg_catalog.pg_index i
                CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
                WHERE i.indrelid = c.oid AND i.indisprimary AND k.attnum = a.attnum
                LIMIT 1
            ) pk ON TRUE
            WHERE n.nspname = @schema AND c.relname = @table AND c.relkind IN ('r', 'p')
            ORDER BY a.attnum;
            """;

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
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

            string baseType = reader.GetString(5).ToLowerInvariant();
            string identityKind = await reader.IsDBNullAsync(10, ct).ConfigureAwait(false) ? string.Empty : reader.GetString(10).Trim();
            string? defaultExpr = await reader.IsDBNullAsync(11, ct).ConfigureAwait(false) ? null : reader.GetString(11);
            int? pkOrdinal = await reader.IsDBNullAsync(12, ct).ConfigureAwait(false) ? null : reader.GetInt32(12);
            bool isSerial = defaultExpr is not null && defaultExpr.StartsWith("nextval(", StringComparison.OrdinalIgnoreCase);

            columns.Add(new ColumnSchema
            {
                Name = reader.GetString(2),
                Ordinal = reader.GetInt16(3),
                NativeType = reader.GetString(4),
                CanonicalType = MapPostgresToCanonicalType(baseType),
                MaxLength = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetInt32(6),
                Precision = await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : reader.GetInt32(7),
                Scale = await reader.IsDBNullAsync(8, ct).ConfigureAwait(false) ? null : reader.GetInt32(8),
                IsNullable = reader.GetBoolean(9),
                IsPrimaryKey = pkOrdinal is > 0,
                PrimaryKeyOrdinal = pkOrdinal,
                IsAutoIncrement = identityKind is "a" or "d" || isSerial,
                IsIdentityAlways = identityKind == "a",
                DefaultExpression = isSerial ? null : defaultExpr,
                Comment = await reader.IsDBNullAsync(13, ct).ConfigureAwait(false) ? null : reader.GetString(13)
            });
        }

        return columns.Count == 0
            ? null
            : new TableSchema { Engine = DbEngine.Postgres, SchemaName = actualSchema ?? effectiveSchema, TableName = actualTable ?? tableName, Columns = columns };
    }

    /// <summary>在不扫描表数据的前提下，通过 <see cref="CommandBehavior.SchemaOnly"/> 探查 PostgreSQL 自定义查询的结果集列结构。</summary>
    public async Task<TableSchema> InspectQuerySchemaAsync(
        ResolvedConnectionContext connection,
        string querySql,
        string? virtualTableName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string normalizedSql = CustomQuerySqlGuard.ValidateReadOnlyQuery(querySql);

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(normalizedSql, conn)
        {
            CommandTimeout = connection.EffectiveCommandTimeoutSeconds
        };

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly, ct).ConfigureAwait(false);
        var dbColumns = await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false);

        return SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.Postgres,
            dbColumns.ToList(),
            virtualTableName ?? "custom_query",
            MapDbColumnToSchema);
    }

    private static ColumnSchema MapDbColumnToSchema(DbColumn col)
    {
        string rawType = (col.DataTypeName ?? string.Empty).Trim().ToLowerInvariant();
        CanonicalDataType canonical = MapPostgresQueryTypeToCanonical(rawType, col.DataType);

        int? maxLength = null;
        if (canonical is CanonicalDataType.String or CanonicalDataType.Bytes or CanonicalDataType.Json)
        {
            maxLength = col.ColumnSize switch
            {
                null or <= 0 or int.MaxValue => null,
                var v => v
            };
        }

        int? precision = col.NumericPrecision is > 0 ? col.NumericPrecision : null;
        int? scale = col.NumericScale is >= 0 ? col.NumericScale : null;

        return new ColumnSchema
        {
            Name = col.ColumnName ?? string.Empty,
            NativeType = string.IsNullOrWhiteSpace(rawType) ? canonical.ToString().ToLowerInvariant() : rawType,
            CanonicalType = canonical,
            MaxLength = maxLength,
            Precision = precision,
            Scale = scale,
            IsNullable = col.AllowDBNull ?? true
        };
    }

    private static CanonicalDataType MapPostgresQueryTypeToCanonical(string rawType, Type? clrType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return SqlDialectHelper.MapClrTypeToCanonicalType(clrType);
        }

        string normalized = rawType.Split('(')[0].Trim();
        return normalized switch
        {
            "bool" or "boolean" => CanonicalDataType.Boolean,
            "int2" or "smallint" => CanonicalDataType.Int16,
            "int4" or "integer" or "int" or "oid" => CanonicalDataType.Int32,
            "int8" or "bigint" => CanonicalDataType.Int64,
            "float4" or "real" => CanonicalDataType.Float,
            "float8" or "double precision" => CanonicalDataType.Double,
            "numeric" or "decimal" or "money" => CanonicalDataType.Decimal,
            "bytea" => CanonicalDataType.Bytes,
            "date" => CanonicalDataType.DateOnly,
            "time" or "timetz" or "time without time zone" or "time with time zone" => CanonicalDataType.TimeOnly,
            "timestamptz" or "timestamp with time zone" => CanonicalDataType.DateTimeUtc,
            "timestamp" or "timestamp without time zone" => CanonicalDataType.DateTimeUnspecified,
            "uuid" => CanonicalDataType.Guid,
            "json" or "jsonb" => CanonicalDataType.Json,
            "text" or "varchar" or "character varying" or "bpchar" or "character" or "char" or "name" => CanonicalDataType.String,
            _ => SqlDialectHelper.MapClrTypeToCanonicalType(clrType)
        };
    }

    /// <summary>查询自增列当前最大值（空表返回 <see langword="null"/>，最大值为 <c>0</c> 时精确返回 <c>0</c>）。</summary>
    public async Task<long?> GetMaxAutoIncrementValueAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        string autoIncrementColumn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string sql = $"SELECT MAX({QuoteIdentifier(autoIncrementColumn)})::bigint FROM {FormatTableName(schemaName, tableName)};";

        await using var conn = new NpgsqlConnection(_connectionStringGuard.BuildSafeConnectionString(connection));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = connection.EffectiveCommandTimeoutSeconds };
        object? val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is null or DBNull ? null : Convert.ToInt64(val, CultureInfo.InvariantCulture);
    }

    /// <summary>生成 PostgreSQL 同构无损建表 DDL，完整保留原生类型（如 <c>jsonb</c>、<c>uuid</c>、<c>timestamptz</c>）与主键。</summary>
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

    /// <summary>生成异构创建 PostgreSQL 目标表的标准 DDL。</summary>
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

    /// <summary>对比期望结构与既有 PostgreSQL 表，仅对新增列或非主键字符串扩宽生成自动变更，其余标记为破坏性阻断。</summary>
    public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema)
    {
        string qualifiedTable = FormatTableName(existingTargetSchema.SchemaName, existingTargetSchema.TableName);
        return SqlDialectHelper.BuildRelationalSchemaDiffs(
            desiredTargetSchema,
            existingTargetSchema,
            DbEngine.Postgres,
            desiredCol => $"ALTER TABLE {qualifiedTable} ADD COLUMN {QuoteIdentifier(desiredCol.Name)} {MapCanonicalToPostgresType(desiredCol)} NULL;",
            (existingCol, desiredCap) =>
            {
                string widened = desiredCap == int.MaxValue ? "TEXT" : $"VARCHAR({desiredCap})";
                return $"ALTER TABLE {qualifiedTable} ALTER COLUMN {QuoteIdentifier(existingCol.Name)} TYPE {widened};";
            });
    }

    private string BuildCreateTableDdl(
        string? schemaName,
        string tableName,
        IReadOnlyList<ColumnSchema> columns,
        bool useNativeType,
        long? autoIncrementSeed)
    {
        string effectiveSchema = string.IsNullOrWhiteSpace(schemaName) ? "public" : schemaName;
        string quotedSchema = QuoteIdentifier(effectiveSchema);
        string qualifiedTable = FormatTableName(effectiveSchema, tableName);

        var sb = new StringBuilder(512);
        sb.AppendLine($"CREATE SCHEMA IF NOT EXISTS {quotedSchema};");
        sb.AppendLine($"CREATE TABLE {qualifiedTable} (");

        var defs = new List<string>(columns.Count + 1);
        foreach (var col in columns.OrderBy(c => c.Ordinal))
        {
            string pgType = useNativeType && !string.IsNullOrWhiteSpace(col.NativeType) ? col.NativeType : MapCanonicalToPostgresType(col);
            bool canIdentity = col.IsAutoIncrement && col.CanonicalType is CanonicalDataType.Int16 or CanonicalDataType.Int32 or CanonicalDataType.Int64;
            string identityClause = canIdentity ? $" GENERATED BY DEFAULT AS IDENTITY (START WITH {autoIncrementSeed ?? 1})" : string.Empty;
            string nullClause = col.IsNullable && !col.IsPrimaryKey && !canIdentity ? "NULL" : "NOT NULL";
            string defaultClause = useNativeType && !canIdentity && !string.IsNullOrWhiteSpace(col.DefaultExpression)
                ? $" DEFAULT {col.DefaultExpression}"
                : string.Empty;

            defs.Add($"    {QuoteIdentifier(col.Name)} {pgType}{identityClause} {nullClause}{defaultClause}");
        }

        var pkCols = columns
            .Where(c => c.IsPrimaryKey)
            .OrderBy(c => c.PrimaryKeyOrdinal ?? int.MaxValue)
            .ThenBy(c => c.Ordinal)
            .Select(c => QuoteIdentifier(c.Name))
            .ToList();

        if (pkCols.Count > 0)
        {
            defs.Add($"    PRIMARY KEY ({string.Join(", ", pkCols)})");
        }

        sb.AppendLine(string.Join("," + Environment.NewLine, defs));
        sb.Append(");");
        return sb.ToString();
    }

    internal static string MapCanonicalToPostgresType(ColumnSchema col) => col.CanonicalType switch
    {
        CanonicalDataType.Boolean => "BOOLEAN",
        CanonicalDataType.Int16 => "SMALLINT",
        CanonicalDataType.Int32 => "INTEGER",
        CanonicalDataType.Int64 => "BIGINT",
        CanonicalDataType.Int128 => "NUMERIC(38, 0)",
        CanonicalDataType.Float => "REAL",
        CanonicalDataType.Double => "DOUBLE PRECISION",
        CanonicalDataType.Decimal => col.Precision is > 0
            ? $"NUMERIC({col.Precision.Value}, {Math.Clamp(col.Scale ?? 0, 0, col.Precision.Value)})"
            : "NUMERIC(18, 4)",
        CanonicalDataType.String => col.MaxLength is > 0 ? $"VARCHAR({col.MaxLength.Value})" : "TEXT",
        CanonicalDataType.Bytes => "BYTEA",
        CanonicalDataType.DateOnly => "DATE",
        CanonicalDataType.TimeOnly => "TIME(6)",
        CanonicalDataType.DateTimeUnspecified => "TIMESTAMP(6)",
        CanonicalDataType.DateTimeUtc => "TIMESTAMPTZ(6)",
        CanonicalDataType.Guid => "UUID",
        CanonicalDataType.Json => "JSONB",
        _ => "TEXT"
    };

    private static CanonicalDataType MapPostgresToCanonicalType(string baseType) => baseType switch
    {
        "bool" => CanonicalDataType.Boolean,
        "int2" => CanonicalDataType.Int16,
        "int4" or "oid" => CanonicalDataType.Int32,
        "int8" => CanonicalDataType.Int64,
        "float4" => CanonicalDataType.Float,
        "float8" => CanonicalDataType.Double,
        "numeric" or "money" => CanonicalDataType.Decimal,
        "bytea" => CanonicalDataType.Bytes,
        "date" => CanonicalDataType.DateOnly,
        "time" or "timetz" => CanonicalDataType.TimeOnly,
        "timestamptz" => CanonicalDataType.DateTimeUtc,
        "timestamp" => CanonicalDataType.DateTimeUnspecified,
        "uuid" => CanonicalDataType.Guid,
        "json" or "jsonb" => CanonicalDataType.Json,
        _ => CanonicalDataType.String
    };
}
