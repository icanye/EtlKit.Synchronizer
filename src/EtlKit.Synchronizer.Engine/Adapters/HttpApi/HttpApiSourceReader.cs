using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Expressions;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Adapters.HttpApi;

/// <summary>
/// HTTP/REST API 流式批次源读取器（<see cref="DbEngine.HttpApi"/>）：
/// 串联同步前认证接口、URL/Header/Body 参数化函数求值、5 种分页遍历、深度节点/嵌套数组一维化展平，
/// 以及双阈值（<c>BatchSize</c> + <c>32 MiB</c>）有界 <see cref="RowBatch"/> 流式产出。
/// </summary>
public sealed class HttpApiSourceReader : IDbSourceReader
{
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _directHttpClient;
    private readonly HttpApiAuthClient _authClient;
    private readonly ILogger<HttpApiSourceReader> _logger;

    /// <summary>通过标准 <see cref="IHttpClientFactory"/> 初始化 HTTP API 读取器（DI 生产注册入口）。</summary>
    public HttpApiSourceReader(
        IHttpClientFactory httpClientFactory,
        HttpApiAuthClient authClient,
        ILogger<HttpApiSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(authClient);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClientFactory = httpClientFactory;
        _authClient = authClient;
        _logger = logger;
    }

    /// <summary>通过显式 <see cref="HttpClient"/> 初始化 HTTP API 读取器（供单元测试注入 Mock Handler）。</summary>
    internal HttpApiSourceReader(
        HttpClient httpClient,
        HttpApiAuthClient authClient,
        ILogger<HttpApiSourceReader> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(authClient);
        ArgumentNullException.ThrowIfNull(logger);

        _directHttpClient = httpClient;
        _authClient = authClient;
        _logger = logger;
    }

    /// <inheritdoc />
    public DbEngine Engine => DbEngine.HttpApi;

    /// <inheritdoc />
    public async IAsyncEnumerable<RowBatch> ReadBatchesAsync(
        ResolvedConnectionContext source,
        SyncTableTask task,
        TableSchema sourceSchema,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(sourceSchema);

        HttpApiSourceConfig apiConfig = task.SourceApiConfig
            ?? throw new InvalidOperationException($"任务 '{task.TargetTable}' 为 HttpApi 模式，但缺少 SourceApiConfig 配置。");

        HttpApiDriverOptions apiOpts = source.Options.HttpApi ?? new HttpApiDriverOptions();
        HttpApiPaginationOptions paging = apiConfig.Pagination ?? new HttpApiPaginationOptions();

        // 1. 同步前执行认证接口（或静态认证装配），获取自动填充的认证头、查询参数与 ${auth.*} 变量
        ResolvedApiAuthContext authCtx = await _authClient
            .AcquireAuthAsync(source, forceRefresh: false, ct)
            .ConfigureAwait(false);

        int batchSize = task.BatchSize > 0 ? task.BatchSize : source.EffectiveBatchSize;
        long maxBatchBytes = task.MaxBatchBytes > 0 ? task.MaxBatchBytes : SyncTableTask.DefaultMaxBatchBytes;
        int maxPages = paging.Mode == HttpApiPaginationMode.None ? 1 : Math.Clamp(paging.MaxPages, 1, 100_000);
        int pageSize = Math.Max(1, paging.PageSize);
        int currentPage = paging.StartPage;
        long currentOffset = 0;
        string? currentCursor = null;
        string? nextUrlOverride = null;
        long totalRawItemsRead = 0;

        var buffer = new List<object?[]>(Math.Min(batchSize, 2048));
        long bufferBytes = 0;
        long batchSeq = 0;

        HttpClient client = _directHttpClient ?? _httpClientFactory!.CreateClient(HttpApiAuthClient.HttpClientName);

        for (int pageAttempt = 1; pageAttempt <= maxPages; pageAttempt++)
        {
            ct.ThrowIfCancellationRequested();

            using HttpRequestMessage request = BuildPageRequest(
                source,
                apiOpts,
                apiConfig,
                authCtx,
                task.LastWatermarkValue,
                currentPage,
                pageSize,
                currentOffset,
                currentCursor,
                nextUrlOverride,
                clock: null,
                out Uri resolvedUri);

            int timeoutSec = apiOpts.RequestTimeoutSeconds > 0 ? apiOpts.RequestTimeoutSeconds : 60;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);

            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string excerpt = body.Length > 512 ? body[..512] : body;
                throw new HttpRequestException(
                    $"HTTP API 拉取第 {pageAttempt} 页失败（{(int)response.StatusCode} {response.ReasonPhrase}，URL: {resolvedUri.GetLeftPart(UriPartial.Path)}）：{excerpt}");
            }

