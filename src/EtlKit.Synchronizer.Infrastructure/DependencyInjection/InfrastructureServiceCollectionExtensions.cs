using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Infrastructure.Orchestration;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using EtlKit.Synchronizer.Infrastructure.Transfer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EtlKit.Synchronizer.Infrastructure.DependencyInjection;

/// <summary>
/// 基础设施层（Layer 3）依赖注入注册扩展：集中装配数据保护密钥环、多引擎可热切换元数据库上下文工厂、连接串卫士与原生作业编排器。
/// </summary>
public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// 默认 SQLite 元数据库连接字符串。
    /// </summary>
    public const string DefaultSqliteConnectionString = "Data Source=App_Data/synchronizer.db";

    /// <summary>
    /// 向服务容器显式注册 <c>EtlKit.Synchronizer.Infrastructure</c> 的全部持久化、安全与调度编排服务。
    /// </summary>
    /// <param name="services">依赖注入服务集合。</param>
    /// <param name="configuration">宿主应用配置。</param>
    /// <returns>链式服务集合本身。</returns>
    public static IServiceCollection AddSynchronizerInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        string keysDirectory = configuration["Synchronizer:DataProtectionKeysPath"]
            ?? Path.Combine("App_Data", "keys");
        Directory.CreateDirectory(keysDirectory);

        services.AddDataProtection()
            .SetApplicationName("EtlKit.Synchronizer")
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));

        services.AddSingleton<ICredentialProtector, DataProtectionCredentialProtector>();
        services.AddSingleton<SqlitePragmaConnectionInterceptor>();
        services.AddSingleton<MetadataBootstrapStore>();

        // 统一通过 DynamicSynchronizerDbContextFactory 提供 Singleton 工厂与 Scoped DbContext：
        // 首次引导向导执行 SwitchActiveDatabase 热切换后，下一次 API 请求与后台编排任务立即命中新元数据库，无需重启进程。
        services.AddSingleton<DynamicSynchronizerDbContextFactory>();
        services.AddSingleton<IDbContextFactory<SynchronizerDbContext>>(
            sp => sp.GetRequiredService<DynamicSynchronizerDbContextFactory>());
        services.AddScoped<SynchronizerDbContext>(
            sp => sp.GetRequiredService<IDbContextFactory<SynchronizerDbContext>>().CreateDbContext());

        var authOptions = new AuthOptions();
        configuration.GetSection(AuthOptions.SectionName).Bind(authOptions);
        services.AddSingleton(authOptions);
        services.AddSingleton<Pbkdf2PasswordHasher>();
        services.AddSingleton<IPasswordHasher>(sp => sp.GetRequiredService<Pbkdf2PasswordHasher>());

        services.AddSingleton<IEnvironmentInterpolator, EnvironmentInterpolator>();
        services.AddSingleton<IConnectionStringGuard, ConnectionStringGuard>();

        services.AddSingleton<SynchronizerDatabaseInitializer>();

        services.AddSingleton<SyncRunStateStore>();
        services.AddSingleton<SyncRunExecutor>();
        services.AddSingleton<NativeSyncJobOrchestrator>();
        services.AddSingleton<ISyncJobOrchestrator>(sp => sp.GetRequiredService<NativeSyncJobOrchestrator>());
        services.AddHostedService<SyncSchedulerHostedService>();
        services.AddSingleton<GlobalTransferService>();

        return services;
    }
}
