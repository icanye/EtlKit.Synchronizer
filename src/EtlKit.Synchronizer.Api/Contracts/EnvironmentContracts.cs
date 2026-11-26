namespace EtlKit.Synchronizer.Api.Contracts;

/// <summary>
/// 创建或更新运行环境参数配置的请求载荷。
/// </summary>
public sealed class UpsertEnvironmentRequest
{
    /// <summary>
    /// 环境唯一标识 Key（如 <c>Dev</c>、<c>Test</c>、<c>Prod</c>；在 <c>PUT /api/environments/{key}</c> 中可省略并以路由参数为准）。
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// 环境展示名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 环境用途说明。
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// 用于解析数据源 <c>${VAR_NAME}</c> 占位符的环境变量键值字典。
    /// </summary>
    public Dictionary<string, string> Variables { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 该环境下默认的单批次读取/写入行数（默认 2000）。
    /// </summary>
    public int DefaultBatchSize { get; init; } = 2000;

    /// <summary>
    /// 该环境下同一执行阶段默认最大并行同步表数（默认 4）。
    /// </summary>
    public int MaxParallelTables { get; init; } = 4;

    /// <summary>
    /// 该环境下默认的数据库命令执行超时秒数（默认 120 秒）。
    /// </summary>
    public int DefaultCommandTimeoutSeconds { get; init; } = 120;
}

/// <summary>
/// 运行环境参数配置的响应视图。
/// </summary>
public sealed class EnvironmentResponse
{
    /// <summary>
    /// 环境配置内部主键 ID。
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// 环境唯一标识 Key。
    /// </summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>
    /// 环境展示名称。
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 环境描述信息。
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// 环境变量键值集合。
    /// </summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// 默认单批次行数。
    /// </summary>
    public int DefaultBatchSize { get; init; }

    /// <summary>
    /// 默认阶段内最大并行同步表数。
    /// </summary>
    public int MaxParallelTables { get; init; }

    /// <summary>
    /// 默认命令超时秒数。
    /// </summary>
    public int DefaultCommandTimeoutSeconds { get; init; }

    /// <summary>
    /// 创建时间（UTC）。
    /// </summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>
    /// 最后更新时间（UTC）。
    /// </summary>
    public DateTime UpdatedAtUtc { get; init; }
}
