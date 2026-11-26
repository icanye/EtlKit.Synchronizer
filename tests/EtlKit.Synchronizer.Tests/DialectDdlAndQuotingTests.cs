using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using EtlKit.Synchronizer.Engine.Adapters.Doris;
using EtlKit.Synchronizer.Engine.Adapters.MySql;
using EtlKit.Synchronizer.Engine.Adapters.Oracle;
using EtlKit.Synchronizer.Engine.Adapters.Postgres;
using EtlKit.Synchronizer.Engine.Adapters.SqlServer;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 单元测试套件：验证 5 种数据库的标识符转义安全、异构 DDL 构建不变量以及增量 DDL 安全门控。
/// </summary>
public sealed class DialectDdlAndQuotingTests
{
    private readonly IConnectionStringGuard _guard = new ConnectionStringGuard();

    /// <summary>
    /// 测试五种数据库提供程序的标识符转义与闭合字符转义。
    /// </summary>
    [Theory]
    [InlineData(DbEngine.SqlServer, "tbl[x]", "[tbl[x]]]")]
    [InlineData(DbEngine.MySql, "tbl`x", "`tbl``x`")]
    [InlineData(DbEngine.Doris, "tbl`x", "`tbl``x`")]
    [InlineData(DbEngine.Postgres, "tbl\"x", "\"tbl\"\"x\"")]
    [InlineData(DbEngine.Oracle, "tbl\"x", "\"tbl\"\"x\"")]
    public void QuoteIdentifier_ShouldEscapeProperly_ForAllDialects(DbEngine engine, string raw, string expected)
    {
        IDbDialectSchemaProvider provider = engine switch
        {
            DbEngine.SqlServer => new SqlServerSchemaProvider(_guard, NullLogger<SqlServerSchemaProvider>.Instance),
            DbEngine.MySql => new MySqlSchemaProvider(_guard, NullLogger<MySqlSchemaProvider>.Instance),
            DbEngine.Doris => new DorisSchemaProvider(_guard, NullLogger<DorisSchemaProvider>.Instance),
            DbEngine.Postgres => new PostgresSchemaProvider(_guard, NullLogger<PostgresSchemaProvider>.Instance),
            DbEngine.Oracle => new OracleSchemaProvider(_guard, NullLogger<OracleSchemaProvider>.Instance),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };

        string quoted = provider.QuoteIdentifier(raw);
        Assert.Equal(expected, quoted);
    }

    /// <summary>
    /// 测试带有非法控制字符或空字节的标识符被快速失败拦截。
    /// </summary>
    [Theory]
    [InlineData("bad\0table")]
    [InlineData("bad\ntable")]
    [InlineData("bad\rtable")]
    [InlineData("")]
    [InlineData("   ")]
    public void QuoteIdentifier_ShouldRejectControlCharsAndEmpty(string invalid)
    {
        var provider = new SqlServerSchemaProvider(_guard, NullLogger<SqlServerSchemaProvider>.Instance);
        Assert.Throws<ArgumentException>(() => provider.QuoteIdentifier(invalid));
    }

    /// <summary>
    /// 测试 Doris 异构建表：UNIQUE KEY 主键列前置 + AUTO_INCREMENT(seed) 预置。
    /// </summary>
    [Fact]
    public async Task DorisSchemaProvider_HeterogeneousDdl_ShouldHoistUniqueKeys_AndPresetAutoIncrement()
    {
        var provider = new DorisSchemaProvider(_guard, NullLogger<DorisSchemaProvider>.Instance);
        // Host 留空以跳过实时 SHOW BACKENDS 网络探测，直接采用默认副本数 1
        var ctx = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = string.Empty,
            Port = 9030,
            DatabaseName = "doris_db",
            Username = "root"
        };

        var desired = new TableSchema
        {
            Engine = DbEngine.Doris,
            TableName = "test_target",
            Columns = new List<ColumnSchema>
            {
                new() { Name = "payload", Ordinal = 0, CanonicalType = CanonicalDataType.String, IsNullable = true },
                new() { Name = "id", Ordinal = 1, CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true, PrimaryKeyOrdinal = 1, IsAutoIncrement = true }
            }
        };

        // 异构生成时模拟源端最大主键为 100，传入种子 101，Doris 应生成 AUTO_INCREMENT(101)
        string ddl = await provider.GenerateHeterogeneousCreateTableDdlAsync(
            ctx,
            desired,
            oracleEmptyStringPolicy: OracleEmptyStringPolicy.RelaxColumnNullability,
            autoIncrementSeed: 101);

