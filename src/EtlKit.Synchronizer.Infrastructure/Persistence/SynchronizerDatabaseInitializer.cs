using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 元数据库启动初始化器：负责建表、旧版 SQLite 库认证表平滑升级、开启 WAL 模式、清理悬挂运行记录以及初始化默认环境与可选配置管理员。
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
        await db.Database.EnsureCreatedAsync(ct);

        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            // 开启 SQLite WAL（Write-Ahead Logging）模式使后台任务写进度心跳与前端 API 读查询并发不互斥。
            await db.Database.ExecuteSqlRawAsync(
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;",
                ct);

            // 兼容既有 App_Data/synchronizer.db：EnsureCreatedAsync 在库非空时会跳过新表，必须幂等补齐认证表与索引。
            await db.Database.ExecuteSqlRawAsync(EnsureAuthTablesSqliteSql, ct);
        }

        await CleanupStaleRunsAsync(db, ct);
        await SeedDefaultEnvironmentsAsync(db, ct);
        await SeedConfiguredAdminAsync(db, ct);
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