            using JsonDocument jsonDoc = JsonDocument.Parse(body);
            List<Dictionary<string, object?>> flattenedRows =
                JsonRecordFlattener.ExtractFlattenedRows(jsonDoc.RootElement, apiConfig, out int rawItemCount);

            totalRawItemsRead += rawItemCount;

            foreach (Dictionary<string, object?> flatRow in flattenedRows)
            {
                object?[] rowValues = JsonRecordFlattener.ProjectRowValues(
                    flatRow, sourceSchema.Columns, out long rowBytes);
                buffer.Add(rowValues);
                bufferBytes += rowBytes;

                if (buffer.Count >= batchSize || bufferBytes >= maxBatchBytes)
                {
                    batchSeq++;
                    yield return new RowBatch(sourceSchema.Columns, buffer, batchSeq, bufferBytes);
                    buffer = new List<object?[]>(Math.Min(batchSize, 2048));
                    bufferBytes = 0;
                }
            }

            if (ShouldStopPagination(
                jsonDoc.RootElement,
                paging,
                pageAttempt,
                currentPage,
                pageSize,
                rawItemCount,
                totalRawItemsRead,
                currentCursor,
                out string? nextCursor,
                out string? nextUrl))
            {
                break;
            }

            // 推进下一页游标/页码/偏移量状态
            currentPage++;
            currentOffset += pageSize;
            currentCursor = nextCursor;
            nextUrlOverride = nextUrl;

