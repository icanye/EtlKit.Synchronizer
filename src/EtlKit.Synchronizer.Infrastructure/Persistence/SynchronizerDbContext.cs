using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// EtlKit.Synchronizer 多引擎关系型元数据库上下文（兼容 SQLite / PostgreSQL / MySQL / SQL Server / Oracle），
/// 统一管理环境、数据源、同步作业、子表任务、运行日志、用户认证会话以及作业共享授权共 9 张核心表。
/// </summary>
public sealed class SynchronizerDbContext : DbContext
{
    /// <summary>
    /// 初始化 <see cref="SynchronizerDbContext"/> 实例。
    /// </summary>
    /// <param name="options">EF Core 数据库上下文配置项。</param>
    public SynchronizerDbContext(DbContextOptions<SynchronizerDbContext> options)
        : base(options)
    {
    }

    /// <summary>
    /// 多环境参数配置表（如 Dev、Test、Prod）。
    /// </summary>
    public DbSet<EnvironmentProfile> EnvironmentProfiles => Set<EnvironmentProfile>();

    /// <summary>
    /// 数据源连接与驱动调优参数配置表。
    /// </summary>
    public DbSet<DataSourceProfile> DataSourceProfiles => Set<DataSourceProfile>();

    /// <summary>
    /// 同步作业主表。
    /// </summary>
    public DbSet<SyncJob> SyncJobs => Set<SyncJob>();

    /// <summary>
    /// 同步作业下的分阶段单表同步任务表。
    /// </summary>
    public DbSet<SyncTableTask> SyncTableTasks => Set<SyncTableTask>();

    /// <summary>
    /// 作业运行历史汇总表。
    /// </summary>
    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();

    /// <summary>
    /// 单表运行指标、水位线推进与诊断日志表。
    /// </summary>
    public DbSet<SyncTableRunLog> SyncTableRunLogs => Set<SyncTableRunLog>();

    /// <summary>
    /// 系统用户账号与 RBAC 角色表。
    /// </summary>
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();

    /// <summary>
    /// 服务端可即时吊销的 Bearer Token 哈希会话表。
    /// </summary>
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();

    /// <summary>
    /// 同步作业显式共享授权表（控制 Operator 替班操作与 Viewer 定向只读权限）。
    /// </summary>
    public DbSet<SyncJobGrant> SyncJobGrants => Set<SyncJobGrant>();

