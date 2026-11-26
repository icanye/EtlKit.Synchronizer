namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 命名运行环境配置（如 <c>Dev</c>、<c>Test</c>、<c>Prod</c>），
/// 用于集中管理 <c>${VAR}</c> 环境变量字典以及全局默认的批次大小、并行表数和命令超时阈值。
/// </summary>
public sealed class EnvironmentProfile
{
    /// <summary>环境配置的唯一主键标识。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>环境短唯一键（例如 <c>Dev</c>、<c>Test</c>、<c>Prod</c>，供数据源与同步作业引用）。</summary>
    public string Key { get; set; } = "Dev";

    /// <summary>环境的人类可读显示名称。</summary>
    public string Name { get; set; } = "Development";

    /// <summary>可选的环境用途说明。</summary>
    public string? Description { get; set; }

    /// <summary>
    /// 大小写不敏感的变量字典（<c>KEY -&gt; value</c>），用于解析数据源主机、库名、Schema、用户名及安全驱动参数中的 <c>${KEY}</c> 占位符。
    /// </summary>
    public Dictionary<string, string> Variables { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当同步任务与数据源均未显式覆盖时，单个 <see cref="RowBatch"/> 的默认行数（默认 <c>2000</c>）。</summary>
    public int DefaultBatchSize { get; set; } = 2000;

    /// <summary>同一执行阶段（Stage）内默认允许并发同步的最大表数。</summary>
    public int MaxParallelTables { get; set; } = 4;

    /// <summary>当数据源未覆盖时默认的 ADO.NET 命令执行超时秒数（默认 <c>120</c> 秒）。</summary>
    public int DefaultCommandTimeoutSeconds { get; set; } = 120;

    /// <summary>记录创建时间（UTC）。</summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>记录最后更新时间（UTC）。</summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
