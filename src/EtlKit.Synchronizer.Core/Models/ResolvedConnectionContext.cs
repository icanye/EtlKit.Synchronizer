using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 传递给数据库方言探查器、批次源读取器与目标写入器的纯内存、已完成变量插值与密码解密的连接上下文。
/// 该对象绝不落盘持久化；<see cref="DecryptedPassword"/> 标记了 <see cref="JsonIgnoreAttribute"/> 且不会出现在 <see cref="ToString"/> 中，从根源防止敏感凭据外泄。
/// </summary>
public sealed class ResolvedConnectionContext
{
    /// <summary>原始数据源配置 <see cref="DataSourceProfile.Id"/>（同时作为 Doris BE 路由、MySQL 能力探测及 HTTP API 认证令牌缓存的键）。</summary>
    public Guid DataSourceId { get; init; }

    /// <summary>数据源显示名称。</summary>
    public string DataSourceName { get; init; } = string.Empty;

    /// <summary>数据库或接口数据源引擎类型。</summary>
    public DbEngine Engine { get; init; }

    /// <summary>解析变量时实际使用的环境键。</summary>
    public string EnvironmentKey { get; init; } = "Dev";

    /// <summary>完成 <c>${VAR}</c> 插值后的目标主机名、IP 或基础 URL。</summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>实际生效的协议端口（必大于 0）。</summary>
    public int Port { get; init; }

    /// <summary>完成 <c>${VAR}</c> 插值后的数据库名或 Oracle Service Name。</summary>
    public string DatabaseName { get; init; } = string.Empty;

    /// <summary>完成 <c>${VAR}</c> 插值后的默认 Schema 名称（若已配置）。</summary>
    public string? DefaultSchema { get; init; }

    /// <summary>完成 <c>${VAR}</c> 插值后的登录用户名或 API 账号。</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>仅驻留内存的解密后明文密码或 API 密钥；标记 <see cref="JsonIgnoreAttribute"/> 防止被意外序列化至日志或响应。</summary>
    [JsonIgnore]
    public string DecryptedPassword { get; init; } = string.Empty;

    /// <summary>当前生效运行环境的只读变量快照（供 HTTP API 运行期占位符与函数表达式求值使用）。</summary>
    public IReadOnlyDictionary<string, string> EnvironmentVariables { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>已完成附加参数与 Doris <c>BeHostMap</c> 环境变量插值的有效驱动选项副本。</summary>
    public DriverProfileOptions Options { get; init; } = new();

    /// <summary>按“任务级覆盖 &gt; 数据源级覆盖 &gt; 环境默认值 &gt; 系统常量”优先级计算出的有效单批行数。</summary>
    public int EffectiveBatchSize { get; init; } = SyncTableTask.DefaultBatchRowCount;

    /// <summary>按“数据源级覆盖 &gt; 环境默认值 &gt; 120 秒”优先级计算出的有效命令超时秒数。</summary>
    public int EffectiveCommandTimeoutSeconds { get; init; } = 120;

    /// <summary>有效 TCP / 会话建立连接超时秒数。</summary>
    public int EffectiveConnectTimeoutSeconds { get; init; } = 15;

    /// <summary>
    /// 可选的当前关联运行标识（<see cref="SyncRun.Id"/>），用于链路日志关联以及拼接确定性幂等 Doris Stream Load <c>label</c>。
    /// </summary>
    public Guid? CorrelationRunId { get; init; }

    /// <summary>
    /// 结合可选的 <see cref="EnvironmentProfile"/> 解析 <see cref="DataSourceProfile"/>，
    /// 完成所有连接字段的 <c>${VAR}</c> 占位符替换、<see cref="DataSourceProfile.EncryptedPassword"/> 解密以及多级超时/批次优先级合并。
    /// </summary>
    /// <param name="profile">待解析的数据源持久化配置。</param>
    /// <param name="environment">可选的目标运行环境配置（提供变量字典与默认阈值）。</param>
    /// <param name="interpolator">环境变量占位符插值器。</param>
    /// <param name="credentialProtector">凭据加解密器。</param>
    /// <param name="taskBatchSize">可选的表任务级显式批次大小覆盖值。</param>
    /// <param name="correlationRunId">可选的当前运行 ID（用于幂等标签生成）。</param>
    /// <returns>构建完成的纯内存安全连接上下文实例。</returns>
    public static ResolvedConnectionContext From(
        DataSourceProfile profile,
        EnvironmentProfile? environment,
        IEnvironmentInterpolator interpolator,
        ICredentialProtector credentialProtector,
        int? taskBatchSize = null,
        Guid? correlationRunId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(interpolator);
        ArgumentNullException.ThrowIfNull(credentialProtector);

        // 深拷贝并逐项插值扩展参数与 Doris BE 映射字典，避免在并发运行时原地污染原始 DataSourceProfile 实例
        var extraParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in profile.Options.ExtraSafeParameters)
        {
            extraParams[key] = interpolator.Interpolate(value, environment) ?? string.Empty;
        }

        var beHostMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in profile.Options.Doris.BeHostMap)
        {
            var resolvedKey = interpolator.Interpolate(key, environment) ?? key;
            beHostMap[resolvedKey] = interpolator.Interpolate(value, environment) ?? value;
        }

