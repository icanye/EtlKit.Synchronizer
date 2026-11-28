using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Adapters.Doris;

/// <summary>
/// Apache Doris HTTP <c>Stream Load</c> 自适应高吞吐客户端。
/// 完整处理 <c>FE :8030 -&gt; 307 BE :8040</c> 跨主机重挂 <c>Authorization</c> 头、
/// <see cref="ReadOnlyMemoryContent"/> 零拷贝防流关闭重发、SSRF 重定向安全校验、
/// Docker/NAT 内网 BE <c>1.5s</c> 快速探测回退 <c>feHost:bePort</c>、确定性 <c>label</c> 幂等判据以及 HTTP <c>200</c> 假阳性深度解析。
/// </summary>
public sealed class DorisStreamLoadClient
{
    /// <summary>DI 注册的命名 <see cref="HttpClient"/> 名称（强制关闭自动重定向）。</summary>
    public const string HttpClientName = "DorisStreamLoad";

    private static readonly TimeSpan RouteCacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxRouteCacheEntries = 1024;
    private const int MaxErrorExcerptBytes = 8192; // 最多抓取 ErrorURL 前 8 KB 诊断明细

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly Func<HttpClient> _httpClientProvider;
    private readonly ILogger<DorisStreamLoadClient> _logger;
    private readonly Func<string, int, int, CancellationToken, Task<bool>>? _tcpProbeAsync;
    private readonly ConcurrentDictionary<Guid, CachedBeRoute> _routeCache = new();

    /// <summary>
    /// 通过 <see cref="IHttpClientFactory"/> 初始化 <see cref="DorisStreamLoadClient"/>（生产环境 DI 默认构造函数）。
    /// </summary>
    /// <param name="httpClientFactory">HTTP 客户端工厂。</param>
    /// <param name="logger">日志记录器。</param>
    [ActivatorUtilitiesConstructor]
    public DorisStreamLoadClient(
        IHttpClientFactory httpClientFactory,
        ILogger<DorisStreamLoadClient> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClientProvider = () => httpClientFactory.CreateClient(HttpClientName);
        _logger = logger;
        // 生产环境将 BE 端口连通性 TCP 探测与大载荷 600s Stream Load PUT 解耦，避免大微批超时误判为 BE 不可达
        _tcpProbeAsync = ProbeTcpEndpointAsync;
    }

    /// <summary>
    /// 通过显式 <see cref="HttpClient"/> 初始化 <see cref="DorisStreamLoadClient"/>（便于单元测试直接注入自定义 <see cref="HttpMessageHandler"/>）。
    /// </summary>
    /// <param name="httpClient">已配置 <c>AllowAutoRedirect = false</c> 的 HTTP 客户端实例。</param>
    /// <param name="logger">日志记录器。</param>
    public DorisStreamLoadClient(
        HttpClient httpClient,
        ILogger<DorisStreamLoadClient> logger)
        : this(httpClient, logger, tcpProbeAsync: null)
    {
    }

