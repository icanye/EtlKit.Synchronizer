using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 支持运行期免重启热切换的动态元数据库上下文工厂（线程安全 <c>lock</c> + <c>volatile</c> 不可变运行时快照）。
/// 作为全局 Singleton 注册为 <see cref="IDbContextFactory{SynchronizerDbContext}"/>，所有 API 请求与后台编排器
/// 均在热切换后下一次数据库访问时立即切入新激活的元数据库。
/// </summary>
public sealed class DynamicSynchronizerDbContextFactory : IDbContextFactory<SynchronizerDbContext>
{
    private sealed record ActiveMetadataRuntime(
        MetadataDbProvider Provider,
        bool IsDatabaseConfigured,
        MetadataDatabaseConfig? Config,
        DbContextOptions<SynchronizerDbContext> Options);

    private readonly object _switchLock = new();
    private readonly ILogger<DynamicSynchronizerDbContextFactory> _logger;
    private volatile ActiveMetadataRuntime _current;

    /// <summary>
    /// 初始化 <see cref="DynamicSynchronizerDbContextFactory"/>，严格按照
    /// <c>bootstrap.json</c> -&gt; 显式外部配置 -&gt; 默认 SQLite 三级优先级解析初始元数据库运行时。
    /// </summary>
    public DynamicSynchronizerDbContextFactory(
        IConfiguration configuration,
        MetadataBootstrapStore bootstrapStore,
        ICredentialProtector credentialProtector,
        SqlitePragmaConnectionInterceptor sqliteInterceptor,
        ILogger<DynamicSynchronizerDbContextFactory> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(bootstrapStore);
        ArgumentNullException.ThrowIfNull(credentialProtector);
        ArgumentNullException.ThrowIfNull(sqliteInterceptor);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _current = ResolveInitialRuntime(configuration, bootstrapStore, credentialProtector, sqliteInterceptor);

        _logger.LogInformation(
            "Initialized metadata database runtime with provider '{Provider}' (IsDatabaseConfigured={Configured}).",
            _current.Provider,
            _current.IsDatabaseConfigured);
    }

    /// <summary>
    /// 使用给定运行时选项构造工厂实例（供单元测试验证热切换行为）。
    /// </summary>
    internal DynamicSynchronizerDbContextFactory(
        MetadataDbProvider provider,
        DbContextOptions<SynchronizerDbContext> options,
        ILogger<DynamicSynchronizerDbContextFactory> logger,
        bool isDatabaseConfigured = true,
        MetadataDatabaseConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _current = new ActiveMetadataRuntime(provider, isDatabaseConfigured, config, options);
    }

    /// <summary>
    /// 当前激活的元数据库引擎类型。
    /// </summary>
    public MetadataDbProvider CurrentProvider => _current.Provider;

    /// <summary>
    /// 指示元数据库是否已通过 <c>bootstrap.json</c> 或显式部署配置完成绑定。
    /// </summary>
    public bool IsDatabaseConfigured => _current.IsDatabaseConfigured;

    /// <summary>
    /// 当前激活的元数据库配置快照（当由外部裸配置字符串启动时可能为 <see langword="null"/>）。
    /// </summary>
    public MetadataDatabaseConfig? CurrentConfig => _current.Config;

    /// <summary>
    /// 当前激活的不可变 EF Core 上下文配置项快照。
    /// </summary>
    public DbContextOptions<SynchronizerDbContext> CurrentOptions => _current.Options;

    /// <summary>
    /// 基于当前最新激活的元数据库运行时快照创建独立的 <see cref="SynchronizerDbContext"/> 实例。
    /// </summary>
    /// <returns>新的 <see cref="SynchronizerDbContext"/> 实例。</returns>
    public SynchronizerDbContext CreateDbContext() => new(_current.Options);