        // HTTP API 选项中的 DefaultHeaders / QueryParameters / PreSyncAuth 模板可能包含运行期函数（如 ${DateNow()}）或认证变量（${auth.token}），
        // 因此此处仅对静态 BaseUrl 执行环境变量插值，其余模板深拷贝保留至请求执行时交由 ApiExpressionEvaluator 统一求值。
        HttpApiDriverOptions srcApi = profile.Options.HttpApi ?? new HttpApiDriverOptions();
        HttpApiAuthOptions srcAuth = srcApi.PreSyncAuth ?? new HttpApiAuthOptions();
        var resolvedHttpApi = new HttpApiDriverOptions
        {
            BaseUrl = interpolator.Interpolate(srcApi.BaseUrl, environment),
            DefaultHeaders = new Dictionary<string, string>(srcApi.DefaultHeaders, StringComparer.OrdinalIgnoreCase),
            DefaultQueryParameters = new Dictionary<string, string>(srcApi.DefaultQueryParameters, StringComparer.OrdinalIgnoreCase),
            RequestTimeoutSeconds = srcApi.RequestTimeoutSeconds > 0 ? srcApi.RequestTimeoutSeconds : 60,
            FollowRedirects = srcApi.FollowRedirects,
            PreSyncAuth = new HttpApiAuthOptions
            {
                Mode = srcAuth.Mode,
                AuthUrl = srcAuth.AuthUrl,
                HttpMethod = string.IsNullOrWhiteSpace(srcAuth.HttpMethod) ? "POST" : srcAuth.HttpMethod,
                ContentType = string.IsNullOrWhiteSpace(srcAuth.ContentType) ? "application/json" : srcAuth.ContentType,
                Headers = new Dictionary<string, string>(srcAuth.Headers, StringComparer.OrdinalIgnoreCase),
                BodyTemplate = srcAuth.BodyTemplate,
                TokenJsonPath = srcAuth.TokenJsonPath,
                ExtractFields = new Dictionary<string, string>(srcAuth.ExtractFields, StringComparer.OrdinalIgnoreCase),
                InjectLocation = srcAuth.InjectLocation,
                InjectName = string.IsNullOrWhiteSpace(srcAuth.InjectName) ? "Authorization" : srcAuth.InjectName,
                InjectValueTemplate = string.IsNullOrWhiteSpace(srcAuth.InjectValueTemplate) ? "Bearer ${auth.token}" : srcAuth.InjectValueTemplate,
                ExpiresInJsonPath = srcAuth.ExpiresInJsonPath,
                DefaultCacheSeconds = srcAuth.DefaultCacheSeconds
            }
        };