            if (paging.RequestIntervalMs > 0)
            {
                await Task.Delay(Math.Min(paging.RequestIntervalMs, 60_000), ct).ConfigureAwait(false);
            }
        }

        if (buffer.Count > 0)
        {
            batchSeq++;
            yield return new RowBatch(sourceSchema.Columns, buffer, batchSeq, bufferBytes);
        }

        _logger.LogInformation(
            "HTTP API 源读取完成 [{DataSource} -> {TargetTable}]: 原始记录 {RawItems} 条，产出批次 {Batches}",
            source.DataSourceName,
            task.TargetTable,
            totalRawItemsRead,
            batchSeq);
    }

    /// <summary>
    /// 构造单页 HTTP 业务数据请求：按“认证头 -&gt; 数据源默认 Header -&gt; 任务自定义 Header”顺序合并请求头，
    /// 并通过 <see cref="ApiExpressionEvaluator"/> 统一解析命名参数、URL/Query/Header/Body 占位符与内置函数。
    /// </summary>
    internal static HttpRequestMessage BuildPageRequest(
        ResolvedConnectionContext source,
        HttpApiDriverOptions apiOpts,
        HttpApiSourceConfig apiConfig,
        ResolvedApiAuthContext authCtx,
        string? lastWatermarkValue,
        int page,
        int pageSize,
        long offset,
        string? cursor,
        string? nextUrlOverride,
        DateTimeOffset? clock,
        out Uri resolvedUri)
    {
        DateTimeOffset now = clock ?? DateTimeOffset.Now;
        HttpApiPaginationOptions paging = apiConfig.Pagination ?? new HttpApiPaginationOptions();

        // 1. 组装基础上下文变量（环境变量 + 认证提取变量 + 分页运行变量 + 水位线）
        var baseVars = new Dictionary<string, string>(source.EnvironmentVariables, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in authCtx.AuthVariables)
        {
            baseVars[k] = v;
        }

        baseVars["page"] = page.ToString(CultureInfo.InvariantCulture);
        baseVars["pageSize"] = pageSize.ToString(CultureInfo.InvariantCulture);
        baseVars["offset"] = offset.ToString(CultureInfo.InvariantCulture);
        baseVars["limit"] = pageSize.ToString(CultureInfo.InvariantCulture);
        baseVars["cursor"] = cursor ?? string.Empty;
        baseVars["watermark"] = lastWatermarkValue ?? string.Empty;

        // 2. 先求值用户配置的 Parameters（允许纯文本或 JS/TS 函数如 DateNow() / DateUTCNow()）
        Dictionary<string, string> allVars = ApiExpressionEvaluator.ResolveParameters(apiConfig.Parameters, baseVars, now);

        // 3. 解析请求目标 URL（NextUrl 分页模式下直接跟随响应提供的下一页链接）
        string baseUrl = HttpApiUrlGuard.ResolveBaseUrlString(
            apiOpts.BaseUrl, source.Host, source.Port, source.Options.UseSsl);
        string rawEndpoint = !string.IsNullOrWhiteSpace(nextUrlOverride)
            ? nextUrlOverride
            : ApiExpressionEvaluator.EvaluateTemplate(apiConfig.EndpointPath, allVars, now);

        Uri baseRequestUri = HttpApiUrlGuard.CombineAndValidate(baseUrl, rawEndpoint);

        // 4. 合并查询参数（认证查询参数 < 数据源默认查询参数 < 任务级查询参数 < 自动分页查询参数）
        var queryParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in authCtx.QueryParameters)
        {
            queryParams[k] = v;
        }

        // 仅在非 NextUrl 跟随模式下附加配置查询参数与自动分页参数，防止覆盖 NextUrl 已自带的完整查询串
        if (string.IsNullOrWhiteSpace(nextUrlOverride))
        {
            foreach (var (k, v) in apiOpts.DefaultQueryParameters)
            {
                queryParams[k] = ApiExpressionEvaluator.EvaluateValueOrTemplate(v, allVars, now);
            }

            foreach (var (k, v) in apiConfig.QueryParameters)
            {
                queryParams[k] = ApiExpressionEvaluator.EvaluateValueOrTemplate(v, allVars, now);
            }

            AppendAutoPaginationQueryParams(apiConfig, paging, queryParams, page, pageSize, offset, cursor);
        }

        resolvedUri = AppendQueryParameters(baseRequestUri, queryParams);

        // 5. 构造 HttpRequestMessage 与合并请求头（默认认证头 -> 数据源默认 Header -> 任务级自定义 Header）
        string method = HttpApiUrlGuard.ValidateHttpMethod(apiConfig.HttpMethod);
        var request = new HttpRequestMessage(new HttpMethod(method), resolvedUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var mergedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in authCtx.Headers)
        {
            mergedHeaders[k] = v;
        }

        foreach (var (k, v) in apiOpts.DefaultHeaders)
        {
            mergedHeaders[k] = ApiExpressionEvaluator.EvaluateValueOrTemplate(v, allVars, now);
        }

        foreach (var (k, v) in apiConfig.Headers)
        {
            mergedHeaders[k] = ApiExpressionEvaluator.EvaluateValueOrTemplate(v, allVars, now);
        }

        foreach (var (hKey, hVal) in mergedHeaders)
        {
            HttpApiUrlGuard.ValidateHeader(hKey, hVal);
            request.Headers.TryAddWithoutValidation(hKey, hVal);
        }

        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(apiConfig.BodyTemplate))
        {
            string body = ApiExpressionEvaluator.EvaluateTemplate(apiConfig.BodyTemplate, allVars, now);
            string mediaType = string.IsNullOrWhiteSpace(apiConfig.ContentType) ? "application/json" : apiConfig.ContentType.Trim();
            request.Content = new StringContent(body, Encoding.UTF8, mediaType);
        }

        return request;
    }

    private static void AppendAutoPaginationQueryParams(
        HttpApiSourceConfig apiConfig,
        HttpApiPaginationOptions paging,
        Dictionary<string, string> queryParams,
        int page,
        int pageSize,
        long offset,
        string? cursor)
    {
        bool ExplicitInTemplate(string varName) =>
            ApiExpressionEvaluator.ContainsPlaceholder(apiConfig.EndpointPath, varName) ||
            ApiExpressionEvaluator.ContainsPlaceholder(apiConfig.BodyTemplate, varName) ||
            apiConfig.QueryParameters.Values.Any(v => ApiExpressionEvaluator.ContainsPlaceholder(v, varName));

        switch (paging.Mode)
        {
            case HttpApiPaginationMode.PageNumber:
                if (!ExplicitInTemplate("page") && !string.IsNullOrWhiteSpace(paging.PageParamName))
                {
                    queryParams[paging.PageParamName.Trim()] = page.ToString(CultureInfo.InvariantCulture);
                }

                if (!ExplicitInTemplate("pageSize") && !string.IsNullOrWhiteSpace(paging.PageSizeParamName))
                {
                    queryParams[paging.PageSizeParamName.Trim()] = pageSize.ToString(CultureInfo.InvariantCulture);
                }

                break;

            case HttpApiPaginationMode.OffsetLimit:
                if (!ExplicitInTemplate("offset") && !string.IsNullOrWhiteSpace(paging.OffsetParamName))
                {
                    queryParams[paging.OffsetParamName.Trim()] = offset.ToString(CultureInfo.InvariantCulture);
                }

                if (!ExplicitInTemplate("limit") && !ExplicitInTemplate("pageSize") &&
                    !string.IsNullOrWhiteSpace(paging.LimitParamName))
                {
                    queryParams[paging.LimitParamName.Trim()] = pageSize.ToString(CultureInfo.InvariantCulture);
                }

                break;

            case HttpApiPaginationMode.Cursor:
                if (!string.IsNullOrEmpty(cursor) &&
                    !ExplicitInTemplate("cursor") &&
                    !string.IsNullOrWhiteSpace(paging.CursorParamName))
                {
                    queryParams[paging.CursorParamName.Trim()] = cursor;
                }

                if (!ExplicitInTemplate("pageSize") && !string.IsNullOrWhiteSpace(paging.PageSizeParamName))
                {
                    queryParams[paging.PageSizeParamName.Trim()] = pageSize.ToString(CultureInfo.InvariantCulture);
                }

                break;
        }
    }

    private static bool ShouldStopPagination(
        JsonElement responseRoot,
        HttpApiPaginationOptions paging,
        int pageAttempt,
        int currentPage,
        int pageSize,
        int rawItemCount,
        long totalRawItemsRead,
        string? previousCursor,
        out string? nextCursor,
        out string? nextUrl)
    {
        nextCursor = null;
        nextUrl = null;

        if (paging.Mode == HttpApiPaginationMode.None)
        {
            return true;
        }

        if (paging.StopWhenEmpty && rawItemCount == 0)
        {
            return true;
        }

        // 显式 hasMore 标志优先判定
        if (!string.IsNullOrWhiteSpace(paging.HasMoreJsonPath))
        {
            string? hasMoreRaw = JsonRecordFlattener.ExtractScalarString(responseRoot, paging.HasMoreJsonPath);
            if (bool.TryParse(hasMoreRaw, out bool hasMore) && !hasMore)
            {
                return true;
            }
        }

        // 显式总页数判定
        if (!string.IsNullOrWhiteSpace(paging.TotalPagesJsonPath))
        {
            string? totalPagesRaw = JsonRecordFlattener.ExtractScalarString(responseRoot, paging.TotalPagesJsonPath);
            if (int.TryParse(totalPagesRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int totalPages))
            {
                int logicalPageNum = paging.StartPage == 0 ? currentPage + 1 : currentPage;
                if (logicalPageNum >= totalPages)
                {
                    return true;
                }
            }
        }

        // 显式总记录数判定
        if (!string.IsNullOrWhiteSpace(paging.TotalCountJsonPath))
        {
            string? totalCountRaw = JsonRecordFlattener.ExtractScalarString(responseRoot, paging.TotalCountJsonPath);
            if (long.TryParse(totalCountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long totalCount) &&
                totalRawItemsRead >= totalCount)
            {
                return true;
            }
        }

        switch (paging.Mode)
        {
            case HttpApiPaginationMode.Cursor:
                nextCursor = JsonRecordFlattener.ExtractScalarString(responseRoot, paging.NextCursorJsonPath);
                // 游标为空或与上一页完全相同则立即终止，防止服务端返回重复游标引发死循环
                return string.IsNullOrWhiteSpace(nextCursor) ||
                       string.Equals(nextCursor, previousCursor, StringComparison.Ordinal);

            case HttpApiPaginationMode.NextUrl:
                nextUrl = JsonRecordFlattener.ExtractScalarString(responseRoot, paging.NextUrlJsonPath);
                return string.IsNullOrWhiteSpace(nextUrl);

            case HttpApiPaginationMode.PageNumber:
            case HttpApiPaginationMode.OffsetLimit:
                if (paging.StopWhenLessThanPageSize && rawItemCount < pageSize)
                {
                    return true;
                }

                return pageAttempt >= paging.MaxPages;

            default:
                return true;
        }
    }

    private static Uri AppendQueryParameters(Uri baseUri, Dictionary<string, string> extraParams)
    {
        if (extraParams.Count == 0)
        {
            return baseUri;
        }

        var builder = new UriBuilder(baseUri);
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(builder.Query))
        {
            sb.Append(builder.Query.TrimStart('?'));
        }

        foreach (var (key, value) in extraParams)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('&');
            }

            sb.Append(Uri.EscapeDataString(key.Trim()));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(value ?? string.Empty));
        }

        builder.Query = sb.ToString();
        return builder.Uri;
    }
}