        Assert.Contains("UNIQUE KEY(`id`)", ddl);
        Assert.Contains("AUTO_INCREMENT(101)", ddl);
        // 主键列必须被移至最前
        int idPos = ddl.IndexOf("`id`", StringComparison.Ordinal);
        int payloadPos = ddl.IndexOf("`payload`", StringComparison.Ordinal);
        Assert.True(idPos < payloadPos, "Doris UNIQUE KEY 列必须在列定义最前方");
    }

    /// <summary>
    /// 测试 Doris 无键异构建表降级为 DUPLICATE KEY 模型，并避开无界 STRING 列选择可排序标量列前置。
    /// </summary>
    [Fact]
    public async Task DorisSchemaProvider_HeterogeneousDdl_ShouldUseDuplicateKey_WhenKeyless()
    {
        var provider = new DorisSchemaProvider(_guard, NullLogger<DorisSchemaProvider>.Instance);
        var ctx = new ResolvedConnectionContext
        {
            Engine = DbEngine.Doris,
            Host = string.Empty,
            Port = 9030,
            DatabaseName = "doris_db",
            Username = "root"
        };

        var desired = new TableSchema
        {
            Engine = DbEngine.Doris,
            TableName = "log_data",
            Columns = new List<ColumnSchema>
            {
                // 无界 STRING 不可作为 Doris Key 列，期望自动选取 created_at 作为 DUPLICATE KEY 并前置
                new() { Name = "msg", Ordinal = 0, CanonicalType = CanonicalDataType.String, IsNullable = true },
                new() { Name = "created_at", Ordinal = 1, CanonicalType = CanonicalDataType.DateTimeUtc, IsNullable = true }
            }
        };

        string ddl = await provider.GenerateHeterogeneousCreateTableDdlAsync(
            ctx,
            desired,
            oracleEmptyStringPolicy: OracleEmptyStringPolicy.RelaxColumnNullability,
            autoIncrementSeed: null);

        Assert.Contains("DUPLICATE KEY(`created_at`)", ddl);
        Assert.DoesNotContain("UNIQUE KEY", ddl);
        int createdAtPos = ddl.IndexOf("`created_at`", StringComparison.Ordinal);
        int msgPos = ddl.IndexOf("`msg`", StringComparison.Ordinal);
        Assert.True(createdAtPos < msgPos, "Doris DUPLICATE KEY 列必须排在列定义最前方");
    }

    /// <summary>
    /// 测试 Oracle 异构 DDL 生成 GENERATED BY DEFAULT AS IDENTITY（禁止 GENERATED ALWAYS）、无尾随分号以及 RelaxColumnNullability 放宽策略。
    /// </summary>
    [Fact]
    public async Task OracleSchemaProvider_HeterogeneousDdl_ShouldUseByDefaultIdentity_RelaxNullability_AndNoTrailingSemicolon()
    {
        var provider = new OracleSchemaProvider(_guard, NullLogger<OracleSchemaProvider>.Instance);
        var ctx = new ResolvedConnectionContext
        {
            Engine = DbEngine.Oracle,
            Host = "127.0.0.1",
            Port = 1521,
            DatabaseName = "ORCLPDB1",
            Username = "scott"
        };

        var desired = new TableSchema
        {
            Engine = DbEngine.Oracle,
            TableName = "USERS",
            Columns = new List<ColumnSchema>
            {
                new() { Name = "USER_ID", Ordinal = 0, CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true, IsAutoIncrement = true },
                new() { Name = "USER_NAME", Ordinal = 1, CanonicalType = CanonicalDataType.String, MaxLength = 100, IsNullable = false }
            }
        };

        // 默认 RelaxColumnNullability 策略应将非主键 NOT NULL 字符串列放宽为 NULL，防止源库空串 "" 触发 ORA-01400
        string relaxedDdl = await provider.GenerateHeterogeneousCreateTableDdlAsync(
            ctx,
            desired,
            oracleEmptyStringPolicy: OracleEmptyStringPolicy.RelaxColumnNullability,
            autoIncrementSeed: null);

        Assert.Contains("GENERATED BY DEFAULT AS IDENTITY", relaxedDdl);
        Assert.DoesNotContain("GENERATED ALWAYS AS IDENTITY", relaxedDdl);
        Assert.Contains("\"USER_NAME\" VARCHAR2(100 CHAR) NULL", relaxedDdl);
        Assert.False(relaxedDdl.TrimEnd().EndsWith(';'), "Oracle DDL 严禁包含尾随分号，否则 ODP.NET 报 ORA-00911");

        // FailOnEmpty 策略则保持原始 NOT NULL 约束
        string strictDdl = await provider.GenerateHeterogeneousCreateTableDdlAsync(
            ctx,
            desired,
            oracleEmptyStringPolicy: OracleEmptyStringPolicy.FailOnEmpty,
            autoIncrementSeed: null);

        Assert.Contains("\"USER_NAME\" VARCHAR2(100 CHAR) NOT NULL", strictDdl);
    }

    /// <summary>
    /// 测试方言提供的 GenerateAdditiveAlterDdl 安全门控：安全 ADD COLUMN / 扩宽放行，删列、类型缩窄与主键变更一律拦截为破坏性变更。
    /// </summary>
    [Fact]
    public void GenerateAdditiveAlterDdl_ShouldClassifySafeAdditiveVsDestructiveChanges()
    {
        var pgProvider = new PostgresSchemaProvider(_guard, NullLogger<PostgresSchemaProvider>.Instance);

        var desired = new TableSchema
        {
            Engine = DbEngine.Postgres,
            SchemaName = "public",
            TableName = "orders",
            Columns = new List<ColumnSchema>
            {
                new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true, PrimaryKeyOrdinal = 1 },
                new() { Name = "tenant_id", CanonicalType = CanonicalDataType.Int32, IsPrimaryKey = true, PrimaryKeyOrdinal = 2 },
                new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 200 },
                new() { Name = "amount", CanonicalType = CanonicalDataType.Decimal, Precision = 18, Scale = 4 },
                new() { Name = "new_note", CanonicalType = CanonicalDataType.String, MaxLength = 50, IsNullable = true }
            }
        };

        var existing = new TableSchema
        {
            Engine = DbEngine.Postgres,
            SchemaName = "public",
            TableName = "orders",
            Columns = new List<ColumnSchema>
            {
                new() { Name = "id", CanonicalType = CanonicalDataType.Int64, IsPrimaryKey = true, PrimaryKeyOrdinal = 1 },
                new() { Name = "tenant_id", CanonicalType = CanonicalDataType.Int32, IsPrimaryKey = false },
                new() { Name = "title", CanonicalType = CanonicalDataType.String, MaxLength = 100 },
                new() { Name = "amount", CanonicalType = CanonicalDataType.Decimal, Precision = 10, Scale = 2, NativeType = "numeric(10,2)" },
                new() { Name = "legacy_col", CanonicalType = CanonicalDataType.Int32, IsNullable = true }
            }
        };

        var diffs = pgProvider.GenerateAdditiveAlterDdl(desired, existing);

        // 1. 新增列 new_note -> 非破坏性安全 ADD COLUMN
        var addDiff = Assert.Single(diffs, d => d.DiffType == SchemaDiffType.AddColumn);
        Assert.False(addDiff.IsDestructive);
        Assert.Equal("new_note", addDiff.ColumnName);
        Assert.Contains("ADD COLUMN", addDiff.SqlStatement, StringComparison.OrdinalIgnoreCase);

        // 2. title 扩宽 100 -> 200 -> 非破坏性安全 WidenColumn
        var widenDiff = Assert.Single(diffs, d => d.DiffType == SchemaDiffType.WidenColumn);
        Assert.False(widenDiff.IsDestructive);
        Assert.Equal("title", widenDiff.ColumnName);

        // 3. legacy_col 多余列 -> 破坏性 DropColumn
        var dropDiff = Assert.Single(diffs, d => d.DiffType == SchemaDiffType.DropColumn);
        Assert.True(dropDiff.IsDestructive);
        Assert.Equal("legacy_col", dropDiff.ColumnName);

        // 4. amount 精度不足 (10,2) < (18,4) -> 破坏性 TypeNarrowingOrMismatch
        var narrowDiff = Assert.Single(diffs, d => d.DiffType == SchemaDiffType.TypeNarrowingOrMismatch);
        Assert.True(narrowDiff.IsDestructive);
        Assert.Equal("amount", narrowDiff.ColumnName);

        // 5. 主键变更 (id) -> (id, tenant_id) -> 破坏性 PrimaryKeyMismatch
        var pkDiff = Assert.Single(diffs, d => d.DiffType == SchemaDiffType.PrimaryKeyMismatch);
        Assert.True(pkDiff.IsDestructive);
    }
}
