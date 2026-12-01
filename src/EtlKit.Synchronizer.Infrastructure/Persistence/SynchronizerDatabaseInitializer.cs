using System.Data;
using System.Data.Common;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 元数据库启动初始化器：负责建表、旧版 SQLite 库认证表与行级权限表（8 表 -> 9 表）平滑升级、
/// 开启 WAL 模式、清理悬挂运行记录、初始化默认环境与可选配置管理员，并将未归属历史资产认领给首个启用管理员。
/// </summary>
public sealed class SynchronizerDatabaseInitializer
{
    /// <summary>
    /// 宿主重启自动收口悬挂任务时写入的标准错误说明。
    /// </summary>
    public const string HostRestartErrorSummary = "Interrupted by host restart";

    // 旧版 6 表 SQLite 数据库在 EnsureCreatedAsync 时不会补建新增表，此处通过幂等 DDL 保证老库无需删库即可平滑升级。
    private const string EnsureAuthTablesSqliteSql = """
        CREATE TABLE IF NOT EXISTS "UserAccounts" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_UserAccounts" PRIMARY KEY,
            "Username" TEXT NOT NULL,
            "NormalizedUsername" TEXT NOT NULL,
            "DisplayName" TEXT NOT NULL,
            "PasswordHash" TEXT NOT NULL,
            "Role" TEXT NOT NULL,
            "IsEnabled" INTEGER NOT NULL,
            "MustChangePassword" INTEGER NOT NULL,
            "FailedLoginAttempts" INTEGER NOT NULL,
            "LockoutEndUtc" TEXT NULL,
            "CreatedAtUtc" TEXT NOT NULL,
            "UpdatedAtUtc" TEXT NOT NULL,
            "LastLoginAtUtc" TEXT NULL
        );

        CREATE UNIQUE INDEX IF NOT EXISTS "IX_UserAccounts_NormalizedUsername"
            ON "UserAccounts" ("NormalizedUsername");

        CREATE INDEX IF NOT EXISTS "IX_UserAccounts_Role_IsEnabled"
            ON "UserAccounts" ("Role", "IsEnabled");

        CREATE TABLE IF NOT EXISTS "AuthSessions" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_AuthSessions" PRIMARY KEY,
            "UserId" TEXT NOT NULL,
            "TokenHash" TEXT NOT NULL,
            "CreatedAtUtc" TEXT NOT NULL,
            "ExpiresAtUtc" TEXT NOT NULL,
            "LastUsedAtUtc" TEXT NULL,
            "RevokedAtUtc" TEXT NULL,
            CONSTRAINT "FK_AuthSessions_UserAccounts_UserId"
                FOREIGN KEY ("UserId") REFERENCES "UserAccounts" ("Id") ON DELETE CASCADE
        );

        CREATE UNIQUE INDEX IF NOT EXISTS "IX_AuthSessions_TokenHash"
            ON "AuthSessions" ("TokenHash");

        CREATE INDEX IF NOT EXISTS "IX_AuthSessions_UserId"
            ON "AuthSessions" ("UserId");

        CREATE INDEX IF NOT EXISTS "IX_AuthSessions_ExpiresAtUtc"
            ON "AuthSessions" ("ExpiresAtUtc");
        """;

    // 旧版 8 表 SQLite 数据库平滑升级为 9 表：幂等建表 SyncJobGrants 与按用户反查索引。
    private const string EnsureSyncJobGrantsTableSqliteSql = """
        CREATE TABLE IF NOT EXISTS "SyncJobGrants" (
            "SyncJobId" TEXT NOT NULL,
            "UserId" TEXT NOT NULL,
            "Permission" TEXT NOT NULL,
            "GrantedByUserId" TEXT NULL,
            "GrantedAtUtc" TEXT NOT NULL,
            CONSTRAINT "PK_SyncJobGrants" PRIMARY KEY ("SyncJobId", "UserId"),
            CONSTRAINT "FK_SyncJobGrants_SyncJobs_SyncJobId"
                FOREIGN KEY ("SyncJobId") REFERENCES "SyncJobs" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_SyncJobGrants_UserAccounts_UserId"
                FOREIGN KEY ("UserId") REFERENCES "UserAccounts" ("Id") ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS "IX_SyncJobGrants_UserId"
            ON "SyncJobGrants" ("UserId");
        """;

    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;
    private readonly ILogger<SynchronizerDatabaseInitializer> _logger;
    private readonly AuthOptions _authOptions;
    private readonly IPasswordHasher _passwordHasher;

