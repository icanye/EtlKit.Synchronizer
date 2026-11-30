using System.Diagnostics;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;

namespace EtlKit.Synchronizer.Engine.Adapters.HttpApi;

/// <summary>
/// HTTP API 接口 Schema 采样探查结果（同时返回推断列结构、展平样本行与解析后的探查 URL，供前端即时预览映射效果）。
/// </summary>
public sealed class ApiSchemaProbeResult
{
    /// <summary>基于样本行推断出的跨库标准表结构。</summary>
    public TableSchema Schema { get; init; } = new();

    /// <summary>已完成深度节点提取与嵌套数组一维化展平的样本行预览列表。</summary>
    public IReadOnlyList<Dictionary<string, object?>> SampleRows { get; init; } = [];

    /// <summary>实际请求并完成占位符求值后的 URL 摘要（不含查询参数中的敏感认证值）。</summary>
    public string ResolvedUrl { get; init; } = string.Empty;

    /// <summary>本次探查第一页返回的原始记录条数。</summary>
    public int RawItemCount { get; init; }
}

/// <summary>
/// HTTP/REST API 源端元数据探查器（<see cref="DbEngine.HttpApi"/>）：
/// 负责基础地址与同步前认证连通性测试、接口第一页采样展平与 <see cref="TableSchema"/> 自动推断。
/// HTTP API 仅支持作为同步源端，不支持作为目标建表数据库。
/// </summary>
public sealed class HttpApiSchemaProvider : IDbDialectSchemaProvider
{
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _directHttpClient;
    private readonly HttpApiAuthClient _authClient;

