using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 元数据库启动初始化器：负责建表、开启 SQLite WAL 高并发读写模式、清理进程崩溃遗留的悬挂运行记录并初始化默认环境配置。
/// </summary>
public sealed class SynchronizerDatabaseInitializer
{
    /// <summary>
    /// 宿主重启自动收口悬挂任务时写入的标准错误说明。
    /// </summary>
    public const string HostRestartErrorSummary = "Interrupted by host restart";

    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;
    private readonly ILogger<SynchronizerDatabaseInitializer> _logger;

    /// <summary>
    /// 初始化 <see cref="SynchronizerDatabaseInitializer"/> 实例。
    /// </summary>
    /// <param name="dbContextFactory">数据库上下文工厂。</param>
    /// <param name="logger">日志记录器。</param>
    public SynchronizerDatabaseInitializer(
        IDbContextFactory<SynchronizerDbContext> dbContextFactory,
        ILogger<SynchronizerDatabaseInitializer> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    /// <summary>
    /// 执行启动期数据库建表、WAL 参数激活、悬挂记录自愈以及默认三套环境（Dev/Test/Prod）种子数据注入。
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
        }

        await CleanupStaleRunsAsync(db, ct);
        await SeedDefaultEnvironmentsAsync(db, ct);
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
}
