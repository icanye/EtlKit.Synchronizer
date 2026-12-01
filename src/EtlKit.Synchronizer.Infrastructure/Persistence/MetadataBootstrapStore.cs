using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 平台元数据库引导配置文件（<c>bootstrap.json</c>）原子读写存储。
/// 支持独立路径配置与测试隔离目录自动推导，并以临时文件 + <see cref="File.Move(string, string, bool)"/> 保障落盘原子性。
/// </summary>
public sealed class MetadataBootstrapStore
{
    /// <summary>
    /// 默认引导配置文件相对路径。
    /// </summary>
    public const string DefaultBootstrapFilePath = "App_Data/bootstrap.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _fileLock = new();

    /// <summary>
    /// 初始化 <see cref="MetadataBootstrapStore"/> 实例，并依据应用配置解析引导文件落盘路径。
    /// </summary>
    /// <param name="configuration">宿主应用配置。</param>
    public MetadataBootstrapStore(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        BootstrapFilePath = ResolveBootstrapFilePath(configuration);
    }

    /// <summary>
    /// 使用显式路径初始化 <see cref="MetadataBootstrapStore"/> 实例（供单元测试直接指定隔离路径）。
    /// </summary>
    /// <param name="bootstrapFilePath">引导配置文件路径；传 <see langword="null"/> 表示内存模式不落盘。</param>
    public MetadataBootstrapStore(string? bootstrapFilePath)
    {
        BootstrapFilePath = string.IsNullOrWhiteSpace(bootstrapFilePath) ? null : bootstrapFilePath.Trim();
    }

    /// <summary>
    /// 最终解析得到的 <c>bootstrap.json</c> 文件路径；若当前处于 SQLite <c>:memory:</c> 测试模式则为 <see langword="null"/>。
    /// </summary>
    public string? BootstrapFilePath { get; }

    /// <summary>
    /// 指示当前引导配置文件是否已持久化存在于磁盘。
    /// </summary>
    public bool HasPersistedBootstrapFile =>
        !string.IsNullOrWhiteSpace(BootstrapFilePath) && File.Exists(BootstrapFilePath);

    /// <summary>
    /// 从磁盘读取已持久化的元数据库引导配置；若文件不存在或处于内存模式则返回 <see langword="null"/>。
    /// </summary>
    /// <returns>解析后的 <see cref="MetadataDatabaseConfig"/>，不存在时返回 <see langword="null"/>。</returns>
    public MetadataDatabaseConfig? Load()
    {
        if (string.IsNullOrWhiteSpace(BootstrapFilePath))
        {
            return null;
        }

        lock (_fileLock)
        {
            if (!File.Exists(BootstrapFilePath))
            {
                return null;
            }

            string json = File.ReadAllText(BootstrapFilePath);
            return JsonSerializer.Deserialize<MetadataDatabaseConfig>(json, JsonOptions);
        }
    }

    /// <summary>
    /// 将元数据库引导配置原子落盘至 <see cref="BootstrapFilePath"/>（先写同目录 <c>.tmp</c> 文件再原子覆盖替换）。
    /// 若处于 SQLite <c>:memory:</c> 模式则静默跳过落盘。
    /// </summary>
    /// <param name="config">待持久化的加密元数据库配置（密码字段须已完成加密）。</param>
    public void Save(MetadataDatabaseConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(BootstrapFilePath))
        {
            return;
        }

        lock (_fileLock)
        {
            string fullPath = Path.GetFullPath(BootstrapFilePath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(config, JsonOptions);
            string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllText(tempPath, json);
                // 使用带 overwrite 的原子重命名替换，防止进程在写入半途异常退出导致 bootstrap.json 损坏。
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch
                    {
                        // 忽略残留临时文件清理失败
                    }
                }
            }
        }
    }

    /// <summary>
    /// 删除已持久化的 <c>bootstrap.json</c> 引导文件（保留 <c>App_Data/keys</c> 密钥环不变），
    /// 供 <c>--reset-bootstrap</c> 启动参数安全重置元数据库引导状态。
    /// </summary>
    /// <returns>若文件存在并已删除返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public bool Delete()
    {
        if (string.IsNullOrWhiteSpace(BootstrapFilePath))
        {
            return false;
        }

        lock (_fileLock)
        {
            if (!File.Exists(BootstrapFilePath))
            {
                return false;
            }

            File.Delete(BootstrapFilePath);
            return true;
        }
    }

    internal static string? ResolveBootstrapFilePath(IConfiguration configuration)
    {
        string? explicitPath = configuration["Synchronizer:BootstrapConfigPath"];
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return explicitPath.Trim();
        }

        string? sqliteConnectionString = configuration["Synchronizer:SqliteConnectionString"];
        if (!string.IsNullOrWhiteSpace(sqliteConnectionString))
        {
            // 并行集成测试隔离原因：当调用方通过 Synchronizer:SqliteConnectionString 指定临时 SQLite 文件时，
            // 将 bootstrap.json 自动放置在同目录（:memory: 则不落盘），保证各测试实例零串扰；
            // 默认配置 Data Source=App_Data/synchronizer.db 时同样自然收敛为 App_Data/bootstrap.json。
            var sqliteBuilder = new SqliteConnectionStringBuilder(sqliteConnectionString);
            if (sqliteBuilder.Mode == SqliteOpenMode.Memory ||
                string.IsNullOrWhiteSpace(sqliteBuilder.DataSource) ||
                string.Equals(sqliteBuilder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string? sqliteDirectory = Path.GetDirectoryName(sqliteBuilder.DataSource);
            return string.IsNullOrWhiteSpace(sqliteDirectory)
                ? "bootstrap.json"
                : Path.Combine(sqliteDirectory, "bootstrap.json");
        }

        return DefaultBootstrapFilePath;
    }
}