        var resolvedOptions = new DriverProfileOptions
        {
            CommandTimeoutSeconds = profile.Options.CommandTimeoutSeconds,
            ConnectTimeoutSeconds = profile.Options.ConnectTimeoutSeconds,
            BatchSizeOverride = profile.Options.BatchSizeOverride,
            UseSsl = profile.Options.UseSsl,
            TrustServerCertificate = profile.Options.TrustServerCertificate,
            TrustedForLocalInfile = profile.Options.TrustedForLocalInfile,
            ExtraSafeParameters = extraParams,
            Doris = new DorisDriverOptions
            {
                FeHttpPort = profile.Options.Doris.FeHttpPort,
                BeHttpPort = profile.Options.Doris.BeHttpPort,
                BeHostMap = beHostMap,
                TwoPhaseCommit = profile.Options.Doris.TwoPhaseCommit,
                StreamLoadTimeoutSeconds = profile.Options.Doris.StreamLoadTimeoutSeconds,
                MaxFilterRatio = profile.Options.Doris.MaxFilterRatio,
                ProbeConnectTimeoutMilliseconds = profile.Options.Doris.ProbeConnectTimeoutMilliseconds
            },
            HttpApi = resolvedHttpApi
        };

        var envVars = environment?.Variables is not null
            ? new Dictionary<string, string>(environment.Variables, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 批次大小与命令超时遵循“越贴近具体表任务优先级越高”的覆盖链：Task -> DataSource -> Environment -> 全局安全默认
        int effectiveBatchSize = taskBatchSize is > 0
            ? taskBatchSize.Value
            : profile.Options.BatchSizeOverride is > 0
                ? profile.Options.BatchSizeOverride.Value
                : environment?.DefaultBatchSize is > 0
                    ? environment.DefaultBatchSize
                    : SyncTableTask.DefaultBatchRowCount;

        int effectiveCommandTimeout = profile.Options.CommandTimeoutSeconds is > 0
            ? profile.Options.CommandTimeoutSeconds.Value
            : environment?.DefaultCommandTimeoutSeconds is > 0
                ? environment.DefaultCommandTimeoutSeconds
                : 120;

        // 仅在密文非空时调用解密器，解密后的明文仅保存在当前瞬态上下文的 [JsonIgnore] 属性中
        string decryptedPassword = string.IsNullOrEmpty(profile.EncryptedPassword)
            ? string.Empty
            : credentialProtector.Unprotect(profile.EncryptedPassword);

        return new ResolvedConnectionContext
        {
            DataSourceId = profile.Id,
            DataSourceName = profile.Name,
            Engine = profile.Engine,
            EnvironmentKey = environment?.Key ?? profile.EnvironmentKey ?? "Dev",
            Host = interpolator.Interpolate(profile.Host, environment) ?? string.Empty,
            Port = profile.EffectivePort,
            DatabaseName = interpolator.Interpolate(profile.DatabaseName, environment) ?? string.Empty,
            DefaultSchema = interpolator.Interpolate(profile.DefaultSchema, environment),
            Username = interpolator.Interpolate(profile.Username, environment) ?? string.Empty,
            DecryptedPassword = decryptedPassword,
            EnvironmentVariables = envVars,
            Options = resolvedOptions,
            EffectiveBatchSize = effectiveBatchSize,
            EffectiveCommandTimeoutSeconds = effectiveCommandTimeout,
            EffectiveConnectTimeoutSeconds = profile.Options.ConnectTimeoutSeconds > 0 ? profile.Options.ConnectTimeoutSeconds : 15,
            CorrelationRunId = correlationRunId
        };
    }

    /// <summary>返回不含任何明文密码的安全连接标识摘要，防止结构化日志意外打印凭据。</summary>
    public override string ToString() =>
        $"{DataSourceName} ({Engine}://{Username}@{Host}:{Port}/{DatabaseName})";
}