    /// <summary>
    /// 异步创建基于当前最新激活元数据库运行时快照的独立 <see cref="SynchronizerDbContext"/> 实例。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>新的 <see cref="SynchronizerDbContext"/> 实例。</returns>
    public Task<SynchronizerDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CreateDbContext());
    }

    /// <summary>
    /// 原子热切换当前进程的激活元数据库运行时（无需重启宿主进程）。
    /// </summary>
    /// <param name="config">已加密落盘的目标元数据库配置。</param>
    /// <param name="options">目标数据库对应的 EF Core 9 上下文配置项。</param>
    public void SwitchActiveDatabase(
        MetadataDatabaseConfig config,
        DbContextOptions<SynchronizerDbContext> options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        MetadataDbProvider previousProvider;
        lock (_switchLock)
        {
            previousProvider = _current.Provider;
            _current = new ActiveMetadataRuntime(
                config.Provider,
                IsDatabaseConfigured: true,
                config,
                options);
        }

        _logger.LogInformation(
            "Hot-switched active metadata database runtime from '{PreviousProvider}' to '{NewProvider}'.",
            previousProvider,
            config.Provider);
    }

    private static ActiveMetadataRuntime ResolveInitialRuntime(
        IConfiguration configuration,
        MetadataBootstrapStore bootstrapStore,
        ICredentialProtector credentialProtector,
        SqlitePragmaConnectionInterceptor sqliteInterceptor)
    {
        // 优先级 1：已落盘的加密 bootstrap.json（由初始化向导保存）具有最高优先级，重启后自动恢复所选引擎。
        if (bootstrapStore.HasPersistedBootstrapFile)
        {
            MetadataDatabaseConfig persisted = bootstrapStore.Load()
                ?? throw new InvalidOperationException(
                    $"Persisted metadata bootstrap configuration at '{bootstrapStore.BootstrapFilePath}' is empty or invalid.");

            string? decryptedPassword = string.IsNullOrEmpty(persisted.EncryptedPassword)
                ? null
                : credentialProtector.Unprotect(persisted.EncryptedPassword);

            DbContextOptions<SynchronizerDbContext> persistedOptions = MetadataConnectionStringBuilder.BuildDbContextOptions(
                persisted,
                decryptedPassword,
                sqliteInterceptor);

            return new ActiveMetadataRuntime(
                persisted.Provider,
                IsDatabaseConfigured: true,
                persisted,
                persistedOptions);
        }

        // 优先级 2：运维或测试显式注入的外部配置（ConnectionStrings:SynchronizerMetadata / Synchronizer:MetadataProvider / 非默认 SqliteConnectionString）。
        string? metadataConnectionString = configuration.GetConnectionString("SynchronizerMetadata");
        string? metadataProviderRaw = configuration["Synchronizer:MetadataProvider"];
        string? configuredSqliteConnectionString = configuration["Synchronizer:SqliteConnectionString"];

        if (!string.IsNullOrWhiteSpace(metadataProviderRaw))
        {
            if (!Enum.TryParse<MetadataDbProvider>(metadataProviderRaw.Trim(), ignoreCase: true, out MetadataDbProvider parsedProvider) ||
                !Enum.IsDefined(parsedProvider))
            {
                throw new InvalidOperationException(
                    $"Configured Synchronizer:MetadataProvider '{metadataProviderRaw}' is invalid.");
            }

            if (!string.IsNullOrWhiteSpace(metadataConnectionString))
            {
                DbContextOptions<SynchronizerDbContext> options = MetadataConnectionStringBuilder.BuildDbContextOptionsForConnectionString(
                    parsedProvider,
                    metadataConnectionString,
                    sqliteInterceptor);
                return new ActiveMetadataRuntime(parsedProvider, IsDatabaseConfigured: true, Config: null, options);
            }

            if (parsedProvider == MetadataDbProvider.Sqlite)
            {
                string sqliteConnStr = string.IsNullOrWhiteSpace(configuredSqliteConnectionString)
                    ? InfrastructureServiceCollectionExtensions.DefaultSqliteConnectionString
                    : configuredSqliteConnectionString;
                MetadataDatabaseConfig sqliteConfig = TryBuildSqliteConfig(sqliteConnStr);
                DbContextOptions<SynchronizerDbContext> options = MetadataConnectionStringBuilder.BuildDbContextOptionsForConnectionString(
                    MetadataDbProvider.Sqlite,
                    sqliteConnStr,
                    sqliteInterceptor);
                return new ActiveMetadataRuntime(MetadataDbProvider.Sqlite, IsDatabaseConfigured: true, sqliteConfig, options);
            }

            var boundConfig = new MetadataDatabaseConfig { Provider = parsedProvider };
            configuration.GetSection("Synchronizer:MetadataDatabase").Bind(boundConfig);
            boundConfig.Provider = parsedProvider;
            string? password = configuration["Synchronizer:MetadataDatabase:Password"];
            DbContextOptions<SynchronizerDbContext> boundOptions = MetadataConnectionStringBuilder.BuildDbContextOptions(
                boundConfig,
                password,
                sqliteInterceptor);
            return new ActiveMetadataRuntime(parsedProvider, IsDatabaseConfigured: true, boundConfig, boundOptions);
        }

        if (!string.IsNullOrWhiteSpace(metadataConnectionString))
        {
            MetadataDatabaseConfig sqliteConfig = TryBuildSqliteConfig(metadataConnectionString);
            DbContextOptions<SynchronizerDbContext> options = MetadataConnectionStringBuilder.BuildDbContextOptionsForConnectionString(
                MetadataDbProvider.Sqlite,
                metadataConnectionString,
                sqliteInterceptor);
            return new ActiveMetadataRuntime(MetadataDbProvider.Sqlite, IsDatabaseConfigured: true, sqliteConfig, options);
        }

        if (!string.IsNullOrWhiteSpace(configuredSqliteConnectionString) &&
            !IsDefaultSqliteConnectionString(configuredSqliteConnectionString))
        {
            MetadataDatabaseConfig sqliteConfig = TryBuildSqliteConfig(configuredSqliteConnectionString);
            DbContextOptions<SynchronizerDbContext> options = MetadataConnectionStringBuilder.BuildDbContextOptionsForConnectionString(
                MetadataDbProvider.Sqlite,
                configuredSqliteConnectionString,
                sqliteInterceptor);
            return new ActiveMetadataRuntime(MetadataDbProvider.Sqlite, IsDatabaseConfigured: true, sqliteConfig, options);
        }

        // 优先级 3：默认开箱即用 SQLite（App_Data/synchronizer.db）。
        // 空库时 IsDatabaseConfigured 为 false 以引导进入前端 2 步向导；若老库已有用户则由 bootstrap-status 实时返回 true。
        var defaultConfig = new MetadataDatabaseConfig
        {
            Provider = MetadataDbProvider.Sqlite,
            SqliteFilePath = MetadataDatabaseConfig.DefaultSqliteFilePath
        };
        DbContextOptions<SynchronizerDbContext> defaultOptions = MetadataConnectionStringBuilder.BuildDbContextOptions(
            defaultConfig,
            decryptedPassword: null,
            sqliteInterceptor);

        return new ActiveMetadataRuntime(
            MetadataDbProvider.Sqlite,
            IsDatabaseConfigured: false,
            defaultConfig,
            defaultOptions);
    }

    private static bool IsDefaultSqliteConnectionString(string connectionString)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            if (builder.Mode == SqliteOpenMode.Memory)
            {
                return false;
            }

            string normalized = (builder.DataSource ?? string.Empty).Trim().Replace('\\', '/');
            return string.Equals(normalized, MetadataDatabaseConfig.DefaultSqliteFilePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static MetadataDatabaseConfig TryBuildSqliteConfig(string connectionString)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            return new MetadataDatabaseConfig
            {
                Provider = MetadataDbProvider.Sqlite,
                SqliteFilePath = string.IsNullOrWhiteSpace(builder.DataSource)
                    ? MetadataDatabaseConfig.DefaultSqliteFilePath
                    : builder.DataSource
            };
        }
        catch
        {
            return new MetadataDatabaseConfig
            {
                Provider = MetadataDbProvider.Sqlite,
                SqliteFilePath = MetadataDatabaseConfig.DefaultSqliteFilePath
            };
        }
    }
}
