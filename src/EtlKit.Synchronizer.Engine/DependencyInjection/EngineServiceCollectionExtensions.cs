using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Engine.Adapters.Doris;
using EtlKit.Synchronizer.Engine.Adapters.HttpApi;
using EtlKit.Synchronizer.Engine.Adapters.MySql;
using EtlKit.Synchronizer.Engine.Adapters.Oracle;
using EtlKit.Synchronizer.Engine.Adapters.Postgres;
using EtlKit.Synchronizer.Engine.Adapters.SqlServer;
using EtlKit.Synchronizer.Engine.Pipeline;
using EtlKit.Synchronizer.Engine.Schema;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.DependencyInjection;

/// <summary>
/// <c>EtlKit.Synchronizer.Engine</c> 数据面与多引擎方言适配器的纯正 <see cref="IServiceCollection"/> 显式依赖注入扩展。
/// 严格遵循零反射扫描与无状态键控单例生命周期规范。
/// </summary>
public static class EngineServiceCollectionExtensions
{
    /// <summary>
    /// 注册跨数据库与 HTTP API 同步引擎核心组件：Doris <c>Stream Load</c> 与 <c>HttpApiSource</c> 专用 <see cref="HttpClient"/>、
    /// 行数据归一化器、表结构同步器、<c>EtlKit</c> 流式管道执行器以及各引擎的键控方言提供程序、读取器与写入器。
    /// </summary>
    /// <param name="services">依赖注入服务集合。</param>
    /// <returns>链式返回同一个 <see cref="IServiceCollection"/> 实例。</returns>
    public static IServiceCollection AddSynchronizerEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Doris Stream Load 专用命名 HttpClient：
        // 1. 强制关闭 AllowAutoRedirect，防止从 FE :8030 收到 307 跳转至 BE :8040 时被 .NET 自动剥离 Basic Auth 请求头导致 401；
        // 2. 将 HttpClient.Timeout 设为 InfiniteTimeSpan，交由单次 Stream Load 请求级 CancellationTokenSource 精细控制超时；
        // 3. 设置 PooledConnectionLifetime = 10 分钟，兼顾 TCP 连接池高吞吐复用与集群 DNS 变更感知。
        services.AddHttpClient(DorisStreamLoadClient.HttpClientName, client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                UseCookies = false
            });

        // HTTP/REST API 源端专用命名 HttpClient：
        // 默认关闭自动重定向以防范 SSRF 与认证头向第三方主机外泄；超时交由单次请求级 CancellationTokenSource 控制。
        services.AddHttpClient(HttpApiAuthClient.HttpClientName, client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                UseCookies = false
            });

        // 显式绑定 IHttpClientFactory 构造函数，避免 DI 容器同时解析到 AddHttpClient 注册的 HttpClient 与 IHttpClientFactory 时触发构造函数二义性异常
        services.AddSingleton<DorisStreamLoadClient>(sp => new DorisStreamLoadClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<DorisStreamLoadClient>>()));
        services.AddSingleton<HttpApiAuthClient>(sp => new HttpApiAuthClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<HttpApiAuthClient>>()));
        services.AddSingleton<RowNormalizer>();
        services.AddSingleton<ISchemaSynchronizer, SchemaSynchronizer>();
        services.AddSingleton<ISyncPipelineRunner, EtlKitSyncPipelineRunner>();

        // 1. Microsoft SQL Server 键控适配器
        services.AddKeyedSingleton<IDbDialectSchemaProvider, SqlServerSchemaProvider>(DbEngine.SqlServer);
        services.AddKeyedSingleton<IDbSourceReader, SqlServerSourceReader>(DbEngine.SqlServer);
        services.AddKeyedSingleton<IDbTargetWriter, SqlServerTargetWriter>(DbEngine.SqlServer);

        // 2. MySQL 键控适配器
        services.AddKeyedSingleton<IDbDialectSchemaProvider, MySqlSchemaProvider>(DbEngine.MySql);
        services.AddKeyedSingleton<IDbSourceReader, MySqlSourceReader>(DbEngine.MySql);
        services.AddKeyedSingleton<IDbTargetWriter, MySqlTargetWriter>(DbEngine.MySql);

        // 3. Apache Doris 键控适配器（MySQL 协议读 + 自适应 HTTP Stream Load 写）
        services.AddKeyedSingleton<IDbDialectSchemaProvider, DorisSchemaProvider>(DbEngine.Doris);
        services.AddKeyedSingleton<IDbSourceReader, DorisSourceReader>(DbEngine.Doris);
        services.AddKeyedSingleton<IDbTargetWriter, DorisTargetWriter>(DbEngine.Doris);

        // 4. Oracle 键控适配器
        services.AddKeyedSingleton<IDbDialectSchemaProvider, OracleSchemaProvider>(DbEngine.Oracle);
        services.AddKeyedSingleton<IDbSourceReader, OracleSourceReader>(DbEngine.Oracle);
        services.AddKeyedSingleton<IDbTargetWriter, OracleTargetWriter>(DbEngine.Oracle);

        // 5. PostgreSQL 键控适配器
        services.AddKeyedSingleton<IDbDialectSchemaProvider, PostgresSchemaProvider>(DbEngine.Postgres);
        services.AddKeyedSingleton<IDbSourceReader, PostgresSourceReader>(DbEngine.Postgres);
        services.AddKeyedSingleton<IDbTargetWriter, PostgresTargetWriter>(DbEngine.Postgres);

        // 6. HTTP/REST API 键控适配器（仅支持作为同步源端，不注册 IDbTargetWriter）
        services.AddKeyedSingleton<IDbDialectSchemaProvider, HttpApiSchemaProvider>(DbEngine.HttpApi, (sp, _) =>
            new HttpApiSchemaProvider(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<HttpApiAuthClient>()));
        services.AddKeyedSingleton<IDbSourceReader, HttpApiSourceReader>(DbEngine.HttpApi, (sp, _) =>
            new HttpApiSourceReader(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<HttpApiAuthClient>(),
                sp.GetRequiredService<ILogger<HttpApiSourceReader>>()));

        return services;
    }
}