    /// <summary>通过标准 <see cref="IHttpClientFactory"/> 初始化 HTTP API 探查器（DI 生产注册入口）。</summary>
    public HttpApiSchemaProvider(IHttpClientFactory httpClientFactory, HttpApiAuthClient authClient)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(authClient);
        _httpClientFactory = httpClientFactory;
        _authClient = authClient;
    }

    /// <summary>通过显式 <see cref="HttpClient"/> 初始化 HTTP API 探查器（供单元测试注入 Mock Handler）。</summary>
    internal HttpApiSchemaProvider(HttpClient httpClient, HttpApiAuthClient authClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(authClient);
        _directHttpClient = httpClient;
        _authClient = authClient;
    }

    /// <inheritdoc />
    public DbEngine Engine => DbEngine.HttpApi;

    /// <inheritdoc />
    public string QuoteIdentifier(string identifier) =>
        string.IsNullOrWhiteSpace(identifier)
            ? throw new ArgumentException("标识符不能为空。", nameof(identifier))
            : $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <inheritdoc />
    public string FormatTableName(string? schemaName, string tableName) =>
        string.IsNullOrWhiteSpace(schemaName) ? tableName : $"{schemaName}.{tableName}";

    /// <inheritdoc />
    public async Task<ConnectionTestResult> TestConnectionAsync(
        ResolvedConnectionContext connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Stopwatch sw = Stopwatch.StartNew();

        try
        {
            HttpApiDriverOptions apiOpts = connection.Options.HttpApi ?? new HttpApiDriverOptions();
            string baseUrl = HttpApiUrlGuard.ResolveBaseUrlString(
                apiOpts.BaseUrl, connection.Host, connection.Port, connection.Options.UseSsl);
            Uri validBase = HttpApiUrlGuard.ValidateAbsoluteUrl(baseUrl, "BaseUrl");

            // 若启用了同步前认证接口，直接实测认证接口并验证令牌提取是否成功
            ResolvedApiAuthContext authCtx = await _authClient
                .AcquireAuthAsync(connection, forceRefresh: true, ct)
                .ConfigureAwait(false);

            var capabilities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["BaseUrl"] = validBase.ToString(),
                ["AuthMode"] = apiOpts.PreSyncAuth.Mode.ToString(),
                ["AuthHeadersInjected"] = authCtx.Headers.Count.ToString(),
                ["AuthVariablesExtracted"] = authCtx.AuthVariables.Count.ToString()
            };

            // 若未配置同步前认证接口，则对 BaseUrl 发起一次轻量 HEAD/GET 探测网络可达性
            if (apiOpts.PreSyncAuth.Mode != HttpApiAuthMode.PreSyncEndpoint)
            {
                HttpClient client = _directHttpClient ?? _httpClientFactory!.CreateClient(HttpApiAuthClient.HttpClientName);
                using var req = new HttpRequestMessage(HttpMethod.Get, validBase);
                foreach (var (hKey, hVal) in authCtx.Headers)
                {
                    req.Headers.TryAddWithoutValidation(hKey, hVal);
                }

                int timeoutSec = Math.Clamp(apiOpts.RequestTimeoutSeconds > 0 ? apiOpts.RequestTimeoutSeconds : 15, 5, 60);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

                using HttpResponseMessage resp = await client
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                capabilities["HttpStatus"] = $"{(int)resp.StatusCode} {resp.ReasonPhrase}";
            }

            sw.Stop();
            return new ConnectionTestResult
            {
                IsSuccess = true,
                ServerVersion = $"HTTP API ({apiOpts.PreSyncAuth.Mode})",
                LatencyMs = sw.ElapsedMilliseconds,
                Capabilities = capabilities
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            return new ConnectionTestResult
            {
                IsSuccess = false,
                LatencyMs = sw.ElapsedMilliseconds,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// 请求 HTTP API 接口的第一页样本数据，执行深度节点提取与嵌套数组一维化展平，
    /// 推断出可供目标库自动建表与列映射使用的 <see cref="TableSchema"/> 及展平样本行预览。
    /// </summary>
    public async Task<ApiSchemaProbeResult> InspectApiSchemaAsync(
        ResolvedConnectionContext source,
        HttpApiSourceConfig apiConfig,
        string? virtualTableName = null,
        string? lastWatermarkValue = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(apiConfig);

        HttpApiDriverOptions apiOpts = source.Options.HttpApi ?? new HttpApiDriverOptions();
        HttpApiPaginationOptions paging = apiConfig.Pagination ?? new HttpApiPaginationOptions();

        ResolvedApiAuthContext authCtx = await _authClient
            .AcquireAuthAsync(source, forceRefresh: false, ct)
            .ConfigureAwait(false);

        int sampleSize = Math.Clamp(apiConfig.SchemaSampleSize > 0 ? apiConfig.SchemaSampleSize : 20, 1, 200);
        int probePageSize = paging.Mode == HttpApiPaginationMode.None
            ? sampleSize
            : Math.Min(Math.Max(1, paging.PageSize), sampleSize);

        using HttpRequestMessage request = HttpApiSourceReader.BuildPageRequest(
            source,
            apiOpts,
            apiConfig,
            authCtx,
            lastWatermarkValue,
            page: paging.StartPage,
            pageSize: probePageSize,
            offset: 0,
            cursor: null,
            nextUrlOverride: null,
            clock: null,
            out Uri resolvedUri);

        int timeoutSec = apiOpts.RequestTimeoutSeconds > 0 ? apiOpts.RequestTimeoutSeconds : 60;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        HttpClient client = _directHttpClient ?? _httpClientFactory!.CreateClient(HttpApiAuthClient.HttpClientName);
        using HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string excerpt = body.Length > 512 ? body[..512] : body;
            throw new HttpRequestException(
                $"探查 HTTP API Schema 失败（{(int)response.StatusCode} {response.ReasonPhrase}）：{excerpt}");
        }

        using JsonDocument jsonDoc = JsonDocument.Parse(body);
        List<Dictionary<string, object?>> allFlattened =
            JsonRecordFlattener.ExtractFlattenedRows(jsonDoc.RootElement, apiConfig, out int rawItemCount);

        List<Dictionary<string, object?>> sampled = allFlattened.Take(sampleSize).ToList();
        TableSchema schema = JsonRecordFlattener.InferTableSchema(
            sampled,
            apiConfig,
            string.IsNullOrWhiteSpace(virtualTableName) ? "api_source" : virtualTableName);

        if (schema.Columns.Count == 0)
        {
            throw new InvalidOperationException(
                $"从 HTTP API 响应节点 '{apiConfig.DataPath ?? "$"}' 未解析到任何可映射字段，请检查 DataPath、UnwindArrayPaths 或 FieldMappings 配置。");
        }

        return new ApiSchemaProbeResult
        {
            Schema = schema,
            SampleRows = sampled,
            ResolvedUrl = resolvedUri.GetLeftPart(UriPartial.Path),
            RawItemCount = rawItemCount
        };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetDatabasesAsync(ResolvedConnectionContext connection, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <inheritdoc />
    public Task<IReadOnlyList<TableSummary>> GetTablesAsync(
        ResolvedConnectionContext connection,
        string? schemaName = null,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TableSummary>>([]);

    /// <inheritdoc />
    public Task<TableSchema?> InspectTableSchemaAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        CancellationToken ct = default) =>
        throw new NotSupportedException("HTTP API 数据源不支持物理表元数据查询，请使用 HttpApi 源模式与 API Schema 探查接口。");

    /// <inheritdoc />
    public Task<TableSchema> InspectQuerySchemaAsync(
        ResolvedConnectionContext connection,
        string querySql,
        string? virtualTableName = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException("HTTP API 数据源不支持 SQL 查询探查，请使用 POST /api/datasources/{id}/api/schema。");

    /// <inheritdoc />
    public Task<long?> GetMaxAutoIncrementValueAsync(
        ResolvedConnectionContext connection,
        string? schemaName,
        string tableName,
        string autoIncrementColumn,
        CancellationToken ct = default) =>
        Task.FromResult<long?>(null);

    /// <inheritdoc />
    public Task<string> GenerateHomogeneousCreateTableDdlAsync(
        ResolvedConnectionContext sourceConnection,
        ResolvedConnectionContext targetConnection,
        TableSchema sourceSchema,
        string? targetSchemaName,
        string targetTableName,
        long? autoIncrementSeed = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException("HTTP API 数据源仅支持作为同步源端，不支持作为目标数据库建表。");

    /// <inheritdoc />
    public Task<string> GenerateHeterogeneousCreateTableDdlAsync(
        ResolvedConnectionContext targetConnection,
        TableSchema targetSchema,
        OracleEmptyStringPolicy oracleEmptyStringPolicy = OracleEmptyStringPolicy.RelaxColumnNullability,
        long? autoIncrementSeed = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException("HTTP API 数据源仅支持作为同步源端，不支持作为目标数据库建表。");

    /// <inheritdoc />
    public IReadOnlyList<SchemaDiffItem> GenerateAdditiveAlterDdl(
        TableSchema desiredTargetSchema,
        TableSchema existingTargetSchema) =>
        throw new NotSupportedException("HTTP API 数据源仅支持作为同步源端，不支持作为目标数据库执行 ALTER TABLE。");
}