    /// <summary>
    /// 初始化 <see cref="SynchronizerDatabaseInitializer"/> 实例。
    /// </summary>
    /// <param name="dbContextFactory">数据库上下文工厂。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="authOptions">可选身份认证配置选项（未传入时使用默认值且不自动创建种子管理员）。</param>
    /// <param name="passwordHasher">可选密码哈希器（未传入时使用默认 PBKDF2-SHA256 实现）。</param>
    public SynchronizerDatabaseInitializer(
        IDbContextFactory<SynchronizerDbContext> dbContextFactory,
        ILogger<SynchronizerDatabaseInitializer> logger,
        AuthOptions? authOptions = null,
        IPasswordHasher? passwordHasher = null)
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _authOptions = authOptions ?? new AuthOptions();
        _passwordHasher = passwordHasher ?? new Pbkdf2PasswordHasher();
    }

    /// <summary>
    /// 执行启动期数据库建表、旧库认证表幂等升级、WAL 参数激活、悬挂记录自愈、默认环境注入与可选配置管理员初始化。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);
        await InitializeCoreAsync(db, seedConfiguredAdmin: true, ct);
    }

    /// <summary>
    /// 针对指定的目标 <see cref="DbContextOptions{SynchronizerDbContext}"/> 执行建 9 表、SQLite 专属 WAL/补列升级、
    /// 悬挂运行自愈与默认 <c>Dev/Test/Prod</c> 环境注入（供首次引导向导在热切换前预热新元数据库）。
    /// </summary>
    /// <param name="options">待初始化目标数据库的 EF Core 9 上下文配置项。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="seedConfiguredAdmin">是否按 <c>Auth:SeedAdmin*</c> 注入种子管理员（热切换向导场景默认 <see langword="false"/>）。</param>
    public async Task InitializeForOptionsAsync(
        DbContextOptions<SynchronizerDbContext> options,
        CancellationToken ct = default,
        bool seedConfiguredAdmin = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var db = new SynchronizerDbContext(options);
        await InitializeCoreAsync(db, seedConfiguredAdmin, ct);
    }

    private async Task InitializeCoreAsync(
        SynchronizerDbContext db,
        bool seedConfiguredAdmin,
        CancellationToken ct)
    {
        await db.Database.EnsureCreatedAsync(ct);

        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            // 开启 SQLite WAL（Write-Ahead Logging）模式使后台任务写进度心跳与前端 API 读查询并发不互斥。
            await db.Database.ExecuteSqlRawAsync(
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;",
                ct);

            // 兼容既有 App_Data/synchronizer.db：EnsureCreatedAsync 在库非空时会跳过新表与新列，必须幂等补齐认证表、所有权列、作业授权表及自定义 SQL 列。
            await db.Database.ExecuteSqlRawAsync(EnsureAuthTablesSqliteSql, ct);
            await EnsureDataScopeSchemaSqliteAsync(db, ct);
            await EnsureCustomSqlTaskSchemaSqliteAsync(db, ct);
        }
        else
        {
            await EnsureTaskExtensionColumnsRelationalAsync(db, ct);
        }

        await CleanupStaleRunsAsync(db, ct);
        await SeedDefaultEnvironmentsAsync(db, ct);

        if (seedConfiguredAdmin)
        {
            await SeedConfiguredAdminAsync(db, ct);
            await ClaimUnownedAssetsToFirstEnabledAdminAsync(db, ct);
        }
    }

    /// <summary>
    /// 将存量未绑定所有者的历史数据源（默认置为 <see cref="DataSourceShareScope.SharedReadWrite"/> 以保障已有作业平滑过渡）
    /// 与历史同步作业批量认领给指定管理员账号。供启动初始化及 <c>POST /api/auth/setup</c> 首次引导时复用。
    /// </summary>
    /// <param name="db">元数据库上下文。</param>
    /// <param name="adminUserId">认领资产的管理员用户 ID。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>本次认领的数据源数量与同步作业数量。</returns>
    public static async Task<(int ClaimedDataSources, int ClaimedJobs)> ClaimUnownedAssetsAsync(
        SynchronizerDbContext db,
        Guid adminUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        // 老库升级的存量历史数据源默认设为公共读写，确保升级前已创建的作业与协作流程不因权限收紧而意外中断；
        // 使用集合级 ExecuteUpdateAsync 直接按 OwnerUserId IS NULL 原子认领，免加载全表且避免历史行 Id 大小写差异引发并发计数异常。
        int claimedDataSources = await db.DataSourceProfiles
            .Where(d => d.OwnerUserId == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.OwnerUserId, adminUserId)
                    .SetProperty(d => d.ShareScope, DataSourceShareScope.SharedReadWrite),
                ct);

        int claimedJobs = await db.SyncJobs
            .Where(j => j.OwnerUserId == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(j => j.OwnerUserId, adminUserId),
                ct);

        return (claimedDataSources, claimedJobs);
    }

    private static async Task EnsureDataScopeSchemaSqliteAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        HashSet<string> dataSourceColumns = await GetSqliteTableColumnsAsync(db, "DataSourceProfiles", ct);
        if (!dataSourceColumns.Contains("OwnerUserId"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "DataSourceProfiles" ADD COLUMN "OwnerUserId" TEXT NULL;""",
                ct);
        }

        if (!dataSourceColumns.Contains("ShareScope"))
        {
            // 旧库补列时默认填 SharedReadWrite，使历史数据源在认领前后都保持跨运维可见可用。
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "DataSourceProfiles" ADD COLUMN "ShareScope" TEXT NOT NULL DEFAULT 'SharedReadWrite';""",
                ct);
        }

        await db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_DataSourceProfiles_OwnerUserId_ShareScope" ON "DataSourceProfiles" ("OwnerUserId", "ShareScope");""",
            ct);

        HashSet<string> jobColumns = await GetSqliteTableColumnsAsync(db, "SyncJobs", ct);
        if (!jobColumns.Contains("OwnerUserId"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SyncJobs" ADD COLUMN "OwnerUserId" TEXT NULL;""",
                ct);
        }

        await db.Database.ExecuteSqlRawAsync(
            """CREATE INDEX IF NOT EXISTS "IX_SyncJobs_OwnerUserId" ON "SyncJobs" ("OwnerUserId");""",
            ct);

        await db.Database.ExecuteSqlRawAsync(EnsureSyncJobGrantsTableSqliteSql, ct);
    }

    private static async Task EnsureCustomSqlTaskSchemaSqliteAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        // 老版 SQLite 数据库中 SyncTableTasks 缺少 SourceKind / SourceQuerySql 列，通过 PRAGMA table_info 幂等补齐实现零删库平滑升级。
        HashSet<string> taskColumns = await GetSqliteTableColumnsAsync(db, "SyncTableTasks", ct);
        if (!taskColumns.Contains("SourceKind"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SyncTableTasks" ADD COLUMN "SourceKind" TEXT NOT NULL DEFAULT 'Table';""",
                ct);
        }

        if (!taskColumns.Contains("SourceQuerySql"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SyncTableTasks" ADD COLUMN "SourceQuerySql" TEXT NULL;""",
                ct);
        }

        if (!taskColumns.Contains("SourceApiConfigJson"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SyncTableTasks" ADD COLUMN "SourceApiConfigJson" TEXT NULL;""",
                ct);
        }

        if (!taskColumns.Contains("Title"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SyncTableTasks" ADD COLUMN "Title" TEXT NULL;""",
                ct);
        }

        if (!taskColumns.Contains("Description"))
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SyncTableTasks" ADD COLUMN "Description" TEXT NULL;""",
                ct);
        }
    }


    private static async Task EnsureTaskExtensionColumnsRelationalAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        // 兼容既有外部元数据库（SQL Server / PostgreSQL / MySQL）：EnsureCreatedAsync 不会为已存在的表补齐新增列，
        // 此处通过幂等条件 DDL 自动补齐 SourceApiConfigJson / Title / Description，避免历史库升级后报无效列名错误。
        string provider = db.Database.ProviderName ?? string.Empty;
        if (provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                IF COL_LENGTH(N'SyncTableTasks', N'SourceApiConfigJson') IS NULL
                    ALTER TABLE [SyncTableTasks] ADD [SourceApiConfigJson] NVARCHAR(MAX) NULL;
                IF COL_LENGTH(N'SyncTableTasks', N'Title') IS NULL
                    ALTER TABLE [SyncTableTasks] ADD [Title] NVARCHAR(128) NULL;
                IF COL_LENGTH(N'SyncTableTasks', N'Description') IS NULL
                    ALTER TABLE [SyncTableTasks] ADD [Description] NVARCHAR(512) NULL;
                """,
                ct);
        }
        else if (provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                ALTER TABLE "SyncTableTasks" ADD COLUMN IF NOT EXISTS "SourceApiConfigJson" text NULL;
                ALTER TABLE "SyncTableTasks" ADD COLUMN IF NOT EXISTS "Title" character varying(128) NULL;
                ALTER TABLE "SyncTableTasks" ADD COLUMN IF NOT EXISTS "Description" character varying(512) NULL;
                """,
                ct);
        }
    }

    private static async Task<HashSet<string>> GetSqliteTableColumnsAsync(
        SynchronizerDbContext db,
        string tableName,
        CancellationToken ct)
    {
        DbConnection connection = db.Database.GetDbConnection();
        bool shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(ct);
        }

        try
        {
            await using DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"""PRAGMA table_info("{tableName}");""";
            await using DbDataReader reader = await cmd.ExecuteReaderAsync(ct);
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(ct))
            {
                columns.Add(reader.GetString(1));
            }

            return columns;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private async Task ClaimUnownedAssetsToFirstEnabledAdminAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        Guid? firstAdminId = await db.UserAccounts
            .AsNoTracking()
            .Where(u => u.Role == UserRole.Admin && u.IsEnabled)
            .OrderBy(u => u.CreatedAtUtc)
            .ThenBy(u => u.Id)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct);

        if (!firstAdminId.HasValue)
        {
            return;
        }

        (int claimedDs, int claimedJobs) = await ClaimUnownedAssetsAsync(db, firstAdminId.Value, ct);
        if (claimedDs > 0 || claimedJobs > 0)
        {
            _logger.LogInformation(
                "Claimed {DataSourceCount} unowned DataSource(s) (as SharedReadWrite) and {JobCount} unowned SyncJob(s) to initial Admin '{AdminUserId}'.",
                claimedDs,
                claimedJobs,
                firstAdminId.Value);
        }
    }

    private async Task CleanupStaleRunsAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        DateTime nowUtc = DateTime.UtcNow;

        List<Guid> staleRunIds = await db.SyncRuns
            .AsNoTracking()
            .Where(r => r.Status == SyncRunStatus.Queued || r.Status == SyncRunStatus.Running)
            .Select(r => r.Id)
            .ToListAsync(ct);

        List<Guid> staleLogRunIds = await db.SyncTableRunLogs
            .AsNoTracking()
            .Where(l => l.Status == SyncRunStatus.Queued || l.Status == SyncRunStatus.Running)
            .Select(l => l.SyncRunId)
            .Distinct()
            .ToListAsync(ct);

        HashSet<Guid> affectedRunIds = [.. staleRunIds, .. staleLogRunIds];
        if (affectedRunIds.Count == 0)
        {
            return;
        }

        List<SyncRun> affectedRuns = await db.SyncRuns
            .Include(r => r.TableLogs)
            .Where(r => affectedRunIds.Contains(r.Id))
            .ToListAsync(ct);

        int cleanedRunCount = 0;
        int cleanedLogCount = 0;

        foreach (SyncRun run in affectedRuns)
        {
            if (run.Status is SyncRunStatus.Queued or SyncRunStatus.Running)
            {
                run.Status = SyncRunStatus.Failed;
                run.FinishedAtUtc = nowUtc;
                run.LastHeartbeatUtc = nowUtc;
                run.ErrorSummary = string.IsNullOrWhiteSpace(run.ErrorSummary)
                    ? HostRestartErrorSummary
                    : $"{run.ErrorSummary} ({HostRestartErrorSummary})";
                cleanedRunCount++;
            }

            foreach (SyncTableRunLog log in run.TableLogs.Where(l => l.Status is SyncRunStatus.Queued or SyncRunStatus.Running))
            {
                log.Status = SyncRunStatus.Failed;
                log.FinishedAtUtc = nowUtc;
                log.LastHeartbeatUtc = nowUtc;
                log.ErrorSummary = string.IsNullOrWhiteSpace(log.ErrorSummary)
                    ? HostRestartErrorSummary
                    : $"{log.ErrorSummary} ({HostRestartErrorSummary})";
                cleanedLogCount++;
            }

            // 崩溃自愈后必须按完整 TableLogs 重算父级聚合指标，确保 FailedTables/SucceededTables 与明细一致。
            run.SucceededTables = run.TableLogs.Count(l => l.Status == SyncRunStatus.Succeeded);
            run.FailedTables = run.TableLogs.Count(l => l.Status == SyncRunStatus.Failed);
            run.RowsRead = run.TableLogs.Sum(l => l.RowsRead);
            run.RowsWritten = run.TableLogs.Sum(l => l.RowsWritten);
            run.BatchesProcessed = run.TableLogs.Sum(l => l.BatchesProcessed);
        }

        await db.SaveChangesAsync(ct);
        _logger.LogWarning(
            "Cleaned up {RunCount} stale SyncRuns and {TableLogCount} stale SyncTableRunLogs interrupted by previous host shutdown.",
            cleanedRunCount,
            cleanedLogCount);
    }

    private async Task SeedDefaultEnvironmentsAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        if (await db.EnvironmentProfiles.AnyAsync(ct))
        {
            return;
        }

        DateTime nowUtc = DateTime.UtcNow;
        var defaults = new[]
        {
            new EnvironmentProfile
            {
                Key = "Dev",
                Name = "开发环境 (Development)",
                Description = "本地与开发联调默认环境",
                DefaultBatchSize = 2000,
                MaxParallelTables = 2,
                DefaultCommandTimeoutSeconds = 120,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            new EnvironmentProfile
            {
                Key = "Test",
                Name = "测试环境 (Testing)",
                Description = "集成测试与预发布验证环境",
                DefaultBatchSize = 2000,
                MaxParallelTables = 4,
                DefaultCommandTimeoutSeconds = 120,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            new EnvironmentProfile
            {
                Key = "Prod",
                Name = "生产环境 (Production)",
                Description = "高吞吐正式生产同步环境",
                DefaultBatchSize = 5000,
                MaxParallelTables = 4,
                DefaultCommandTimeoutSeconds = 300,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            }
        };

        db.EnvironmentProfiles.AddRange(defaults);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Seeded default environment profiles: Dev, Test, Prod.");
    }

    private async Task SeedConfiguredAdminAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        string? rawUsername = _authOptions.SeedAdminUsername;
        string? rawPassword = _authOptions.SeedAdminPassword;

        // 未显式配置种子管理员时严禁注入硬编码弱默认密码，交由首次部署调用 POST /api/auth/setup 初始化。
        if (string.IsNullOrWhiteSpace(rawUsername) || string.IsNullOrWhiteSpace(rawPassword))
        {
            return;
        }

        if (!OpaqueBearerTokenHelper.IsValidUsername(rawUsername))
        {
            _logger.LogWarning(
                "Skipping Auth:SeedAdminUsername initialization because username does not match ^[A-Za-z0-9._-]{{3,64}}$.");
            return;
        }

        if (!OpaqueBearerTokenHelper.IsValidPassword(rawPassword))
        {
            _logger.LogWarning(
                "Skipping Auth:SeedAdminUsername initialization because Auth:SeedAdminPassword length must be between {Min} and {Max}.",
                OpaqueBearerTokenHelper.MinPasswordLength,
                OpaqueBearerTokenHelper.MaxPasswordLength);
            return;
        }

        if (await db.UserAccounts.AnyAsync(ct))
        {
            return;
        }

        string trimmedUsername = rawUsername.Trim();
        string displayName = string.IsNullOrWhiteSpace(_authOptions.SeedAdminDisplayName)
            ? trimmedUsername
            : _authOptions.SeedAdminDisplayName.Trim();
        if (displayName.Length > OpaqueBearerTokenHelper.MaxDisplayNameLength)
        {
            displayName = displayName[..OpaqueBearerTokenHelper.MaxDisplayNameLength];
        }

        DateTime nowUtc = DateTime.UtcNow;
        var admin = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = trimmedUsername,
            NormalizedUsername = OpaqueBearerTokenHelper.NormalizeUsername(trimmedUsername),
            DisplayName = displayName,
            PasswordHash = _passwordHasher.HashPassword(rawPassword),
            Role = UserRole.Admin,
            IsEnabled = true,
            MustChangePassword = false,
            FailedLoginAttempts = 0,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };

        db.UserAccounts.Add(admin);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Seeded initial Admin account '{Username}' from configuration.", trimmedUsername);
    }
}