    /// <summary>
    /// 供单元测试同时注入自定义 <see cref="HttpClient"/> 与模拟 TCP 端口探测器的内部构造函数。
    /// </summary>
    internal DorisStreamLoadClient(
        HttpClient httpClient,
        ILogger<DorisStreamLoadClient> logger,
        Func<string, int, int, CancellationToken, Task<bool>>? tcpProbeAsync)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClientProvider = () => httpClient;
        _logger = logger;
        _tcpProbeAsync = tcpProbeAsync;
    }

    /// <summary>
    /// 构造确定性幂等 Stream Load <c>label</c>（格式：<c>etlkit_{taskId:N}_{runId:N}_{batchSequence}</c>）。
    /// 在网络抖动或 Docker BE 回退重试时复用同一 <c>label</c>，防止数据重复导入。
    /// </summary>
    /// <param name="taskId">同步表任务 ID（或作业级唯一标识）。</param>
    /// <param name="runId">当前同步运行批次 ID。</param>
    /// <param name="batchSequence">1 起始的单调递增批次序号。</param>
    /// <returns>符合 Doris 标识符规范的确定性标签字符串。</returns>
    public static string BuildDeterministicLabel(Guid taskId, Guid runId, long batchSequence) =>
        $"etlkit_{taskId:N}_{runId:N}_{batchSequence}";

    /// <summary>
    /// 使用 <see cref="Utf8JsonWriter"/> 将 <see cref="RowBatch"/> 高效序列化为按行分隔的 NDJSON UTF-8 内存块。
    /// 返回 <see cref="ReadOnlyMemory{T}"/> 以便跨 <c>307</c> 跳转与重试零拷贝复用，杜绝 <see cref="StreamContent"/> 释放底层流引发 <see cref="ObjectDisposedException"/>。
    /// </summary>
    /// <param name="batch">待序列化的行批次。</param>
    /// <returns>NDJSON UTF-8 字节内存块。</returns>
    public static ReadOnlyMemory<byte> SerializeBatchToNdjson(RowBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        int initialCapacity = (int)Math.Clamp(batch.EstimatedBytes, 256L, 4L * 1024 * 1024);
        var buffer = new ArrayBufferWriter<byte>(initialCapacity);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });

        var columns = batch.Columns;
        int colCount = columns.Count;
        var encodedNames = new JsonEncodedText[colCount];
        for (int i = 0; i < colCount; i++)
        {
            encodedNames[i] = JsonEncodedText.Encode(columns[i].Name);
        }

        for (int r = 0; r < batch.RowCount; r++)
        {
            if (r > 0)
            {
                var nlSpan = buffer.GetSpan(1);
                nlSpan[0] = (byte)'\n';
                buffer.Advance(1);
                writer.Reset(buffer);
            }

            writer.WriteStartObject();
            object?[] row = batch.Rows[r];
            for (int c = 0; c < colCount; c++)
            {
                writer.WritePropertyName(encodedNames[c]);
                WriteJsonFieldValue(writer, row[c]);
            }
            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 校验 Doris FE 返回的 <c>307 Temporary Redirect</c> 目标地址安全性（拦截非 HTTP 协议、云元数据 SSRF 与越权端口），
    /// 并按 <c>BeHostMap</c> 或 <paramref name="forceRewriteToFeHost"/> 规则改写 BE 目标地址。
    /// </summary>
    /// <param name="redirectLocation">FE 响应头返回的 <c>Location</c> 地址。</param>
    /// <param name="target">目标 Doris 连接上下文。</param>
    /// <param name="forceRewriteToFeHost">是否强制将不可达的容器内网 BE 主机名改写为 <c>feHost</c>。</param>
    /// <returns>通过安全校验的最终 BE 请求 <see cref="Uri"/>。</returns>
    public static Uri ValidateAndResolveRedirectUri(
        Uri redirectLocation,
        ResolvedConnectionContext target,
        bool forceRewriteToFeHost = false)
    {
        ArgumentNullException.ThrowIfNull(redirectLocation);
        ArgumentNullException.ThrowIfNull(target);

        if (!redirectLocation.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !redirectLocation.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Doris 307 重定向协议 '{redirectLocation.Scheme}' 非法，仅允许 http/https。");
        }

        var dorisOpts = target.Options.Doris;
        int defaultBePort = dorisOpts.BeHttpPort > 0 ? dorisOpts.BeHttpPort : 8040;
        int defaultFePort = dorisOpts.FeHttpPort > 0 ? dorisOpts.FeHttpPort : 8030;

        string resolvedHost = redirectLocation.Host;
        // 仅当重定向 URL 未显式声明端口且为默认端口时回退 BeHttpPort；若显式指定 :80 / :443 则严格保留
        bool redirectHasExplicitPort = HasExplicitPortInUriText(redirectLocation.OriginalString);
        int resolvedPort = redirectLocation.IsDefaultPort && !redirectHasExplicitPort
            ? defaultBePort
            : redirectLocation.Port;
        bool portExplicitlyMapped = false;

        if (dorisOpts.BeHostMap.TryGetValue(redirectLocation.Host, out string? mappedEndpoint) &&
            !string.IsNullOrWhiteSpace(mappedEndpoint))
        {
            ParseHostPortMapping(mappedEndpoint, resolvedPort, out resolvedHost, out resolvedPort, out portExplicitlyMapped);
        }
        else if (forceRewriteToFeHost)
        {
            resolvedHost = target.Host;
            if (resolvedPort <= 0)
            {
                resolvedPort = defaultBePort;
            }
        }

        EnsureSafeRedirectTarget(resolvedHost, resolvedPort, target.Host, defaultBePort, defaultFePort, portExplicitlyMapped);

        var uriBuilder = new UriBuilder(redirectLocation)
        {
            Host = resolvedHost,
            Port = resolvedPort
        };
        return uriBuilder.Uri;
    }

    /// <summary>
    /// 提交处于 <c>PRECOMMITTED</c> 状态的 Doris 两阶段提交（2PC）Stream Load 事务。
    /// 向 FE 发送 <c>PUT /api/{db}/{table}/_stream_load_2pc</c>（携带 <c>txn_id</c>、<c>txn_operation: commit</c> 与 Basic Auth），
    /// 并对可能出现的 <c>307</c> 重定向复用相同的 SSRF 安全校验。
    /// </summary>
    /// <param name="target">目标 Doris 连接上下文。</param>
    /// <param name="databaseName">目标数据库名。</param>
    /// <param name="tableName">目标表名（或影子表名）。</param>
    /// <param name="txnId">预提交阶段返回的 Doris 事务 ID。</param>
    /// <param name="ct">取消令牌。</param>
    public Task CommitTransactionAsync(
        ResolvedConnectionContext target,
        string databaseName,
        string tableName,
        long txnId,
        CancellationToken ct = default) =>
        SendTwoPhaseCommitOperationAsync(target, databaseName, tableName, txnId, operation: "commit", ct);

    /// <summary>
    /// 中止处于 <c>PRECOMMITTED</c> 状态的 Doris 两阶段提交（2PC）Stream Load 事务，释放服务端预提交资源。
    /// </summary>
    /// <param name="target">目标 Doris 连接上下文。</param>
    /// <param name="databaseName">目标数据库名。</param>
    /// <param name="tableName">目标表名（或影子表名）。</param>
    /// <param name="txnId">预提交阶段返回的 Doris 事务 ID。</param>
    /// <param name="ct">取消令牌。</param>
    public Task AbortTransactionAsync(
        ResolvedConnectionContext target,
        string databaseName,
        string tableName,
        long txnId,
        CancellationToken ct = default) =>
        SendTwoPhaseCommitOperationAsync(target, databaseName, tableName, txnId, operation: "abort", ct);

    private async Task SendTwoPhaseCommitOperationAsync(
        ResolvedConnectionContext target,
        string databaseName,
        string tableName,
        long txnId,
        string operation,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(txnId, 0L);

        var dorisOpts = target.Options.Doris;
        string scheme = target.Options.UseSsl ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        int fePort = dorisOpts.FeHttpPort > 0 ? dorisOpts.FeHttpPort : 8030;
        var fe2pcUri = new Uri(
            $"{scheme}://{FormatHostForUri(target.Host)}:{fePort}/api/{Uri.EscapeDataString(databaseName)}/{Uri.EscapeDataString(tableName)}/_stream_load_2pc");

        int timeoutSec = dorisOpts.StreamLoadTimeoutSeconds > 0 ? dorisOpts.StreamLoadTimeoutSeconds : 600;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        HttpClient client = _httpClientProvider();
        using var feReq = CreateTwoPhaseCommitRequest(fe2pcUri, target, txnId, operation);
        using var feResp = await client.SendAsync(feReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

        HttpResponseMessage finalResponse = feResp;
        HttpResponseMessage? redirectedResponse = null;

        try
        {
            if (IsRedirectStatus(feResp.StatusCode))
            {
                Uri rawLocation = feResp.Headers.Location
                    ?? throw new InvalidOperationException($"Doris 2PC ({operation}) 重定向响应缺失 Location 头（txn_id={txnId}）。");
                Uri absoluteLocation = rawLocation.IsAbsoluteUri ? rawLocation : new Uri(fe2pcUri, rawLocation);
                bool forceRewrite = IsLoopbackHost(absoluteLocation.Host) && !IsLoopbackHost(target.Host);
                Uri safeRedirectUri = ValidateAndResolveRedirectUri(absoluteLocation, target, forceRewriteToFeHost: forceRewrite);

                try
                {
                    using var redirectReq = CreateTwoPhaseCommitRequest(safeRedirectUri, target, txnId, operation);
                    redirectedResponse = await client.SendAsync(redirectReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!forceRewrite && !dorisOpts.BeHostMap.ContainsKey(absoluteLocation.Host) && IsBeConnectFailure(ex, timeoutCts.Token))
                {
                    Uri fallbackUri = ValidateAndResolveRedirectUri(absoluteLocation, target, forceRewriteToFeHost: true);
                    using var fallbackReq = CreateTwoPhaseCommitRequest(fallbackUri, target, txnId, operation);
                    redirectedResponse = await client.SendAsync(fallbackReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                }

                finalResponse = redirectedResponse;
            }

            string rawBody = await finalResponse.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            string opLabel = $"2pc_{operation}_{txnId}";
            if (!finalResponse.IsSuccessStatusCode)
            {
                string excerpt = SanitizeText(TruncateText(rawBody, 1024), target.DecryptedPassword);
                throw new DorisStreamLoadException(
                    $"Doris 2PC {operation} 失败（HTTP {(int)finalResponse.StatusCode}, txn_id={txnId}）：{excerpt}",
                    status: $"HTTP_{(int)finalResponse.StatusCode}",
                    label: opLabel,
                    errorUrl: null,
                    diagnosticExcerpt: excerpt);
            }

            DorisTwoPhaseCommitWireResponse? wire;
            try
            {
                wire = JsonSerializer.Deserialize<DorisTwoPhaseCommitWireResponse>(rawBody, ResponseJsonOptions);
            }
            catch (JsonException jsonEx)
            {
                string excerpt = SanitizeText(TruncateText(rawBody, 1024), target.DecryptedPassword);
                throw new DorisStreamLoadException(
                    $"Doris 2PC {operation} 返回了非 JSON 响应（txn_id={txnId}）：{excerpt}",
                    status: "InvalidJson",
                    label: opLabel,
                    errorUrl: null,
                    diagnosticExcerpt: excerpt,
                    innerException: jsonEx);
            }

            if (wire is null || !string.Equals(wire.Status, "Success", StringComparison.OrdinalIgnoreCase))
            {
                string detail = SanitizeText(wire?.Msg ?? wire?.Message ?? TruncateText(rawBody, 1024), target.DecryptedPassword);
                throw new DorisStreamLoadException(
                    $"Doris 2PC {operation} 失败（Status='{wire?.Status ?? "Missing"}', txn_id={txnId}）：{detail}",
                    status: wire?.Status ?? "MissingStatus",
                    label: opLabel,
                    errorUrl: null,
                    diagnosticExcerpt: detail);
            }
        }
        finally
        {
            redirectedResponse?.Dispose();
        }
    }

    private static HttpRequestMessage CreateTwoPhaseCommitRequest(
        Uri endpointUri,
        ResolvedConnectionContext target,
        long txnId,
        string operation)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, endpointUri);
        req.Headers.Authorization = BuildBasicAuthHeader(target.Username, target.DecryptedPassword);
        req.Headers.TryAddWithoutValidation("txn_id", txnId.ToString(CultureInfo.InvariantCulture));
        req.Headers.TryAddWithoutValidation("txn_operation", operation);
        return req;
    }

    /// <summary>
    /// 执行单批次 Doris HTTP Stream Load 写入，自动完成 <c>307</c> 鉴权转发、BE 拓扑探测回退与响应 JSON 深度校验。
    /// </summary>
    /// <param name="target">目标 Doris 连接上下文。</param>
    /// <param name="databaseName">目标数据库名。</param>
    /// <param name="tableName">目标表名（或影子表名）。</param>
    /// <param name="batch">待写入行批次。</param>
    /// <param name="label">确定性幂等标签。</param>
    /// <param name="isUniqueKeyMerge">是否为 <c>UNIQUE KEY</c> 增量合并模式（附带 <c>merge_type: APPEND</c> 请求头实现按主键幂等覆盖）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>Stream Load 解析结果摘要。</returns>
    public async Task<DorisStreamLoadResult> SendBatchAsync(
        ResolvedConnectionContext target,
        string databaseName,
        string tableName,
        RowBatch batch,
        string label,
        bool isUniqueKeyMerge,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        ReadOnlyMemory<byte> ndjsonPayload = SerializeBatchToNdjson(batch);
        var dorisOpts = target.Options.Doris;
        string scheme = target.Options.UseSsl ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        int fePort = dorisOpts.FeHttpPort > 0 ? dorisOpts.FeHttpPort : 8030;
        var feUri = new Uri($"{scheme}://{FormatHostForUri(target.Host)}:{fePort}/api/{Uri.EscapeDataString(databaseName)}/{Uri.EscapeDataString(tableName)}/_stream_load");

        int streamTimeoutSec = dorisOpts.StreamLoadTimeoutSeconds > 0 ? dorisOpts.StreamLoadTimeoutSeconds : 600;
        using var streamTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        streamTimeoutCts.CancelAfter(TimeSpan.FromSeconds(streamTimeoutSec));

        HttpClient client = _httpClientProvider();

        // 第一跳：向 FE :8030 发送 PUT 请求（必须设置 AllowAutoRedirect = false，否则 .NET HttpClient 在跨端口 307 跳转时会自动剥离 Authorization 头引发 401）
        using var feRequest = CreateStreamLoadPutRequest(feUri, target, ndjsonPayload, label, isUniqueKeyMerge);
        using var feResponse = await client.SendAsync(feRequest, HttpCompletionOption.ResponseHeadersRead, streamTimeoutCts.Token);

        if (!IsRedirectStatus(feResponse.StatusCode))
        {
            // 部分反向代理或单元测试桩可能直接由首跳返回 200 JSON，同样执行严格响应体校验
            return await InspectStreamLoadResponseAsync(
                client,
                feResponse,
                target,
                label,
                routeStrategyUsed: "DorisStreamLoad:DirectFe",
                usedFeHostRewrite: false,
                streamTimeoutCts.Token);
        }

        Uri rawLocation = feResponse.Headers.Location
            ?? throw new InvalidOperationException($"Doris FE 返回 {(int)feResponse.StatusCode} 重定向但缺失 Location 响应头。");
        Uri absoluteLocation = rawLocation.IsAbsoluteUri ? rawLocation : new Uri(feUri, rawLocation);

        var (beResponse, strategyName, usedFeRewrite) = await SendToBackendWithAdaptiveFallbackAsync(
            client,
            absoluteLocation,
            target,
            ndjsonPayload,
            label,
            isUniqueKeyMerge,
            streamTimeoutCts.Token);

        using (beResponse)
        {
            return await InspectStreamLoadResponseAsync(
                client,
                beResponse,
                target,
                label,
                strategyName,
                usedFeRewrite,
                streamTimeoutCts.Token);
        }
    }

    private async Task<(HttpResponseMessage Response, string StrategyName, bool UsedFeRewrite)> SendToBackendWithAdaptiveFallbackAsync(
        HttpClient client,
        Uri redirectLocation,
        ResolvedConnectionContext target,
        ReadOnlyMemory<byte> payload,
        string label,
        bool isUniqueKeyMerge,
        CancellationToken outerToken)
    {
        var dorisOpts = target.Options.Doris;

        // 优先级 1：显式配置了 BeHostMap 映射（如 172.17.0.3 -> 10.0.0.12:8040）
        if (dorisOpts.BeHostMap.ContainsKey(redirectLocation.Host))
        {
            Uri mappedUri = ValidateAndResolveRedirectUri(redirectLocation, target, forceRewriteToFeHost: false);
            try
            {
                using var mappedReq = CreateStreamLoadPutRequest(mappedUri, target, payload, label, isUniqueKeyMerge);
                var mappedResp = await client.SendAsync(mappedReq, HttpCompletionOption.ResponseHeadersRead, outerToken);
                return (mappedResp, "DorisStreamLoad:BeHostMap", false);
            }
            catch (Exception ex) when (IsBeConnectFailure(ex, outerToken))
            {
                throw new DorisBeUnreachableException(
                    $"Doris BeHostMap 目标 {mappedUri.Authority} 不可达，无法执行 HTTP Stream Load。",
                    label,
                    ex);
            }
        }

        DateTime now = DateTime.UtcNow;
        int probeMs = dorisOpts.ProbeConnectTimeoutMilliseconds > 0 ? dorisOpts.ProbeConnectTimeoutMilliseconds : 1500;

        if (_routeCache.TryGetValue(target.DataSourceId, out var cached) && cached.ExpiresAtUtc > now && cached.RewriteToFeHost)
        {
            // 命中 10 分钟自适应回退缓存：直接改写为 feHost:bePort，零探测延迟
            Uri rewrittenUri = ValidateAndResolveRedirectUri(redirectLocation, target, forceRewriteToFeHost: true);
            try
            {
                using var rewrittenReq = CreateStreamLoadPutRequest(rewrittenUri, target, payload, label, isUniqueKeyMerge);
                var rewrittenResp = await client.SendAsync(rewrittenReq, HttpCompletionOption.ResponseHeadersRead, outerToken);
                return (rewrittenResp, "DorisStreamLoad:FeHostRewrite", true);
            }
            catch (Exception ex) when (IsBeConnectFailure(ex, outerToken))
            {
                throw new DorisBeUnreachableException(
                    $"已缓存的 Doris FE 回退地址 {rewrittenUri.Authority} 不可达，无法执行 HTTP Stream Load。",
                    label,
                    ex);
            }
        }

        // 远端单机 Doris（如 priority_networks=127.0.0.1）常在 307 中通告 127.0.0.1:8040；
        // 安全护栏绝不允许向客户端本机回环地址发送 Basic Auth，此处直接安全改写为 feHost:bePort 并先探测 TCP 端口可达性。
        if (IsLoopbackHost(redirectLocation.Host) && !IsLoopbackHost(target.Host))
        {
            Uri loopbackFallbackUri = ValidateAndResolveRedirectUri(redirectLocation, target, forceRewriteToFeHost: true);
            return await SendViaFeHostFallbackAsync(
                client,
                redirectLocation.Authority,
                loopbackFallbackUri,
                target,
                payload,
                label,
                isUniqueKeyMerge,
                Math.Max(probeMs, 1500),
                outerToken);
        }

        Uri directBeUri = ValidateAndResolveRedirectUri(redirectLocation, target, forceRewriteToFeHost: false);
        bool hasCachedDirect = cached is not null && cached.ExpiresAtUtc > now && !cached.RewriteToFeHost;

        // 若重定向返回的主机已经等于 feHost，无需跨主机回退；未缓存时先独立执行轻量 TCP 探测，确认可达后再使用完整的 600s 超时发送 PUT
        if (string.Equals(directBeUri.Host, target.Host, StringComparison.OrdinalIgnoreCase))
        {
            if (!hasCachedDirect && _tcpProbeAsync is not null)
            {
                bool reachable = await _tcpProbeAsync(directBeUri.Host, directBeUri.Port, Math.Max(probeMs, 1500), outerToken).ConfigureAwait(false);
                if (!reachable)
                {
                    throw new DorisBeUnreachableException(
                        $"Doris BE HTTP 端点 {directBeUri.Authority} TCP 端口探测不可达（可能被防火墙隔离未暴露 BE HTTP 端口）。",
                        label);
                }
            }

            try
            {
                using var sameHostReq = CreateStreamLoadPutRequest(directBeUri, target, payload, label, isUniqueKeyMerge);
                var sameHostResp = await client.SendAsync(
                    sameHostReq,
                    HttpCompletionOption.ResponseHeadersRead,
                    outerToken);
                CacheRouteDecision(target.DataSourceId, rewriteToFeHost: false);
                return (sameHostResp, "DorisStreamLoad:DirectBe", false);
            }
            catch (Exception ex) when (IsBeConnectFailure(ex, outerToken))
            {
                throw new DorisBeUnreachableException(
                    $"Doris BE HTTP 端点 {directBeUri.Authority} 不可达（可能被防火墙隔离未暴露 BE HTTP 端口）。",
                    label,
                    ex);
            }
        }

        // 优先级 2：对未缓存的外部 BE 先执行 1.5s TCP 端口连通性探测（与 600s 大载荷 PUT 彻底解耦，避免大微批上传超时误降级）
        if (!hasCachedDirect && _tcpProbeAsync is not null)
        {
            bool directReachable = await _tcpProbeAsync(directBeUri.Host, directBeUri.Port, probeMs, outerToken).ConfigureAwait(false);
            if (!directReachable)
            {
                Uri fallbackUri = ValidateAndResolveRedirectUri(redirectLocation, target, forceRewriteToFeHost: true);
                return await SendViaFeHostFallbackAsync(
                    client,
                    directBeUri.Authority,
                    fallbackUri,
                    target,
                    payload,
                    label,
                    isUniqueKeyMerge,
                    Math.Max(probeMs, 1500),
                    outerToken);
            }
        }

        try
        {
            using var directReq = CreateStreamLoadPutRequest(directBeUri, target, payload, label, isUniqueKeyMerge);
            var directResp = await client.SendAsync(
                directReq,
                HttpCompletionOption.ResponseHeadersRead,
                outerToken);

            CacheRouteDecision(target.DataSourceId, rewriteToFeHost: false);
            return (directResp, "DorisStreamLoad:DirectBe", false);
        }
        catch (Exception ex) when (IsBeConnectFailure(ex, outerToken))
        {
            // 优先级 3：容器内网 IP（如 Docker 172.17.0.x）不可达或连接拒绝，
            // 自动改写主机为 feHost:bePort，复用完全相同的确定性 label 安全重发！
            Uri fallbackUri = ValidateAndResolveRedirectUri(redirectLocation, target, forceRewriteToFeHost: true);
            return await SendViaFeHostFallbackAsync(
                client,
                directBeUri.Authority,
                fallbackUri,
                target,
                payload,
                label,
                isUniqueKeyMerge,
                Math.Max(probeMs, 1500),
                outerToken);
        }
    }

    private async Task<(HttpResponseMessage Response, string StrategyName, bool UsedFeRewrite)> SendViaFeHostFallbackAsync(
        HttpClient client,
        string advertisedAuthority,
        Uri fallbackUri,
        ResolvedConnectionContext target,
        ReadOnlyMemory<byte> payload,
        string label,
        bool isUniqueKeyMerge,
        int fallbackProbeMs,
        CancellationToken outerToken)
    {
        _logger.LogWarning(
            "Doris BE 地址 {AdvertisedBe} 不可直连，正在自动回退探测 {FallbackBe}（复用幂等 label: {Label}）。",
            advertisedAuthority,
            fallbackUri.Authority,
            label);

        if (_tcpProbeAsync is not null)
        {
            bool fallbackReachable = await _tcpProbeAsync(fallbackUri.Host, fallbackUri.Port, fallbackProbeMs, outerToken).ConfigureAwait(false);
            if (!fallbackReachable)
            {
                throw new DorisBeUnreachableException(
                    $"Doris BE 地址 {advertisedAuthority} 与回退地址 {fallbackUri.Authority} TCP 端口均不可达（{fallbackProbeMs}ms 探测失败），将交由上层写入器切换 FE SQL 批量回退通道。",
                    label);
            }
        }

        try
        {
            // 确认回退端口可达后，必须使用完整的 outerToken（默认 600s StreamLoadTimeoutSeconds）执行大微批 PUT 上传
            using var fallbackReq = CreateStreamLoadPutRequest(fallbackUri, target, payload, label, isUniqueKeyMerge);
            var fallbackResp = await client.SendAsync(fallbackReq, HttpCompletionOption.ResponseHeadersRead, outerToken);
            CacheRouteDecision(target.DataSourceId, rewriteToFeHost: true);
            return (fallbackResp, "DorisStreamLoad:FeHostRewrite", true);
        }
        catch (Exception ex) when (IsBeConnectFailure(ex, outerToken))
        {
            throw new DorisBeUnreachableException(
                $"Doris BE 地址 {advertisedAuthority} 与回退地址 {fallbackUri.Authority} 均不可达，将交由上层写入器切换 FE SQL 批量回退通道。",
                label,
                ex);
        }
    }

    private static async Task<bool> ProbeTcpEndpointAsync(string host, int port, int timeoutMs, CancellationToken outerToken)
    {
        using var tcpClient = new TcpClient();
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        probeCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(200, timeoutMs)));
        try
        {
            string connectHost = host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
            await tcpClient.ConnectAsync(connectHost, port, probeCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!outerToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<DorisStreamLoadResult> InspectStreamLoadResponseAsync(
        HttpClient client,
        HttpResponseMessage response,
        ResolvedConnectionContext target,
        string label,
        string routeStrategyUsed,
        bool usedFeHostRewrite,
        CancellationToken ct)
    {
        string rawBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            string sanitizedBody = SanitizeText(TruncateText(rawBody, 1024), target.DecryptedPassword);
            throw new DorisStreamLoadException(
                $"Doris Stream Load HTTP 状态码异常 {(int)response.StatusCode} ({response.StatusCode})，label='{label}'：{sanitizedBody}",
                status: $"HTTP_{(int)response.StatusCode}",
                label: label,
                errorUrl: null,
                diagnosticExcerpt: sanitizedBody);
        }

        // 铁律：严禁仅凭 HTTP 200 OK 判定 Doris Stream Load 成功！必须反序列化 JSON 深度检查 Status 与过滤行数。
        DorisStreamLoadWireResponse? wire;
        try
        {
            wire = JsonSerializer.Deserialize<DorisStreamLoadWireResponse>(rawBody, ResponseJsonOptions);
        }
        catch (JsonException jsonEx)
        {
            string excerpt = SanitizeText(TruncateText(rawBody, 1024), target.DecryptedPassword);
            throw new DorisStreamLoadException(
                $"Doris Stream Load 返回了无法解析的非 JSON 响应（label='{label}'）：{excerpt}",
                status: "InvalidJson",
                label: label,
                errorUrl: null,
                diagnosticExcerpt: excerpt,
                innerException: jsonEx);
        }

        if (wire is null || string.IsNullOrWhiteSpace(wire.Status))
        {
            string excerpt = SanitizeText(TruncateText(rawBody, 1024), target.DecryptedPassword);
            throw new DorisStreamLoadException(
                $"Doris Stream Load 响应缺失 Status 字段（label='{label}'）：{excerpt}",
                status: "MissingStatus",
                label: label,
                errorUrl: null,
                diagnosticExcerpt: excerpt);
        }

        // 情况 1：确定性 label 触发幂等重放且前序批次已成功落盘
        if (wire.Status.Equals("Label Already Exists", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(wire.ExistingJobStatus, "FINISHED", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Doris Stream Load 命中确定性 label 幂等保护（label={Label}, ExistingJobStatus=FINISHED），视为成功。", label);
                return new DorisStreamLoadResult
                {
                    Label = wire.Label ?? label,
                    Status = wire.Status,
                    NumberLoadedRows = wire.NumberLoadedRows,
                    NumberFilteredRows = wire.NumberFilteredRows,
                    LoadBytes = wire.LoadBytes,
                    LoadTimeMs = wire.LoadTimeMs,
                    IsIdempotentReplay = true,
                    RouteStrategyUsed = routeStrategyUsed
                };
            }

            string nonFinishedMsg = SanitizeText(wire.Message ?? $"ExistingJobStatus={wire.ExistingJobStatus}", target.DecryptedPassword);
            throw new DorisStreamLoadException(
                $"Doris Stream Load label '{label}' 已存在但状态为 '{wire.ExistingJobStatus ?? "UNKNOWN"}'：{nonFinishedMsg}",
                status: wire.Status,
                label: label,
                errorUrl: wire.ErrorUrl,
                diagnosticExcerpt: nonFinishedMsg);
        }

        // 情况 2：Status == "Success"，仍需核查过滤行比例是否超标
        if (wire.Status.Equals("Success", StringComparison.OrdinalIgnoreCase))
        {
            double maxRatio = Math.Max(0.0, target.Options.Doris.MaxFilterRatio);
            double actualRatio = wire.NumberTotalRows > 0
                ? (double)wire.NumberFilteredRows / wire.NumberTotalRows
                : (wire.NumberFilteredRows > 0 ? 1.0 : 0.0);

            if (wire.NumberFilteredRows > 0 && actualRatio > maxRatio)
            {
                string? filterExcerpt = await TryFetchErrorExcerptAsync(client, wire.ErrorUrl, target, usedFeHostRewrite, ct);
                string diag = BuildDiagnosticMessage(wire, filterExcerpt, target.DecryptedPassword);
                throw new DorisStreamLoadException(
                    $"Doris Stream Load 存在超限过滤脏数据（Filtered={wire.NumberFilteredRows}/{wire.NumberTotalRows}, 允许比例={maxRatio}，label='{label}'）。{diag}",
                    status: "FilteredRowsExceeded",
                    label: label,
                    errorUrl: wire.ErrorUrl,
                    diagnosticExcerpt: diag);
            }

            return new DorisStreamLoadResult
            {
                Label = wire.Label ?? label,
                Status = wire.Status,
                TxnId = wire.TxnId > 0 ? wire.TxnId : null,
                IsPreCommitted = target.Options.Doris.TwoPhaseCommit,
                NumberLoadedRows = wire.NumberLoadedRows,
                NumberFilteredRows = wire.NumberFilteredRows,
                LoadBytes = wire.LoadBytes,
                LoadTimeMs = wire.LoadTimeMs,
                IsIdempotentReplay = false,
                RouteStrategyUsed = routeStrategyUsed
            };
        }

        // 情况 3：Fail / Publish Timeout 等失败状态 -> 安全抓取 ErrorURL 前 8 KB 诊断明细
        string? errorExcerpt = await TryFetchErrorExcerptAsync(client, wire.ErrorUrl, target, usedFeHostRewrite, ct);
        string fullDiag = BuildDiagnosticMessage(wire, errorExcerpt, target.DecryptedPassword);

        throw new DorisStreamLoadException(
            $"Doris Stream Load 失败（Status='{wire.Status}', label='{label}'）：{fullDiag}",
            status: wire.Status,
            label: label,
            errorUrl: wire.ErrorUrl,
            diagnosticExcerpt: fullDiag);
    }

    private async Task<string?> TryFetchErrorExcerptAsync(
        HttpClient client,
        string? rawErrorUrl,
        ResolvedConnectionContext target,
        bool usedFeHostRewrite,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawErrorUrl) || !Uri.TryCreate(rawErrorUrl, UriKind.Absolute, out Uri? errorUri))
        {
            return null;
        }

        try
        {
            // 对 ErrorURL 应用完全相同的 SSRF 校验与容器 BE -> feHost 重写规则，确保 Docker 内网 BE 返回的错误日志链接也能顺利拉取！
            Uri resolvedUri = ValidateAndResolveRedirectUri(errorUri, target, forceRewriteToFeHost: usedFeHostRewrite);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            try
            {
                return await ReadFirstBytesAsUtf8Async(client, resolvedUri, target.DecryptedPassword, cts.Token);
            }
            catch (Exception ex) when (!usedFeHostRewrite && IsBeConnectFailure(ex, ct))
            {
                Uri fallbackErrorUri = ValidateAndResolveRedirectUri(errorUri, target, forceRewriteToFeHost: true);
                return await ReadFirstBytesAsUtf8Async(client, fallbackErrorUri, target.DecryptedPassword, cts.Token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "抓取 Doris ErrorURL 诊断摘要失败，将仅保留主响应 Message。");
            return null;
        }
    }

    private static async Task<string> ReadFirstBytesAsUtf8Async(
        HttpClient client,
        Uri uri,
        string secretToMask,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return $"[ErrorURL HTTP {(int)resp.StatusCode}]";
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        byte[] buffer = new byte[MaxErrorExcerptBytes];
        int totalRead = 0;
        while (totalRead < MaxErrorExcerptBytes)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, MaxErrorExcerptBytes - totalRead), ct);
            if (read == 0) break;
            totalRead += read;
        }

        string text = Encoding.UTF8.GetString(buffer, 0, totalRead).Trim();
        return SanitizeText(text, secretToMask);
    }

    private static HttpRequestMessage CreateStreamLoadPutRequest(
        Uri endpointUri,
        ResolvedConnectionContext target,
        ReadOnlyMemory<byte> ndjsonPayload,
        string label,
        bool isUniqueKeyMerge)
    {
        // 使用 ReadOnlyMemoryContent 包装内存字节块，避免 HttpRequestMessage.Dispose() 关闭底层流
        var content = new ReadOnlyMemoryContent(ndjsonPayload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        var req = new HttpRequestMessage(HttpMethod.Put, endpointUri)
        {
            Content = content
        };

        req.Headers.ExpectContinue = true;
        req.Headers.Authorization = BuildBasicAuthHeader(target.Username, target.DecryptedPassword);
        req.Headers.TryAddWithoutValidation("label", label);
        req.Headers.TryAddWithoutValidation("format", "json");
        req.Headers.TryAddWithoutValidation("read_json_by_line", "true");
        req.Headers.TryAddWithoutValidation("fuzzy_parse", "true");
        req.Headers.TryAddWithoutValidation("strip_outer_array", "false");
        req.Headers.TryAddWithoutValidation(
            "max_filter_ratio",
            Math.Max(0.0, target.Options.Doris.MaxFilterRatio).ToString("0.######", CultureInfo.InvariantCulture));

        if (isUniqueKeyMerge)
        {
            // Apache Doris Stream Load 协议仅接受 APPEND / DELETE / MERGE（发送 UPSERT 会被服务端报错拒绝）；
            // 对于 UNIQUE KEY 模型，merge_type: APPEND 即原生按主键幂等覆盖更新（Upsert）。
            req.Headers.TryAddWithoutValidation("merge_type", "APPEND");
        }

        if (target.Options.Doris.TwoPhaseCommit)
        {
            req.Headers.TryAddWithoutValidation("two_phase_commit", "true");
        }

        return req;
    }

    private static AuthenticationHeaderValue BuildBasicAuthHeader(string username, string password)
    {
        byte[] tokenBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(tokenBytes));
    }

    private static void WriteJsonFieldValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                writer.WriteNullValue();
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case byte u8:
                writer.WriteNumberValue(u8);
                break;
            case sbyte i8:
                writer.WriteNumberValue(i8);
                break;
            case short i16:
                writer.WriteNumberValue(i16);
                break;
            case ushort u16:
                writer.WriteNumberValue(u16);
                break;
            case int i32:
                writer.WriteNumberValue(i32);
                break;
            case uint u32:
                writer.WriteNumberValue(u32);
                break;
            case long i64:
                writer.WriteNumberValue(i64);
                break;
            case ulong u64:
                writer.WriteNumberValue(u64);
                break;
            case float f32:
                if (float.IsFinite(f32)) writer.WriteNumberValue(f32); else writer.WriteNullValue();
                break;
            case double f64:
                if (double.IsFinite(f64)) writer.WriteNumberValue(f64); else writer.WriteNullValue();
                break;
            case decimal dec:
                writer.WriteNumberValue(dec);
                break;
            case BigInteger bigInt:
                // Doris LARGEINT 支持从 JSON 字符串或无引号整数解析，字符串形式避免 JSON 解析器 64 位截断
                writer.WriteStringValue(bigInt.ToString(CultureInfo.InvariantCulture));
                break;
            case DateOnly dateOnly:
                writer.WriteStringValue(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            case TimeOnly timeOnly:
                writer.WriteStringValue(timeOnly.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                break;
            case TimeSpan ts:
                writer.WriteStringValue(ts.ToString("c", CultureInfo.InvariantCulture));
                break;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                break;
            case Guid guid:
                writer.WriteStringValue(guid.ToString("D"));
                break;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                break;
            case string str:
                writer.WriteStringValue(str);
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static void EnsureSafeRedirectTarget(
        string host,
        int port,
        string configuredFeHost,
        int allowedBePort,
        int allowedFePort,
        bool portExplicitlyMapped)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException("Doris 307 重定向目标主机名为空。");
        }

        // 防 SSRF 护栏 1：严禁跳转至云厂商实例元数据链路本地地址（AWS/GCP/Azure/Alibaba Cloud）并泄露 Basic Auth 头
        string normalizedHost = TrimIpv6Brackets(host.Trim());
        if (normalizedHost.Equals("169.254.169.254", StringComparison.OrdinalIgnoreCase) ||
            normalizedHost.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
            normalizedHost.Equals("100.100.100.200", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全护栏拦截了疑似云元数据 SSRF 的 Doris 重定向目标 '{host}'。");
        }

        if (IPAddress.TryParse(normalizedHost, out IPAddress? ip))
        {
            // 必须将 IPv4-mapped IPv6（如 ::ffff:169.254.169.254 或 ::ffff:127.0.0.1）还原为 IPv4 后再判定，防止绕过 SSRF 检查
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            // 显式拦截未指定地址 0.0.0.0 与 ::（在部分操作系统上会被路由至本机环回接口）
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            {
                throw new InvalidOperationException($"安全护栏拦截了未指定地址 SSRF 重定向目标 '{host}'。");
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] octets = ip.GetAddressBytes();
                if ((octets[0] == 169 && octets[1] == 254) ||
                    (octets[0] == 100 && octets[1] == 100 && octets[2] == 100 && octets[3] == 200))
                {
                    throw new InvalidOperationException($"安全护栏拦截了链路本地或云元数据地址 SSRF 重定向目标 '{ip}'。");
                }
            }
            else if (ip.IsIPv6LinkLocal)
            {
                throw new InvalidOperationException($"安全护栏拦截了 IPv6 链路本地 SSRF 重定向目标 '{ip}'。");
            }

            if (IPAddress.IsLoopback(ip) && !IsLoopbackHost(configuredFeHost) && !portExplicitlyMapped)
            {
                throw new InvalidOperationException($"远端 Doris FE 不允许将流量重定向至宿主机环回地址 '{ip}'。");
            }
        }
        else if (normalizedHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                 !IsLoopbackHost(configuredFeHost) &&
                 !portExplicitlyMapped)
        {
            throw new InvalidOperationException("远端 Doris FE 不允许将流量重定向至宿主机 localhost。");
        }

        // 防 SSRF 护栏 2：重定向端口必须匹配配置的 BeHttpPort、FeHttpPort 或 BeHostMap 显式授权端口
        if (!portExplicitlyMapped && port != allowedBePort && port != allowedFePort)
        {
            throw new InvalidOperationException(
                $"安全护栏拒绝了非预期的 Doris BE 重定向端口 {port}（仅允许 BeHttpPort={allowedBePort}、FeHttpPort={allowedFePort} 或 BeHostMap 显式端口）。");
        }
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string normalized = TrimIpv6Brackets(host.Trim());
        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(normalized, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            return IPAddress.IsLoopback(ip);
        }

        return false;
    }

    private static string TrimIpv6Brackets(string host) =>
        host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

    private static bool HasExplicitPortInUriText(string uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
        {
            return false;
        }

        int schemeEnd = uriText.IndexOf("://", StringComparison.Ordinal);
        string withoutScheme = schemeEnd >= 0 ? uriText[(schemeEnd + 3)..] : uriText;
        int pathStart = withoutScheme.IndexOfAny(['/', '?', '#']);
        string authority = pathStart >= 0 ? withoutScheme[..pathStart] : withoutScheme;

        int atIdx = authority.LastIndexOf('@');
        if (atIdx >= 0)
        {
            authority = authority[(atIdx + 1)..];
        }

        if (authority.StartsWith('['))
        {
            int closingBracket = authority.IndexOf(']');
            return closingBracket >= 0 && closingBracket + 1 < authority.Length && authority[closingBracket + 1] == ':';
        }

        int colonIdx = authority.LastIndexOf(':');
        return colonIdx > 0 && colonIdx + 1 < authority.Length && int.TryParse(authority[(colonIdx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static void ParseHostPortMapping(
        string mappedValue,
        int fallbackPort,
        out string host,
        out int port,
        out bool portExplicitlyMapped)
    {
        string trimmed = mappedValue.Trim();
        string candidate = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : $"http://{trimmed}";
        if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed) && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            host = parsed.Host;
            // 不能用 !parsed.IsDefaultPort 判定是否显式传端口，否则 "be.internal:80" / "be.internal:443" 会被误判为未指定端口并覆盖为 8040
            if (HasExplicitPortInUriText(candidate))
            {
                port = parsed.Port;
                portExplicitlyMapped = true;
                return;
            }
        }
        else
        {
            host = trimmed;
        }

        port = fallbackPort;
        portExplicitlyMapped = false;
    }

    private void CacheRouteDecision(Guid dataSourceId, bool rewriteToFeHost)
    {
        DateTime now = DateTime.UtcNow;
        if (_routeCache.Count >= MaxRouteCacheEntries)
        {
            foreach (var kv in _routeCache)
            {
                if (kv.Value.ExpiresAtUtc <= now)
                {
                    _routeCache.TryRemove(kv.Key, out _);
                }
            }
        }

        _routeCache[dataSourceId] = new CachedBeRoute(rewriteToFeHost, now.Add(RouteCacheTtl));
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect
            or HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.RedirectKeepVerb;

    private static bool IsBeConnectFailure(Exception ex, CancellationToken outerToken)
    {
        if (outerToken.IsCancellationRequested)
        {
            return false;
        }

        return ex is OperationCanceledException
            or SocketException
            or TimeoutException
            or HttpRequestException;
    }

    private static string FormatHostForUri(string host) =>
        host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? $"[{host}]" : host;

    private static string BuildDiagnosticMessage(DorisStreamLoadWireResponse wire, string? errorExcerpt, string secret)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(wire.Message))
        {
            sb.Append(wire.Message.Trim());
        }

        if (!string.IsNullOrWhiteSpace(errorExcerpt))
        {
            if (sb.Length > 0) sb.Append(" | ErrorDetail: ");
            sb.Append(errorExcerpt);
        }

        return SanitizeText(sb.ToString(), secret);
    }

    private static string TruncateText(string text, int maxChars) =>
        string.IsNullOrEmpty(text) || text.Length <= maxChars ? text : $"{text[..maxChars]}...(truncated)";

    private static string SanitizeText(string text, string secret) =>
        string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(text)
            ? text
            : text.Replace(secret, "******", StringComparison.Ordinal);

    private sealed record CachedBeRoute(bool RewriteToFeHost, DateTime ExpiresAtUtc);

    private sealed class DorisStreamLoadWireResponse
    {
        public long TxnId { get; set; }
        public string? Status { get; set; }
        public string? ExistingJobStatus { get; set; }
        public string? Message { get; set; }
        public string? Label { get; set; }
        public long NumberTotalRows { get; set; }
        public long NumberLoadedRows { get; set; }
        public long NumberFilteredRows { get; set; }
        public long LoadBytes { get; set; }
        public long LoadTimeMs { get; set; }

        [JsonPropertyName("ErrorURL")]
        public string? ErrorUrl { get; set; }
    }

    private sealed class DorisTwoPhaseCommitWireResponse
    {
        public string? Status { get; set; }
        public string? Msg { get; set; }
        public string? Message { get; set; }
    }
}

