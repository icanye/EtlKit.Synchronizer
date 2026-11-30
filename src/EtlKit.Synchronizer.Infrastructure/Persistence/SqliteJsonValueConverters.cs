using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// 提供 SQLite 6 表持久化所需的强类型 <c>System.Text.Json</c> 值转换器（<see cref="ValueConverter"/>）与快照比较器（<see cref="ValueComparer"/>）。
/// </summary>
internal static class SqliteJsonValueConverters
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 环境变量忽略大小写字典转换器。
    /// </summary>
    public static ValueConverter<Dictionary<string, string>, string> CaseInsensitiveDictionaryConverter { get; } =
        new(
            v => Serialize(v),
            v => ToCaseInsensitiveDictionary(v));

    /// <summary>
    /// 环境变量字典快照比较器，确保 EF Core 能准确追踪字典键值就地修改。
    /// </summary>
    public static ValueComparer<Dictionary<string, string>> CaseInsensitiveDictionaryComparer { get; } =
        new(
            (left, right) => JsonEquals(left, right),
            v => JsonHashCode(v),
            v => ToCaseInsensitiveDictionary(Serialize(v)));

    /// <summary>
    /// 驱动选项配置转换器，反序列化后自动恢复内部字典的大小写不敏感比较器。
    /// </summary>
    public static ValueConverter<DriverProfileOptions, string> DriverOptionsConverter { get; } =
        new(
            v => Serialize(v),
            v => DeserializeDriverOptions(v));

    /// <summary>
    /// 驱动选项配置快照比较器。
    /// </summary>
    public static ValueComparer<DriverProfileOptions> DriverOptionsComparer { get; } =
        new(
            (left, right) => JsonEquals(left, right),
            v => JsonHashCode(v),
            v => DeserializeDriverOptions(Serialize(v)));

    /// <summary>
    /// 字符串列表（如逻辑主键列名集合）JSON 转换器。
    /// </summary>
    public static ValueConverter<List<string>, string> StringListConverter { get; } =
        new(
            v => SerializeList(v),
            v => DeserializeList<string>(v));

    /// <summary>
    /// 字符串列表快照比较器。
    /// </summary>
    public static ValueComparer<List<string>> StringListComparer { get; } =
        new(
            (left, right) => JsonListEquals(left, right),
            v => JsonListHashCode(v),
            v => DeserializeList<string>(SerializeList(v)));

    /// <summary>
    /// 字段映射列表 JSON 转换器。
    /// </summary>
    public static ValueConverter<List<ColumnMapping>, string> ColumnMappingsConverter { get; } =
        new(
            v => SerializeList(v),
            v => DeserializeList<ColumnMapping>(v));

    /// <summary>
    /// 字段映射列表快照比较器。
    /// </summary>
    public static ValueComparer<List<ColumnMapping>> ColumnMappingsComparer { get; } =
        new(
            (left, right) => JsonListEquals(left, right),
            v => JsonListHashCode(v),
            v => DeserializeList<ColumnMapping>(SerializeList(v)));

    /// <summary>
    /// HTTP/REST API 同步任务源配置 JSON 转换器（可空）。
    /// </summary>
    public static ValueConverter<HttpApiSourceConfig?, string?> HttpApiSourceConfigConverter { get; } =
        new(
            v => v == null ? null : Serialize(v),
            v => DeserializeHttpApiSourceConfig(v));

    /// <summary>
    /// HTTP/REST API 同步任务源配置快照比较器。
    /// </summary>
    public static ValueComparer<HttpApiSourceConfig?> HttpApiSourceConfigComparer { get; } =
        new(
            (left, right) => string.Equals(left == null ? null : Serialize(left), right == null ? null : Serialize(right), StringComparison.Ordinal),
            v => v == null ? 0 : JsonHashCode(v),
            v => v == null ? null : DeserializeHttpApiSourceConfig(Serialize(v)));

    private static string Serialize<T>(T? value) =>
        value is null ? "{}" : JsonSerializer.Serialize(value, JsonOptions);

    // 列表序列化必须以 "[]" 兜底而非 "{}"，否则 EF Core 快照比较器在属性为 null 时反序列化 List<T> 会抛出 JsonException。
    private static string SerializeList<T>(List<T>? value) =>
        value is null ? "[]" : JsonSerializer.Serialize(value, JsonOptions);

    private static Dictionary<string, string> ToCaseInsensitiveDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
        return raw is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
    }

    private static DriverProfileOptions DeserializeDriverOptions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new DriverProfileOptions();
        }

        var parsed = JsonSerializer.Deserialize<DriverProfileOptions>(json, JsonOptions) ?? new DriverProfileOptions();

        // System.Text.Json 默认实例化 Ordinal 字典，此处显式重建 OrdinalIgnoreCase 比较器以保持连接参数名大小写无关语义。
        parsed.ExtraSafeParameters = parsed.ExtraSafeParameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.ExtraSafeParameters, StringComparer.OrdinalIgnoreCase);

        parsed.Doris ??= new DorisDriverOptions();
        parsed.Doris.BeHostMap = parsed.Doris.BeHostMap is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.Doris.BeHostMap, StringComparer.OrdinalIgnoreCase);

        parsed.HttpApi ??= new HttpApiDriverOptions();
        parsed.HttpApi.DefaultHeaders = parsed.HttpApi.DefaultHeaders is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.HttpApi.DefaultHeaders, StringComparer.OrdinalIgnoreCase);
        parsed.HttpApi.DefaultQueryParameters = parsed.HttpApi.DefaultQueryParameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.HttpApi.DefaultQueryParameters, StringComparer.OrdinalIgnoreCase);

        parsed.HttpApi.PreSyncAuth ??= new HttpApiAuthOptions();
        parsed.HttpApi.PreSyncAuth.Headers = parsed.HttpApi.PreSyncAuth.Headers is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.HttpApi.PreSyncAuth.Headers, StringComparer.OrdinalIgnoreCase);
        parsed.HttpApi.PreSyncAuth.ExtractFields = parsed.HttpApi.PreSyncAuth.ExtractFields is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.HttpApi.PreSyncAuth.ExtractFields, StringComparer.OrdinalIgnoreCase);

        return parsed;
    }


    private static HttpApiSourceConfig? DeserializeHttpApiSourceConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var parsed = JsonSerializer.Deserialize<HttpApiSourceConfig>(json, JsonOptions);
        if (parsed is null)
        {
            return null;
        }

        parsed.Headers = parsed.Headers is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.Headers, StringComparer.OrdinalIgnoreCase);
        parsed.QueryParameters = parsed.QueryParameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.QueryParameters, StringComparer.OrdinalIgnoreCase);
        parsed.Parameters = parsed.Parameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed.Parameters, StringComparer.OrdinalIgnoreCase);
        parsed.UnwindArrayPaths ??= [];
        parsed.FieldMappings ??= [];
        parsed.Pagination ??= new HttpApiPaginationOptions();
        return parsed;
    }

    private static List<T> DeserializeList<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || string.Equals(json.Trim(), "{}", StringComparison.Ordinal))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? [];
    }

    private static bool JsonEquals<T>(T? left, T? right) =>
        string.Equals(Serialize(left), Serialize(right), StringComparison.Ordinal);

    private static int JsonHashCode<T>(T? value) =>
        StringComparer.Ordinal.GetHashCode(Serialize(value));

    private static bool JsonListEquals<T>(List<T>? left, List<T>? right) =>
        string.Equals(SerializeList(left), SerializeList(right), StringComparison.Ordinal);

    private static int JsonListHashCode<T>(List<T>? value) =>
        StringComparer.Ordinal.GetHashCode(SerializeList(value));
}