    /// <summary>
    /// 配置 9 张核心元数据、认证与行级授权表的列约束、枚举可读字符串映射、JSON 值转换器与级联索引。
    /// </summary>
    /// <param name="modelBuilder">EF Core 模型构建器。</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        ConfigureEnvironmentProfiles(modelBuilder);
        ConfigureDataSourceProfiles(modelBuilder);
        ConfigureSyncJobs(modelBuilder);
        ConfigureSyncTableTasks(modelBuilder);
        ConfigureSyncRuns(modelBuilder);
        ConfigureSyncTableRunLogs(modelBuilder);
        ConfigureUserAccounts(modelBuilder);
        ConfigureAuthSessions(modelBuilder);
        ConfigureSyncJobGrants(modelBuilder);
        ApplyUtcDateTimeKindConvention(modelBuilder);
    }

    /// <summary>
    /// 统一为 9 张元数据表中的所有 <see cref="DateTime"/> / <see cref="DateTime"/>? 列注入 UTC Kind 转换器：
    /// SQL Server (datetime2)、MySQL (datetime)、Oracle (TIMESTAMP) 与 SQLite (TEXT) 读取回内存时默认返回
    /// <see cref="DateTimeKind.Unspecified"/>，导致 System.Text.Json 序列化省略末尾 'Z'，前端按本地时间误解析少加时区偏移。
    /// 强制标注 <see cref="DateTimeKind.Utc"/> 后，所有接口时间字段均输出标准带 'Z' 的 ISO-8601 UTC 字符串。
    /// </summary>
    private static void ApplyUtcDateTimeKindConvention(ModelBuilder modelBuilder)
    {
        var utcConverter = new ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        var nullableUtcConverter = new ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue
                ? (v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc))
                : null,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime))
                {
                    property.SetValueConverter(utcConverter);
                }
                else if (property.ClrType == typeof(DateTime?))
                {
                    property.SetValueConverter(nullableUtcConverter);
                }
            }
        }
    }

    private static void ConfigureEnvironmentProfiles(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<EnvironmentProfile>();
        entity.ToTable("EnvironmentProfiles");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.Key).IsRequired().HasMaxLength(64);
        entity.HasIndex(x => x.Key).IsUnique();
        entity.Property(x => x.Name).IsRequired().HasMaxLength(128);
        entity.Property(x => x.Description).HasMaxLength(512);
        entity.Property(x => x.Variables)
            .HasColumnName("VariablesJson")
            .IsRequired()
            .HasConversion(
                SqliteJsonValueConverters.CaseInsensitiveDictionaryConverter,
                SqliteJsonValueConverters.CaseInsensitiveDictionaryComparer);
    }

    private static void ConfigureDataSourceProfiles(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<DataSourceProfile>();
        entity.ToTable("DataSourceProfiles");
        entity.HasKey(x => x.Id);
        entity.Ignore(x => x.EffectivePort);
        entity.Property(x => x.Name).IsRequired().HasMaxLength(128);
        entity.HasIndex(x => x.Name).IsUnique();
        entity.Property(x => x.Engine).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(x => x.Host).IsRequired().HasMaxLength(256);
        entity.Property(x => x.DatabaseName).IsRequired().HasMaxLength(256);
        entity.Property(x => x.DefaultSchema).HasMaxLength(128);
        entity.Property(x => x.Username).IsRequired().HasMaxLength(128);
        entity.Property(x => x.EnvironmentKey).HasMaxLength(64);
        entity.HasIndex(x => x.EnvironmentKey);
        entity.Property(x => x.Options)
            .HasColumnName("OptionsJson")
            .IsRequired()
            .HasConversion(
                SqliteJsonValueConverters.DriverOptionsConverter,
                SqliteJsonValueConverters.DriverOptionsComparer);

        // 数据源所有权与分层共享约束：用户仍持有数据源时通过 Restrict 阻止误删账号，强制管理员先执行离职资产过户。
        entity.Property(x => x.ShareScope).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.HasIndex(x => new { x.OwnerUserId, x.ShareScope });
        entity.HasOne<UserAccount>()
            .WithMany()
            .HasForeignKey(x => x.OwnerUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureSyncJobs(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<SyncJob>();
        entity.ToTable("SyncJobs");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.Name).IsRequired().HasMaxLength(128);
        entity.HasIndex(x => x.Name).IsUnique();
        entity.Property(x => x.Description).HasMaxLength(1024);
        entity.Property(x => x.EnvironmentKey).IsRequired().HasMaxLength(64);
        entity.HasIndex(x => x.EnvironmentKey);
        entity.Property(x => x.CronExpression).HasMaxLength(128);
        entity.Property(x => x.TimeZoneId).IsRequired().HasMaxLength(128);

        // 作业所有权约束：用户仍持有同步作业时通过 Restrict 保护外键，防止离职删号产生孤儿作业。
        entity.HasIndex(x => x.OwnerUserId);
        entity.HasOne<UserAccount>()
            .WithMany()
            .HasForeignKey(x => x.OwnerUserId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasMany(x => x.Tasks)
            .WithOne()
            .HasForeignKey(t => t.SyncJobId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureSyncTableTasks(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<SyncTableTask>();
        entity.ToTable("SyncTableTasks");
        entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.SyncJobId, x.ExecutionStage });
        entity.HasIndex(x => x.SourceDataSourceId);
        entity.HasIndex(x => x.TargetDataSourceId);

        entity.Property(x => x.Title).HasMaxLength(128);
        entity.Property(x => x.Description).HasMaxLength(512);
        entity.Property(x => x.SourceKind)
            .HasConversion<string>()
            .IsRequired()
            .HasMaxLength(32)
            .HasDefaultValue(SyncSourceKind.Table);
        // 跨五库兼容原因：Oracle VARCHAR2 上限为 4000 字节，不可对长 SQL 列设置 > 4000 的 HasMaxLength；
        // 去掉上限后由五库驱动自然映射到 TEXT / nvarchar(max) / longtext / NCLOB，具体 16KB 长度红线由 ApiInputValidator 校验。
        entity.Property(x => x.SourceQuerySql);
        entity.Property(x => x.SourceApiConfig)
            .HasColumnName("SourceApiConfigJson")
            .HasConversion(
                SqliteJsonValueConverters.HttpApiSourceConfigConverter,
                SqliteJsonValueConverters.HttpApiSourceConfigComparer);
        entity.Property(x => x.SourceSchema).HasMaxLength(128);
        entity.Property(x => x.SourceTable).IsRequired().HasMaxLength(256);
        entity.Property(x => x.ParameterizedFilterSql).HasMaxLength(2048);
        entity.Property(x => x.TargetSchema).HasMaxLength(128);
        entity.Property(x => x.TargetTable).IsRequired().HasMaxLength(256);
        entity.Property(x => x.SyncMode).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(x => x.SchemaSyncPolicy).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(x => x.WatermarkColumn).HasMaxLength(128);
        entity.Property(x => x.LastWatermarkValue).HasMaxLength(512);
        entity.Property(x => x.OracleEmptyStringPolicy).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(x => x.HighPrecisionNumericPolicy).HasConversion<string>().IsRequired().HasMaxLength(48);

        entity.Property(x => x.LogicalKeyColumns)
            .HasColumnName("LogicalKeyColumnsJson")
            .IsRequired()
            .HasConversion(
                SqliteJsonValueConverters.StringListConverter,
                SqliteJsonValueConverters.StringListComparer);

        entity.Property(x => x.ColumnMappings)
            .HasColumnName("ColumnMappingsJson")
            .IsRequired()
            .HasConversion(
                SqliteJsonValueConverters.ColumnMappingsConverter,
                SqliteJsonValueConverters.ColumnMappingsComparer);

        entity.HasOne<DataSourceProfile>()
            .WithMany()
            .HasForeignKey(x => x.SourceDataSourceId)
            .OnDelete(DeleteBehavior.Restrict);

        entity.HasOne<DataSourceProfile>()
            .WithMany()
            .HasForeignKey(x => x.TargetDataSourceId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureSyncRuns(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<SyncRun>();
        entity.ToTable("SyncRuns");
        entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.SyncJobId, x.CreatedAtUtc });
        entity.HasIndex(x => x.Status);

        entity.Property(x => x.JobNameSnapshot).IsRequired().HasMaxLength(128);
        entity.Property(x => x.EnvironmentKey).IsRequired().HasMaxLength(64);
        entity.Property(x => x.TriggerSource).IsRequired().HasMaxLength(64);
        entity.Property(x => x.Status).HasConversion<string>().IsRequired().HasMaxLength(32);

        entity.HasOne<SyncJob>()
            .WithMany()
            .HasForeignKey(x => x.SyncJobId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasMany(x => x.TableLogs)
            .WithOne()
            .HasForeignKey(l => l.SyncRunId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureSyncTableRunLogs(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<SyncTableRunLog>();
        entity.ToTable("SyncTableRunLogs");
        entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.SyncRunId, x.ExecutionStage });
        entity.HasIndex(x => x.SyncJobId);

        // 注意：SyncTableTaskId 仅建立普通查询索引而不设强外键约束。
        // 原因：用户在编辑作业（PUT /api/jobs/{id}）增删调整子表任务时，历史 SyncRun 下的运行审计日志仍须完整保留且不可因任务替换报错。
        entity.HasIndex(x => x.SyncTableTaskId);

        entity.Property(x => x.EnvironmentKey).IsRequired().HasMaxLength(64);
        entity.Property(x => x.TriggerSource).IsRequired().HasMaxLength(64);
        entity.Property(x => x.SourceTable).IsRequired().HasMaxLength(512);
        entity.Property(x => x.TargetTable).IsRequired().HasMaxLength(512);
        entity.Property(x => x.SyncMode).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(x => x.Status).HasConversion<string>().IsRequired().HasMaxLength(32);
        entity.Property(x => x.NewWatermarkValue).HasMaxLength(512);
    }

    private static void ConfigureUserAccounts(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<UserAccount>();
        entity.ToTable("UserAccounts");
        entity.HasKey(x => x.Id);

        entity.Property(x => x.Username).IsRequired().HasMaxLength(64);
        entity.Property(x => x.NormalizedUsername).IsRequired().HasMaxLength(64);
        entity.HasIndex(x => x.NormalizedUsername).IsUnique();
        entity.HasIndex(x => new { x.Role, x.IsEnabled });

        entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(128);
        entity.Property(x => x.PasswordHash).IsRequired().HasMaxLength(512);
        entity.Property(x => x.Role).HasConversion<string>().IsRequired().HasMaxLength(32);
    }

    private static void ConfigureAuthSessions(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<AuthSession>();
        entity.ToTable("AuthSessions");
        entity.HasKey(x => x.Id);

        entity.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);
        entity.HasIndex(x => x.TokenHash).IsUnique();
        entity.HasIndex(x => x.UserId);
        entity.HasIndex(x => x.ExpiresAtUtc);

        entity.HasOne<UserAccount>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureSyncJobGrants(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<SyncJobGrant>();
        entity.ToTable("SyncJobGrants");
        entity.HasKey(x => new { x.SyncJobId, x.UserId });
        entity.HasIndex(x => x.UserId);

        entity.Property(x => x.Permission).HasConversion<string>().IsRequired().HasMaxLength(32);

        // 双级联外键：作业被删除或被授权用户离职删除时自动清理对应共享授权，避免悬空授权记录。
        entity.HasOne<SyncJob>()
            .WithMany()
            .HasForeignKey(x => x.SyncJobId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<UserAccount>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