/// <summary>
/// 单批次 Doris HTTP Stream Load 成功执行结果。
/// </summary>
public sealed class DorisStreamLoadResult
{
    /// <summary>本次导入使用的确定性幂等标签。</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Doris 返回的状态码字符串（如 <c>Success</c> 或 <c>Label Already Exists</c>）。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Doris 分配的事务 ID（启用 <c>TwoPhaseCommit</c> 时用于后续 <c>_stream_load_2pc</c> 提交或中止）。</summary>
    public long? TxnId { get; init; }

    /// <summary>指示本次批次是否处于两阶段提交的 <c>PRECOMMITTED</c> 预提交状态，需在整表落盘后统一提交。</summary>
    public bool IsPreCommitted { get; init; }

    /// <summary>Doris 实际写入行数。</summary>
    public long NumberLoadedRows { get; init; }

    /// <summary>被过滤行数。</summary>
    public long NumberFilteredRows { get; init; }

    /// <summary>导入载荷字节数。</summary>
    public long LoadBytes { get; init; }

    /// <summary>Doris 端统计耗时（毫秒）。</summary>
    public long LoadTimeMs { get; init; }

    /// <summary>是否命中确定性 <c>label</c> 幂等跳过（前序重试已完成写入）。</summary>
    public bool IsIdempotentReplay { get; init; }

