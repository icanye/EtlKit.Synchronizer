using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.Common;
using EtlKit.Synchronizer.Engine.Adapters.Doris;
using EtlKit.Synchronizer.Engine.Adapters.MySql;
using EtlKit.Synchronizer.Engine.Adapters.Oracle;
using EtlKit.Synchronizer.Engine.Adapters.Postgres;
using EtlKit.Synchronizer.Engine.Adapters.SqlServer;
using EtlKit.Synchronizer.Engine.Pipeline;
using EtlKit.Synchronizer.Engine.Schema;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 自定义只读 SQL 查询同步全链路测试套件：覆盖 <see cref="CustomQuerySqlGuard"/> 正反矩阵、
/// 五库查询包装与 SQL Server CTE 改写、<see cref="DbColumn"/> 元数据强校验、同引擎异构 DDL 建表策略、
/// 老 SQLite 库自动补列升级以及 REST API / RBAC / OpenAPI 合规验证。
/// </summary>
public sealed class CustomSqlSyncTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 验证合法的只读 SQL（含多表 JOIN、CTE、标准注释、末尾单分号、字符串/引用标识符内的敏感词与窗口函数）全部通过校验。
    /// </summary>
    [Theory]
    [InlineData("SELECT o.id, o.amount, u.name FROM orders o INNER JOIN users u ON o.user_id = u.id;")]
    [InlineData("  -- 顶部行注释\n/* 块注释：包含 DROP TABLE 与 DELETE */\nWITH active_orders AS (SELECT id, updated_at FROM orders WHERE status = 'DELETE') SELECT id, updated_at FROM active_orders  ")]
    [InlineData("SELECT id, 'It''s a DROP TABLE; INSERT INTO test' AS note FROM logs")]
    [InlineData("SELECT \"delete\", `update`, [drop], ROW_NUMBER() OVER (ORDER BY id) AS rn FROM audit_items;")]
    [InlineData("WITH a AS (SELECT 1 AS id), b AS (SELECT id FROM a) SELECT id FROM b UNION ALL SELECT 2 AS id")]
    public void CustomQuerySqlGuard_ValidReadOnlyQueries_ShouldPassAndNormalize(string rawSql)
    {
        bool ok = CustomQuerySqlGuard.TryValidateReadOnlyQuery(rawSql, out string normalized, out string? error);

        Assert.True(ok, $"Expected valid SQL to pass, got error: {error}");
        Assert.Null(error);
        Assert.False(string.IsNullOrWhiteSpace(normalized));
        Assert.False(normalized.EndsWith(';'));
    }

    /// <summary>
    /// 验证空串、注释、未闭合引号、括号失衡、多语句分号、非 SELECT/WITH 起始以及全部 52 个危险关键字均被严格拦截。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData(";")]
    [InlineData("-- 仅注释")]
    [InlineData("/* 仅块注释 */")]
    [InlineData("SELECT 'unclosed string FROM t")]
    [InlineData("SELECT \"unclosed_col FROM t")]
    [InlineData("SELECT `unclosed_col FROM t")]
    [InlineData("SELECT [unclosed_col FROM t")]
    [InlineData("SELECT /* unclosed comment 1")]
    [InlineData("SELECT 1 */")]
    [InlineData("SELECT 1 # mysql hash comment")]
    [InlineData("SELECT /*!50000 1 */ FROM t")]
    [InlineData("SELECT 1;;")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT (1 + 2 FROM t")]
    [InlineData("SELECT 1) + (2 FROM t")]
    [InlineData("SHOW TABLES")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("(SELECT 1)")]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("DELETE FROM t")]
    [InlineData("WITH c AS (SELECT 1 AS id) DELETE FROM t")]
    [InlineData("SELECT * INTO new_table FROM orders")]
    [InlineData("SELECT * FROM orders INTO OUTFILE '/tmp/x'")]
    [InlineData("SELECT * FROM orders INTO DUMPFILE '/tmp/x'")]
    [InlineData("SELECT LOAD_FILE('/etc/passwd') AS content")]
    [InlineData("SELECT SLEEP(5) AS delay_sec")]
    [InlineData("SELECT PG_SLEEP(5) AS delay_sec")]
    [InlineData("SELECT BENCHMARK(100000, MD5('a')) AS cost")]
    [InlineData("SELECT DBMS_LOCK.SLEEP(1) FROM DUAL")]
    [InlineData("SELECT UTL_HTTP.REQUEST('http://169.254.169.254/') FROM DUAL")]
    [InlineData("SELECT UTL_FILE.FOPEN('DIR', 'a', 'r') FROM DUAL")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'Data Source=x')")]
    [InlineData("SELECT * FROM OPENQUERY(LINKED, 'SELECT 1')")]
    [InlineData("SELECT 1 WHERE 1=1 WAITFOR DELAY '0:0:5'")]
    [InlineData("SELECT 1 FROM t WHERE EXEC('x') = 1")]
    [InlineData("SELECT 1 FROM t WHERE EXECUTE('x') = 1")]
    [InlineData("SELECT XP_CMDSHELL('whoami')")]
    [InlineData("SELECT SP_EXECUTESQL('SELECT 1')")]
    [InlineData("SELECT REPLACE(name, 'a', 'b') FROM t")]
    [InlineData("SELECT 1 FROM t WHERE MERGE = 1")]
    [InlineData("SELECT 1 FROM t WHERE UPSERT = 1")]
    [InlineData("SELECT 1 FROM t WHERE DROP = 1")]
    [InlineData("SELECT 1 FROM t WHERE ALTER = 1")]
    [InlineData("SELECT 1 FROM t WHERE CREATE = 1")]
    [InlineData("SELECT 1 FROM t WHERE TRUNCATE = 1")]
    [InlineData("SELECT 1 FROM t WHERE GRANT = 1")]
    [InlineData("SELECT 1 FROM t WHERE REVOKE = 1")]
    [InlineData("SELECT 1 FROM t WHERE CALL = 1")]
    [InlineData("SELECT 1 FROM t WHERE DO = 1")]
    [InlineData("SELECT 1 FROM t WHERE SET = 1")]
    [InlineData("SELECT 1 FROM t WHERE USE = 1")]
    [InlineData("SELECT 1 FROM t WHERE LOCK = 1")]
    [InlineData("SELECT 1 FROM t WHERE UNLOCK = 1")]
    [InlineData("SELECT 1 FROM t WHERE COMMIT = 1")]
    [InlineData("SELECT 1 FROM t WHERE ROLLBACK = 1")]
    [InlineData("SELECT 1 FROM t WHERE SAVEPOINT = 1")]
    [InlineData("SELECT 1 FROM t WHERE BEGIN = 1")]
    [InlineData("SELECT 1 FROM t WHERE DECLARE = 1")]
    [InlineData("SELECT 1 FROM t WHERE PREPARE = 1")]
    [InlineData("SELECT 1 FROM t WHERE DEALLOCATE = 1")]
    [InlineData("SELECT 1 FROM t WHERE COPY = 1")]
    [InlineData("SELECT 1 FROM t WHERE LOAD = 1")]
    [InlineData("SELECT 1 FROM t WHERE VACUUM = 1")]
    [InlineData("SELECT 1 FROM t WHERE ANALYZE = 1")]
    [InlineData("SELECT 1 FROM t WHERE SHUTDOWN = 1")]
    [InlineData("SELECT 1 FROM t WHERE KILL = 1")]
    [InlineData("SELECT 1 FROM t WHERE RECONFIGURE = 1")]
    [InlineData("SELECT 1 FROM t WHERE ATTACH = 1")]
    [InlineData("SELECT 1 FROM t WHERE DETACH = 1")]
    public void CustomQuerySqlGuard_DangerousOrMalformedQueries_ShouldReject(string rawSql)
    {
        bool ok = CustomQuerySqlGuard.TryValidateReadOnlyQuery(rawSql, out string normalized, out string? error);

        Assert.False(ok, $"Expected SQL '{rawSql}' to be rejected.");
        Assert.Equal(string.Empty, normalized);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ArgumentException>(() => CustomQuerySqlGuard.ValidateReadOnlyQuery(rawSql));
    }

    /// <summary>
    /// 验证超长 SQL（> 16384 字符）与空字节字符被安全卫士拒绝。
    /// </summary>
    [Fact]
    public void CustomQuerySqlGuard_TooLongOrNullByte_ShouldReject()
    {
        string tooLong = "SELECT " + new string('a', CustomQuerySqlGuard.MaxQueryLength) + " FROM t";
        Assert.False(CustomQuerySqlGuard.TryValidateReadOnlyQuery(tooLong, out _, out string? lenErr));
        Assert.Contains("16384", lenErr);

        string withNull = "SELECT 1\0 FROM t";
        Assert.False(CustomQuerySqlGuard.TryValidateReadOnlyQuery(withNull, out _, out string? nullErr));
        Assert.Contains("空字节", nullErr);
    }

    /// <summary>
    /// 验证全列直通无过滤/水位线时直接返回原 SQL（零包装开销），天然保留 CTE 与顶层 ORDER BY。
    /// </summary>
    [Fact]
    public void BuildCustomQuerySelectSql_DirectPassThrough_ShouldNotWrapQuery()
    {
        var schema = CreateSampleQuerySchema(DbEngine.SqlServer);
        var task = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "WITH cte AS (SELECT id, name, updated_at FROM orders) SELECT id, name, updated_at FROM cte ORDER BY id DESC;",
            TargetTable = "orders_dst",
            SyncMode = SyncMode.FullOverwrite
        };

        string sql = SqlDialectHelper.BuildCustomQuerySelectSql(
            DbEngine.SqlServer,
            task.SourceQuerySql,
            ["[id]", "[name]", "[updated_at]"],
            SqlServerSchemaProvider.QuoteSqlServerIdentifier,
            task,
            schema,
            "@watermark",
            out object? watermarkVal);

        Assert.Null(watermarkVal);
        Assert.Equal("WITH cte AS (SELECT id, name, updated_at FROM orders) SELECT id, name, updated_at FROM cte ORDER BY id DESC", sql);
        Assert.DoesNotContain("_etl_src", sql);
    }

    /// <summary>
    /// 验证 5 种数据库在带水位线与附加过滤时的子查询包装规则：
    /// Oracle 严禁 AS 别名；其余 4 库使用 AS 别名；参数化水位线正确解析绑定。
    /// </summary>
    [Theory]
    [InlineData(DbEngine.SqlServer, "@watermark", ") AS [_etl_src]", "[updated_at] > @watermark", "ORDER BY [updated_at] ASC")]
    [InlineData(DbEngine.MySql, "@watermark", ") AS `_etl_src`", "`updated_at` > @watermark", "ORDER BY `updated_at` ASC")]
    [InlineData(DbEngine.Doris, "@watermark", ") AS `_etl_src`", "`updated_at` > @watermark", "ORDER BY `updated_at` ASC")]
    [InlineData(DbEngine.Postgres, "@watermark", ") AS \"_etl_src\"", "\"updated_at\" > @watermark", "ORDER BY \"updated_at\" ASC")]
    [InlineData(DbEngine.Oracle, ":watermark", ") \"_etl_src\"", "\"updated_at\" > :watermark", "ORDER BY \"updated_at\" ASC")]
    public void BuildCustomQuerySelectSql_FiveEnginesWrappedWithWatermarkAndFilter_ShouldFollowDialectRules(
        DbEngine engine,
        string watermarkToken,
        string expectedAliasFragment,
        string expectedWatermarkPredicate,
        string expectedOrderBy)
    {
        var schema = CreateSampleQuerySchema(engine);
        Func<string, string> quote = GetQuoteDelegate(engine);
        var projections = schema.Columns.Select(c => quote(c.Name)).ToList();

        var task = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT id, name, updated_at FROM raw_orders WHERE status = 'PAID'",
            TargetTable = "orders_dst",
            SyncMode = SyncMode.IncrementalUpsert,
            LogicalKeyColumns = ["id"],
            WatermarkColumn = "updated_at",
            LastWatermarkValue = "2026-05-01T12:00:00Z",
            ParameterizedFilterSql = "id >= 100"
        };

        string sql = SqlDialectHelper.BuildCustomQuerySelectSql(
            engine,
            task.SourceQuerySql,
            projections,
            quote,
            task,
            schema,
            watermarkToken,
            out object? watermarkValue);

        Assert.Contains(expectedAliasFragment, sql);
        Assert.Contains(expectedWatermarkPredicate, sql);
        Assert.Contains("(id >= 100)", sql);
        Assert.EndsWith(expectedOrderBy, sql);
        Assert.IsType<DateTimeOffset>(watermarkValue);

        if (engine == DbEngine.Oracle)
        {
            Assert.DoesNotContain(") AS \"_etl_src\"", sql);
        }
    }

    /// <summary>
    /// 验证 SQL Server WITH CTE 在需要外层过滤/水位线包装时自动改写为追加 CTE [_etl_src]，
    /// 且顶层无 TOP/OFFSET 的 ORDER BY 触发清晰中文错误提示，而窗口函数 OVER (ORDER BY ...) 正常放行。
    /// </summary>
    [Fact]
    public void BuildCustomQuerySelectSql_SqlServerCteRewriteAndTopLevelOrderByGuard_ShouldWorkCorrectly()
    {
        var schema = CreateSampleQuerySchema(DbEngine.SqlServer);
        var task = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = """
                WITH recent AS (
                    SELECT id, name, updated_at, ROW_NUMBER() OVER (ORDER BY id) AS rn
                    FROM orders
                )
                SELECT id, name, updated_at FROM recent
                """,
            TargetTable = "orders_dst",
            SyncMode = SyncMode.IncrementalUpsert,
            LogicalKeyColumns = ["id"],
            WatermarkColumn = "updated_at",
            LastWatermarkValue = "2026-05-01T00:00:00Z"
        };

        string rewritten = SqlDialectHelper.BuildCustomQuerySelectSql(
            DbEngine.SqlServer,
            task.SourceQuerySql,
            ["[id]", "[name]", "[updated_at]"],
            SqlServerSchemaProvider.QuoteSqlServerIdentifier,
            task,
            schema,
            "@watermark",
            out object? wm);

        Assert.NotNull(wm);
        Assert.StartsWith("WITH recent AS (", rewritten);
        Assert.Contains("[_etl_src] AS (", rewritten);
        Assert.Contains("SELECT [id], [name], [updated_at] FROM [_etl_src] WHERE [updated_at] > @watermark ORDER BY [updated_at] ASC", rewritten);

        // 顶层裸 ORDER BY 在包装模式下应给出清晰中文报错提示
        var badOrderTask = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT id, name, updated_at FROM orders ORDER BY id DESC",
            TargetTable = "orders_dst",
            SyncMode = SyncMode.IncrementalAppend,
            LogicalKeyColumns = ["id"],
            WatermarkColumn = "updated_at"
        };

        var ex = Assert.Throws<ArgumentException>(() => SqlDialectHelper.BuildCustomQuerySelectSql(
            DbEngine.SqlServer,
            badOrderTask.SourceQuerySql,
            ["[id]", "[name]", "[updated_at]"],
            SqlServerSchemaProvider.QuoteSqlServerIdentifier,
            badOrderTask,
            schema,
            "@watermark",
            out _));
        Assert.Contains("ORDER BY", ex.Message);
        Assert.Contains("TOP/OFFSET", ex.Message);
    }

    /// <summary>
    /// 验证 BuildSchemaFromDbColumns 对空列、缺失列名、大小写重复列名的严格报错及元数据初始化。
    /// </summary>
    [Fact]
    public void BuildSchemaFromDbColumns_ShouldValidateNamesAndNormalizeFlags()
    {
        // 空列集合报错
        Assert.Throws<ArgumentException>(() => SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.Postgres, [], "v", _ => new ColumnSchema()));

        // 空列名报错（未命名聚合表达式）
        Assert.Throws<ArgumentException>(() => SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.Postgres,
            [new TestDbColumn("")],
            "v",
            c => new ColumnSchema { Name = c.ColumnName, CanonicalType = CanonicalDataType.Int64 }));

        // 大小写重复列名报错
        var dupEx = Assert.Throws<ArgumentException>(() => SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.MySql,
            [new TestDbColumn("OrderId"), new TestDbColumn("orderid")],
            "v",
            c => new ColumnSchema { Name = c.ColumnName, CanonicalType = CanonicalDataType.Int64 }));
        Assert.Contains("AS", dupEx.Message);

        // 正常集合强制剥离 PK / AutoIncrement 并设置 SourceEngine
        TableSchema built = SqlDialectHelper.BuildSchemaFromDbColumns(
            DbEngine.Doris,
            [new TestDbColumn("id"), new TestDbColumn("total_amt")],
            "daily_summary",
            c => new ColumnSchema
            {
                Name = c.ColumnName,
                CanonicalType = CanonicalDataType.Int64,
                IsPrimaryKey = true,
                PrimaryKeyOrdinal = 1,
                IsAutoIncrement = true
            });

        Assert.Equal(DbEngine.Doris, built.Engine);
        Assert.Equal(DbEngine.Doris, built.SourceEngine);
        Assert.Equal("daily_summary", built.TableName);
        Assert.False(built.HasPrimaryKey);
        Assert.Null(built.AutoIncrementColumn);
        Assert.Equal([1, 2], built.Columns.Select(c => c.Ordinal).ToArray());
    }

    /// <summary>
    /// 验证同引擎 CustomSql 任务在目标表缺失时必须走 GenerateHeterogeneousCreateTableDdlAsync，
    /// 绝不调用 GenerateHomogeneousCreateTableDdlAsync 或 InspectTableSchemaAsync。
    /// </summary>
    [Fact]
    public async Task SchemaSynchronizer_SameEngineCustomSql_ShouldUseHeterogeneousCreateTableDdlOnly()
    {
        var querySchema = CreateSampleQuerySchema(DbEngine.MySql);
        var spyDialect = new SpyCustomSqlDialectProvider(DbEngine.MySql, querySchema);

        var services = new ServiceCollection();
        services.AddKeyedSingleton<IDbDialectSchemaProvider>(DbEngine.MySql, spyDialect);
        var sp = services.BuildServiceProvider();

        var synchronizer = new SchemaSynchronizer(
            sp,
            new ConnectionStringGuard(),
            NullLogger<SchemaSynchronizer>.Instance);

        var sourceConn = new ResolvedConnectionContext { Engine = DbEngine.MySql, Host = "127.0.0.1", DatabaseName = "src_db", Username = "u" };
        var targetConn = new ResolvedConnectionContext { Engine = DbEngine.MySql, Host = "127.0.0.1", DatabaseName = "dst_db", Username = "u" };
        var task = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT id, name, updated_at FROM orders WHERE amount > 0",
            SourceTable = "[SQL] orders_summary",
            TargetTable = "orders_summary",
            SyncMode = SyncMode.FullOverwrite,
            SchemaSyncPolicy = SchemaSyncPolicy.AutoSyncSafeAdditive
        };

        SchemaSyncPlan plan = await synchronizer.BuildSyncPlanAsync(sourceConn, targetConn, task);

        Assert.Equal(1, spyDialect.InspectQueryCalls);
        Assert.Equal(0, spyDialect.HomogeneousDdlCalls);
        Assert.Equal(1, spyDialect.HeterogeneousDdlCalls);
        Assert.True(plan.CanProceed);
        Assert.Single(plan.SafeActions);
        Assert.Equal(SchemaDiffType.CreateTable, plan.SafeActions[0].DiffType);
        Assert.Contains("CREATE TABLE", plan.SafeActions[0].SqlStatement);
    }

    /// <summary>
    /// 验证 SyncTableTask.ValidateAgainstSourceSchema 在 CustomSql 模式下对缺失 SQL、无逻辑键增量与缺失映射列的拦截。
    /// </summary>
    [Fact]
    public void SyncTableTask_ValidateAgainstSourceSchema_CustomSqlInvariants()
    {
        TableSchema querySchema = CreateSampleQuerySchema(DbEngine.Postgres);

        var missingSqlTask = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = null,
            TargetTable = "dst",
            SyncMode = SyncMode.FullOverwrite
        };
        Assert.NotEmpty(missingSqlTask.ValidateAgainstSourceSchema(querySchema));

        var noKeyUpsertTask = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT id, name, updated_at FROM orders",
            TargetTable = "dst",
            SyncMode = SyncMode.IncrementalUpsert
        };
        Assert.Contains(noKeyUpsertTask.ValidateAgainstSourceSchema(querySchema), e => e.Contains("FullOverwrite"));

        var badMappingTask = new SyncTableTask
        {
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT id, name, updated_at FROM orders",
            TargetTable = "dst",
            SyncMode = SyncMode.FullOverwrite,
            ColumnMappings = [new ColumnMapping { SourceColumn = "non_existent", TargetColumn = "x", IsIncluded = true }]
        };
        Assert.Contains(badMappingTask.ValidateAgainstSourceSchema(querySchema), e => e.Contains("non_existent"));
    }

    /// <summary>
    /// 验证老版 SQLite 库（SyncTableTasks 缺少 SourceKind 与 SourceQuerySql 列）通过 SynchronizerDatabaseInitializer 平滑升级并自动回填默认值。
    /// </summary>
    [Fact]
    public async Task SqliteInitializer_LegacyDbWithoutCustomSqlColumns_ShouldAutoAddColumnsSmoothly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"etlkit-legacy-sql-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "legacy.db");

        try
        {
            // 先用当前模型建表，再重建不含 SourceKind / SourceQuerySql 的旧版 SyncTableTasks 表结构模拟老库升级
            var options = new DbContextOptionsBuilder<SynchronizerDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            IDbContextFactory<SynchronizerDbContext> factory = new SimpleDbContextFactory(options);

            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("""
                    PRAGMA foreign_keys=OFF;
                    DROP TABLE "SyncTableTasks";
                    CREATE TABLE "SyncTableTasks" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_SyncTableTasks" PRIMARY KEY,
                        "SyncJobId" TEXT NOT NULL,
                        "ExecutionStage" INTEGER NOT NULL,
                        "IsEnabled" INTEGER NOT NULL,
                        "SourceDataSourceId" TEXT NOT NULL,
                        "SourceSchema" TEXT NULL,
                        "SourceTable" TEXT NOT NULL,
                        "ParameterizedFilterSql" TEXT NULL,
                        "TargetDataSourceId" TEXT NOT NULL,
                        "TargetSchema" TEXT NULL,
                        "TargetTable" TEXT NOT NULL,
                        "SyncMode" TEXT NOT NULL,
                        "SchemaSyncPolicy" TEXT NOT NULL,
                        "BatchSize" INTEGER NOT NULL,
                        "MaxBatchBytes" INTEGER NOT NULL,
                        "WatermarkColumn" TEXT NULL,
                        "LastWatermarkValue" TEXT NULL,
                        "LogicalKeyColumnsJson" TEXT NOT NULL,
                        "ColumnMappingsJson" TEXT NOT NULL,
                        "OracleEmptyStringPolicy" TEXT NOT NULL,
                        "HighPrecisionNumericPolicy" TEXT NOT NULL
                    );
                    PRAGMA foreign_keys=ON;
                    """);
            }

            var initializer = new SynchronizerDatabaseInitializer(
                factory,
                NullLogger<SynchronizerDatabaseInitializer>.Instance);
            await initializer.InitializeAsync();
            // 二次调用验证幂等性
            await initializer.InitializeAsync();

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """PRAGMA table_info("SyncTableTasks");""";
                var colNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    colNames.Add(reader.GetString(1));
                }

                Assert.Contains("SourceKind", colNames);
                Assert.Contains("SourceQuerySql", colNames);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    /// <summary>
    /// 端到端 API 契约与权限测试：
    /// 1. 创建/查询/更新 CustomSql 作业（自动填充 [SQL] targetTable 别名、非法 SQL 返 400）；
    /// 2. POST /api/datasources/{id}/query/schema（合法查询 200、非法 SQL 400、Viewer 403、他人私有库 404）；
    /// 3. 全站 OpenAPI /openapi/v1.json 包含新端点且 0 非 GET/POST 动词。
    /// </summary>
    [Fact]
    public async Task CustomSqlApiEndpoints_EndToEndCrudSecurityAndOpenApiCompliance()
    {
        using var factory = new CustomSqlWebApplicationFactory();
        using HttpClient adminClient = await factory.CreateAuthenticatedClientAsync(
            CustomSqlWebApplicationFactory.AdminUser, CustomSqlWebApplicationFactory.AdminPass);

        // 创建 Operator A、Operator B 与 Viewer
        await CreateUserAsync(adminClient, "sql_op_a", "SQL运维A", "SqlOpAPass!1", UserRole.Operator);
        await CreateUserAsync(adminClient, "sql_op_b", "SQL运维B", "SqlOpBPass!1", UserRole.Operator);
        await CreateUserAsync(adminClient, "sql_viewer", "SQL观察员", "SqlViewPass!1", UserRole.Viewer);

        using HttpClient opAClient = await factory.CreateAuthenticatedClientAsync("sql_op_a", "SqlOpAPass!1");
        using HttpClient opBClient = await factory.CreateAuthenticatedClientAsync("sql_op_b", "SqlOpBPass!1");
        using HttpClient viewerClient = await factory.CreateAuthenticatedClientAsync("sql_viewer", "SqlViewPass!1");

        // Operator A 创建自有私有源库与目标库
        DataSourceResponse srcDs = await CreateDataSourceAsync(opAClient, "OpAPgSource", DbEngine.Postgres);
        DataSourceResponse dstDs = await CreateDataSourceAsync(opAClient, "OpAPgTarget", DbEngine.Postgres);

        // 1. POST /api/datasources/{id}/query/schema 权限与校验门控
        HttpResponseMessage viewerResp = await viewerClient.PostAsJsonAsync(
            $"/api/datasources/{srcDs.Id}/query/schema",
            new InspectQuerySchemaRequest { QuerySql = "SELECT id, name FROM orders" });
        Assert.Equal(HttpStatusCode.Forbidden, viewerResp.StatusCode);

        HttpResponseMessage otherPrivateResp = await opBClient.PostAsJsonAsync(
            $"/api/datasources/{srcDs.Id}/query/schema",
            new InspectQuerySchemaRequest { QuerySql = "SELECT id, name FROM orders" });
        Assert.Equal(HttpStatusCode.NotFound, otherPrivateResp.StatusCode);

        HttpResponseMessage badSqlSchemaResp = await opAClient.PostAsJsonAsync(
            $"/api/datasources/{srcDs.Id}/query/schema",
            new InspectQuerySchemaRequest { QuerySql = "DROP TABLE orders" });
        Assert.Equal(HttpStatusCode.BadRequest, badSqlSchemaResp.StatusCode);

        HttpResponseMessage goodSqlSchemaResp = await opAClient.PostAsJsonAsync(
            $"/api/datasources/{srcDs.Id}/query/schema",
            new InspectQuerySchemaRequest { QuerySql = "SELECT id, name, updated_at FROM orders;" });
        Assert.Equal(HttpStatusCode.OK, goodSqlSchemaResp.StatusCode);
        TableSchemaResponse? inspected = await goodSqlSchemaResp.Content.ReadFromJsonAsync<TableSchemaResponse>(JsonOptions);
        Assert.NotNull(inspected);
        Assert.False(inspected.HasPrimaryKey);
        Assert.Null(inspected.AutoIncrementColumnName);
        Assert.Equal(3, inspected.Columns.Count);
        Assert.Equal(["id", "name", "updated_at"], inspected.Columns.Select(c => c.Name).ToArray());

        // 2. 创建 CustomSql 作业：非法 SQL 返 400
        HttpResponseMessage badJobResp = await opAClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "BadCustomSqlJob",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = srcDs.Id,
                    SourceKind = SyncSourceKind.CustomSql,
                    SourceQuerySql = "DELETE FROM orders",
                    TargetDataSourceId = dstDs.Id,
                    TargetTable = "orders_report",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        });
        Assert.Equal(HttpStatusCode.BadRequest, badJobResp.StatusCode);

        // 3. 创建合法 CustomSql 作业（SourceTable 留空由后端自动生成 "[SQL] orders_report"）
        HttpResponseMessage createJobResp = await opAClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "DailyOrdersSqlJob",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = srcDs.Id,
                    SourceKind = SyncSourceKind.CustomSql,
                    SourceQuerySql = "SELECT id, name, updated_at FROM orders WHERE status = 'PAID';",
                    SourceTable = "",
                    TargetDataSourceId = dstDs.Id,
                    TargetTable = "orders_report",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        });
        Assert.Equal(HttpStatusCode.Created, createJobResp.StatusCode);
        SyncJobDetailResponse? createdJob = await createJobResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>(JsonOptions);
        Assert.NotNull(createdJob);
        SyncTableTaskResponse createdTask = Assert.Single(createdJob.Tasks);
        Assert.Equal(SyncSourceKind.CustomSql, createdTask.SourceKind);
        Assert.Equal("SELECT id, name, updated_at FROM orders WHERE status = 'PAID'", createdTask.SourceQuerySql);
        Assert.Equal("[SQL] orders_report", createdTask.SourceTable);

        // 4. 更新该 CustomSql 作业并验证持久化与回读一致
        HttpResponseMessage updateJobResp = await opAClient.PostAsJsonAsync($"/api/jobs/{createdJob.Id}/update", new UpsertSyncJobRequest
        {
            Name = "DailyOrdersSqlJob",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    Id = createdTask.Id,
                    SourceDataSourceId = srcDs.Id,
                    SourceKind = SyncSourceKind.CustomSql,
                    SourceQuerySql = "WITH paid AS (SELECT id, name, updated_at FROM orders) SELECT id, name, updated_at FROM paid",
                    SourceTable = "付费订单汇总SQL",
                    TargetDataSourceId = dstDs.Id,
                    TargetTable = "orders_report",
                    SyncMode = SyncMode.IncrementalUpsert,
                    LogicalKeyColumns = ["id"],
                    WatermarkColumn = "updated_at"
                }
            ]
        });
        Assert.Equal(HttpStatusCode.OK, updateJobResp.StatusCode);
        SyncJobDetailResponse? updatedJob = await updateJobResp.Content.ReadFromJsonAsync<SyncJobDetailResponse>(JsonOptions);
        Assert.NotNull(updatedJob);
        SyncTableTaskResponse updatedTask = Assert.Single(updatedJob.Tasks);
        Assert.Equal(SyncSourceKind.CustomSql, updatedTask.SourceKind);
        Assert.Equal("付费订单汇总SQL", updatedTask.SourceTable);
        Assert.StartsWith("WITH paid AS", updatedTask.SourceQuerySql);

        // 5. POST /api/schema/plan 支持 CustomSql 且非法 SQL 返 400
        HttpResponseMessage badPlanResp = await opAClient.PostAsJsonAsync("/api/schema/plan", new SchemaPlanRequest
        {
            SourceDataSourceId = srcDs.Id,
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT 1; DROP TABLE x",
            TargetDataSourceId = dstDs.Id,
            TargetTable = "orders_report"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badPlanResp.StatusCode);

        HttpResponseMessage goodPlanResp = await opAClient.PostAsJsonAsync("/api/schema/plan", new SchemaPlanRequest
        {
            SourceDataSourceId = srcDs.Id,
            SourceKind = SyncSourceKind.CustomSql,
            SourceQuerySql = "SELECT id, name, updated_at FROM orders",
            TargetDataSourceId = dstDs.Id,
            TargetTable = "orders_report",
            SyncMode = SyncMode.FullOverwrite
        });
        Assert.Equal(HttpStatusCode.OK, goodPlanResp.StatusCode);
        SchemaPlanResponse? plan = await goodPlanResp.Content.ReadFromJsonAsync<SchemaPlanResponse>(JsonOptions);
        Assert.NotNull(plan);
        Assert.True(plan.CanProceed);
        Assert.Contains("CREATE TABLE", plan.GeneratedCreateTableDdl);

        // 6. 校验 /openapi/v1.json 暴露新端点且全站严格 0 非 GET/POST
        HttpResponseMessage openApiResp = await adminClient.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResp.StatusCode);
        using var doc = JsonDocument.Parse(await openApiResp.Content.ReadAsStringAsync());
        JsonElement paths = doc.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/datasources/{id}/query/schema", out JsonElement querySchemaPath));
        Assert.True(querySchemaPath.TryGetProperty("post", out _));

        foreach (JsonProperty pathProp in paths.EnumerateObject())
        {
            foreach (JsonProperty opProp in pathProp.Value.EnumerateObject())
            {
                string method = opProp.Name.ToLowerInvariant();
                if (method is "parameters" or "servers" or "summary" or "description")
                {
                    continue;
                }

                Assert.True(method is "get" or "post", $"Forbidden HTTP method '{method}' found on '{pathProp.Name}'.");
            }
        }
    }

    private static TableSchema CreateSampleQuerySchema(DbEngine engine) => new()
    {
        Engine = engine,
        SourceEngine = engine,
        TableName = "custom_query",
        Columns =
        [
            new ColumnSchema { Name = "id", Ordinal = 1, NativeType = "bigint", CanonicalType = CanonicalDataType.Int64, IsNullable = false },
            new ColumnSchema { Name = "name", Ordinal = 2, NativeType = "varchar(120)", CanonicalType = CanonicalDataType.String, MaxLength = 120, IsNullable = true },
            new ColumnSchema { Name = "updated_at", Ordinal = 3, NativeType = "timestamptz", CanonicalType = CanonicalDataType.DateTimeUtc, IsNullable = false }
        ]
    };

    private static Func<string, string> GetQuoteDelegate(DbEngine engine) => engine switch
    {
        DbEngine.SqlServer => SqlServerSchemaProvider.QuoteSqlServerIdentifier,
        DbEngine.Postgres => PostgresSchemaProvider.QuotePostgresIdentifier,
        DbEngine.Oracle => OracleSchemaProvider.QuoteOracleIdentifier,
        DbEngine.MySql => id => $"`{id.Replace("`", "``", StringComparison.Ordinal)}`",
        DbEngine.Doris => id => $"`{id.Replace("`", "``", StringComparison.Ordinal)}`",
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };

    private static async Task CreateUserAsync(HttpClient adminClient, string username, string displayName, string password, UserRole role)
    {
        HttpResponseMessage resp = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = username,
            DisplayName = displayName,
            Password = password,
            Role = role
        });
        resp.EnsureSuccessStatusCode();
    }

    private static async Task<DataSourceResponse> CreateDataSourceAsync(HttpClient client, string name, DbEngine engine)
    {
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = name,
            Engine = engine,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "tester",
            Password = "secret_password_123"
        });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<DataSourceResponse>(JsonOptions))!;
    }

    private sealed class TestDbColumn : DbColumn
    {
        public TestDbColumn(string name)
        {
            ColumnName = name;
            AllowDBNull = true;
        }
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<SynchronizerDbContext> options) : IDbContextFactory<SynchronizerDbContext>
    {
        public SynchronizerDbContext CreateDbContext() => new(options);
    }

    private sealed class SpyCustomSqlDialectProvider(DbEngine engine, TableSchema querySchema) : IDbDialectSchemaProvider
    {
        public int InspectQueryCalls { get; private set; }
        public int HomogeneousDdlCalls { get; private set; }
        public int HeterogeneousDdlCalls { get; private set; }

        public DbEngine Engine => engine;
        public string QuoteIdentifier(string identifier) => $"`{identifier}`";
        public string FormatTableName(string? schemaName, string tableName) => string.IsNullOrWhiteSpace(schemaName) ? $"`{tableName}`" : $"`{schemaName}`.`{tableName}`";
        public Task<ConnectionTestResult> TestConnectionAsync(ResolvedConnectionContext connection, CancellationToken ct = default) => Task.FromResult(new ConnectionTestResult { IsSuccess = true });
        public Task<IReadOnlyList<string>> GetDatabasesAsync(ResolvedConnectionContext connection, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(["db"]);
        public Task<IReadOnlyList<TableSummary>> GetTablesAsync(ResolvedConnectionContext connection, string? schemaName = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TableSummary>>([]);
        public Task<TableSchema?> InspectTableSchemaAsync(ResolvedConnectionContext connection, string? schemaName, string tableName, CancellationToken ct = default) => Task.FromResult<TableSchema?>(null);

        public Task<TableSchema> InspectQuerySchemaAsync(ResolvedConnectionContext connection, string querySql, string? virtualTableName = null, CancellationToken ct = default)
        {
            CustomQuerySqlGuard.ValidateReadOnlyQuery(querySql);
            InspectQueryCalls++;
            return Task.FromResult(querySchema);
        }

        public Task<long?> GetMaxAutoIncrementValueAsync(ResolvedConnectionContext connection, string? schemaName, string tableName, string autoIncrementColumn, CancellationToken ct = default) => Task.FromResult<long?>(null);

        public Task<string> GenerateHomogeneousCreateTableDdlAsync(ResolvedConnectionContext sourceConnection, ResolvedConnectionContext targetConnection, TableSchema sourceSchema, string? targetSchemaName, string targetTableName, long? autoIncrementSeed = null, CancellationToken ct = default)
        {
            HomogeneousDdlCalls++;
            return Task.FromResult($"CREATE TABLE {FormatTableName(targetSchemaName, targetTableName)} (id BIGINT);");
        }

        public Task<string> GenerateHeterogeneousCreateTableDdlAsync(ResolvedConnectionContext targetConnection, TableSchema targetSchema, OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability, long? autoIncrementSeed = null, CancellationToken ct = default)
        {
            HeterogeneousDdlCalls++;
            return Task.FromResult($"CREATE TABLE {FormatTableName(targetSchema.SchemaName, targetSchema.TableName)} (id BIGINT NOT NULL);");
        }

        public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(TableSchema desiredTargetSchema, TableSchema existingTargetSchema) => [];
    }

    private sealed class CustomSqlWebApplicationFactory : WebApplicationFactory<Program>
    {
        public const string AdminUser = "sqladmin";
        public const string AdminPass = "SqlAdminPass!123";

        private readonly string _tempDir;
        private readonly string _dbPath;
        private readonly string _keysDir;

        public CustomSqlWebApplicationFactory()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"etlkit-customsql-api-{Guid.NewGuid():N}");
            _dbPath = Path.Combine(_tempDir, "synchronizer.db");
            _keysDir = Path.Combine(_tempDir, "keys");
            Directory.CreateDirectory(_tempDir);
            Directory.CreateDirectory(_keysDir);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={_dbPath}");
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", _keysDir);
            builder.UseSetting("Auth:SeedAdminUsername", AdminUser);
            builder.UseSetting("Auth:SeedAdminPassword", AdminPass);

            builder.ConfigureServices(services =>
            {
                // 替换 Postgres 方言为无外部数据库依赖的测试替身，验证 /query/schema 与 /schema/plan 完整端点链路
                services.RemoveAllKeyed<IDbDialectSchemaProvider>(DbEngine.Postgres);
                services.AddKeyedSingleton<IDbDialectSchemaProvider>(
                    DbEngine.Postgres,
                    new SpyCustomSqlDialectProvider(DbEngine.Postgres, CreateSampleQuerySchema(DbEngine.Postgres)));
            });
        }

        public async Task<HttpClient> CreateAuthenticatedClientAsync(string username, string password)
        {
            HttpClient client = CreateClient();
            HttpResponseMessage loginResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
            {
                Username = username,
                Password = password
            });
            loginResp.EnsureSuccessStatusCode();
            AuthLoginResponse? payload = await loginResp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload!.AccessToken);
            return client;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                SqliteConnection.ClearAllPools();
                try
                {
                    if (Directory.Exists(_tempDir))
                    {
                        Directory.Delete(_tempDir, recursive: true);
                    }
                }
                catch
                {
                    // 测试临时目录清理失败不影响断言结果
                }
            }
        }
    }
}