    /// <summary>实际命中的 BE 路由策略标识（如 <c>DorisStreamLoad:DirectBe</c>、<c>DorisStreamLoad:FeHostRewrite</c>）。</summary>
    public string RouteStrategyUsed { get; init; } = string.Empty;
}

/// <summary>
/// 表示 Doris Stream Load 协议级失败或脏数据超限的结构化脱敏异常。
/// </summary>
public class DorisStreamLoadException : InvalidOperationException
{
    /// <summary>
    /// 初始化 <see cref="DorisStreamLoadException"/> 实例。
    /// </summary>
    /// <param name="message">脱敏后的错误主消息。</param>
    /// <param name="status">Doris 返回的 <c>Status</c> 状态标识。</param>
    /// <param name="label">出错批次的确定性 <c>label</c>。</param>
    /// <param name="errorUrl">Doris 返回的错误明细链接（若存在）。</param>
    /// <param name="diagnosticExcerpt">脱敏后的前 <c>8 KB</c> 错误诊断摘要。</param>
    /// <param name="innerException">内部异常。</param>
    public DorisStreamLoadException(
        string message,
        string status,
        string label,
        string? errorUrl,
        string? diagnosticExcerpt,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Status = status;
        Label = label;
        ErrorUrl = errorUrl;
        DiagnosticExcerpt = diagnosticExcerpt;
    }

    /// <summary>Doris 响应状态标识。</summary>
    public string Status { get; }

    /// <summary>出错批次的确定性标签。</summary>
    public string Label { get; }

    /// <summary>Doris 返回的错误日志地址。</summary>
    public string? ErrorUrl { get; }

    /// <summary>已脱敏的错误日志前 <c>8 KB</c> 摘要（供写入运行日志诊断字段）。</summary>
    public string? DiagnosticExcerpt { get; }
}

/// <summary>
/// 表示 Doris BE HTTP 端点（<c>:8040</c>）及其 <c>feHost</c> 回退地址均因防火墙或网络隔离不可达的专用异常，
/// 触发 <see cref="DorisTargetWriter"/> 自动切换至 FE MySQL 协议（<c>:9030</c>）大批量多行 <c>INSERT</c> 回退写入通道。
/// </summary>
public sealed class DorisBeUnreachableException : DorisStreamLoadException
{
    /// <summary>
    /// 初始化 <see cref="DorisBeUnreachableException"/> 实例。
    /// </summary>
    /// <param name="message">错误诊断信息。</param>
    /// <param name="label">当前批次的确定性幂等标签。</param>
    /// <param name="innerException">底层网络或超时异常。</param>
    public DorisBeUnreachableException(string message, string label, Exception? innerException = null)
        : base(message, status: "BeUnreachable", label: label, errorUrl: null, diagnosticExcerpt: message, innerException: innerException)
    {
    }
}
