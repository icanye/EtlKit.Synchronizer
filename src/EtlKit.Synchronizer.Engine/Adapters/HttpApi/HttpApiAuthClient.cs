using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Expressions;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using Microsoft.Extensions.Logging;

namespace EtlKit.Synchronizer.Engine.Adapters.HttpApi;

/// <summary>
/// 同步前认证执行后产出的瞬态凭据上下文（仅驻留内存，用于向后续业务请求自动填充认证头或查询参数）。
/// </summary>
public sealed class ResolvedApiAuthContext
{
    /// <summary>需要自动填充到每个业务数据请求的 HTTP 请求头（例如 <c>Authorization: Bearer ...</c>）。</summary>
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>需要自动附加到每个业务数据请求的 URL 查询参数。</summary>
    public Dictionary<string, string> QueryParameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>供模板引用的认证变量字典（包含 <c>auth.token</c> 及 <c>auth.&lt;extractKey&gt;</c>）。</summary>
    public Dictionary<string, string> AuthVariables { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// HTTP/REST API 同步前认证客户端：
/// 支持 <c>None</c>、<c>Basic</c>、<c>BearerToken</c>、<c>ApiKey</c> 以及独立同步前认证接口（<c>PreSyncEndpoint</c>），
/// 并在启用了有效期配置时通过线程安全 TTL 缓存复用认证令牌。
/// </summary>
public sealed class HttpApiAuthClient
{
    /// <summary>HTTP API 源端专用命名 <see cref="HttpClient"/> 名称。</summary>
    public const string HttpClientName = "HttpApiSource";

    private sealed record CachedAuthEntry(ResolvedApiAuthContext Context, DateTimeOffset ExpiresAtUtc);

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _directHttpClient;
    private readonly ILogger<HttpApiAuthClient> _logger;
    private readonly ConcurrentDictionary<Guid, CachedAuthEntry> _tokenCache = new();

    /// <summary>通过标准 <see cref="IHttpClientFactory"/> 初始化认证客户端（DI 生产注册入口）。</summary>
    public HttpApiAuthClient(IHttpClientFactory httpClientFactory, ILogger<HttpApiAuthClient> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>通过显式 <see cref="HttpClient"/> 初始化认证客户端（供单元测试注入 Mock Handler）。</summary>
    internal HttpApiAuthClient(HttpClient httpClient, ILogger<HttpApiAuthClient> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(logger);
        _directHttpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// 按数据源的 <see cref="HttpApiAuthOptions"/> 解析或执行同步前认证接口，返回待注入的默认认证头、查询参数与 <c>${auth.*}</c> 变量。
    /// </summary>
    /// <param name="source">源连接上下文。</param>
    /// <param name="forceRefresh">是否忽略缓存强制重新调用认证接口。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>解析完成的内存态认证上下文。</returns>
    public async Task<ResolvedApiAuthContext> AcquireAuthAsync(
        ResolvedConnectionContext source,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        HttpApiDriverOptions apiOpts = source.Options.HttpApi ?? new HttpApiDriverOptions();
        HttpApiAuthOptions auth = apiOpts.PreSyncAuth ?? new HttpApiAuthOptions();

        switch (auth.Mode)
        {
            case HttpApiAuthMode.None:
                return new ResolvedApiAuthContext();

            case HttpApiAuthMode.Basic:
            {
                string rawPair = $"{source.Username}:{source.DecryptedPassword}";
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawPair));
                var ctx = new ResolvedApiAuthContext();
                ctx.Headers["Authorization"] = $"Basic {encoded}";
                ctx.AuthVariables["auth.token"] = encoded;
                return ctx;
            }

            case HttpApiAuthMode.BearerToken:
            {
                string token = source.DecryptedPassword;
                string headerName = string.IsNullOrWhiteSpace(auth.InjectName) ? "Authorization" : auth.InjectName.Trim();
                var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["auth.token"] = token
                };
                string template = string.IsNullOrWhiteSpace(auth.InjectValueTemplate)
                    ? "Bearer ${auth.token}"
                    : auth.InjectValueTemplate;
                string headerVal = ApiExpressionEvaluator.EvaluateTemplate(template, vars);

                var ctx = new ResolvedApiAuthContext { AuthVariables = vars };
                if (auth.InjectLocation == HttpApiAuthInjectLocation.Query)
                {
                    ctx.QueryParameters[headerName] = headerVal;
                }
                else
                {
                    ctx.Headers[headerName] = headerVal;
                }

                return ctx;
            }

            case HttpApiAuthMode.ApiKey:
            {
                string apiKey = source.DecryptedPassword;
                string injectName = string.IsNullOrWhiteSpace(auth.InjectName) ? "X-API-Key" : auth.InjectName.Trim();
                var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["auth.token"] = apiKey
                };
                string template = string.IsNullOrWhiteSpace(auth.InjectValueTemplate) ||
                                  string.Equals(auth.InjectValueTemplate.Trim(), "Bearer ${auth.token}", StringComparison.Ordinal)
                    ? "${auth.token}"
                    : auth.InjectValueTemplate;
                string injectVal = ApiExpressionEvaluator.EvaluateTemplate(template, vars);

                var ctx = new ResolvedApiAuthContext { AuthVariables = vars };
                if (auth.InjectLocation == HttpApiAuthInjectLocation.Query)
                {
                    ctx.QueryParameters[injectName] = injectVal;
                }
                else
                {
                    ctx.Headers[injectName] = injectVal;
                }

                return ctx;
            }

            case HttpApiAuthMode.PreSyncEndpoint:
                return await ExecutePreSyncEndpointAsync(source, apiOpts, auth, forceRefresh, ct).ConfigureAwait(false);

            default:
                throw new ArgumentOutOfRangeException(nameof(auth.Mode), auth.Mode, "不支持的 HTTP API 认证模式。");
        }
    }

    private async Task<ResolvedApiAuthContext> ExecutePreSyncEndpointAsync(
        ResolvedConnectionContext source,
        HttpApiDriverOptions apiOpts,
        HttpApiAuthOptions auth,
        bool forceRefresh,
        CancellationToken ct)
    {
        // 仅当数据源存在有效持久化 ID 且未强制刷新时尝试命中内存 TTL 令牌缓存（提前 30 秒过期防临界失效）
        if (!forceRefresh &&
            source.DataSourceId != Guid.Empty &&
            _tokenCache.TryGetValue(source.DataSourceId, out CachedAuthEntry? cached) &&
            cached.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(30))
        {
            return cached.Context;
        }

        if (string.IsNullOrWhiteSpace(auth.AuthUrl))
        {
            throw new InvalidOperationException("同步前认证模式（PreSyncEndpoint）必须配置 AuthUrl。");
        }

        DateTimeOffset now = DateTimeOffset.Now;
        var evalVars = new Dictionary<string, string>(source.EnvironmentVariables, StringComparer.OrdinalIgnoreCase)
        {
            ["USERNAME"] = source.Username,
            ["PASSWORD"] = source.DecryptedPassword
        };

        string resolvedBaseUrl = HttpApiUrlGuard.ResolveBaseUrlString(
            apiOpts.BaseUrl, source.Host, source.Port, source.Options.UseSsl);
        string evaluatedAuthUrl = ApiExpressionEvaluator.EvaluateTemplate(auth.AuthUrl, evalVars, now);
        Uri authUri = HttpApiUrlGuard.CombineAndValidate(resolvedBaseUrl, evaluatedAuthUrl);
        string method = HttpApiUrlGuard.ValidateHttpMethod(auth.HttpMethod);

        using var request = new HttpRequestMessage(new HttpMethod(method), authUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        foreach (var (hKey, hVal) in auth.Headers)
        {
            string resolvedVal = ApiExpressionEvaluator.EvaluateValueOrTemplate(hVal, evalVars, now);
            HttpApiUrlGuard.ValidateHeader(hKey, resolvedVal);
            request.Headers.TryAddWithoutValidation(hKey, resolvedVal);
        }

        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(auth.BodyTemplate))
        {
            string body = ApiExpressionEvaluator.EvaluateTemplate(auth.BodyTemplate, evalVars, now);
            string mediaType = string.IsNullOrWhiteSpace(auth.ContentType) ? "application/json" : auth.ContentType.Trim();
            request.Content = new StringContent(body, Encoding.UTF8, mediaType);
        }

        int timeoutSec = apiOpts.RequestTimeoutSeconds > 0 ? apiOpts.RequestTimeoutSeconds : 60;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        HttpClient client = _directHttpClient ?? _httpClientFactory!.CreateClient(HttpClientName);
        using HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .ConfigureAwait(false);

        string responseBody = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string excerpt = responseBody.Length > 512 ? responseBody[..512] : responseBody;
            throw new HttpRequestException(
                $"同步前认证接口返回失败状态码 {(int)response.StatusCode} ({response.ReasonPhrase})：{excerpt}");
        }

        JsonDocument? jsonDoc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    jsonDoc = JsonDocument.Parse(responseBody);
                }
                catch (JsonException)
                {
                    // 允许纯文本或仅从响应头提取令牌的认证接口
                }
            }

            var authVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 1. 提取主令牌 -> ${auth.token}
            if (!string.IsNullOrWhiteSpace(auth.TokenJsonPath))
            {
                string? token = ExtractAuthValue(response, jsonDoc, auth.TokenJsonPath);
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new InvalidOperationException(
                        $"同步前认证接口响应中未按路径 '{auth.TokenJsonPath}' 提取到有效令牌。");
                }

                authVars["auth.token"] = token;
            }

            // 2. 提取扩展字段 -> ${auth.<fieldName>}
            foreach (var (fieldName, fieldPath) in auth.ExtractFields)
            {
                if (string.IsNullOrWhiteSpace(fieldName) || string.IsNullOrWhiteSpace(fieldPath))
                {
                    continue;
                }

                string? extracted = ExtractAuthValue(response, jsonDoc, fieldPath);
                if (extracted is not null)
                {
                    authVars[$"auth.{fieldName.Trim()}"] = extracted;
                }
            }

            // 3. 构造自动填充认证头或查询参数
            var resolvedCtx = new ResolvedApiAuthContext { AuthVariables = authVars };
            if (!string.IsNullOrWhiteSpace(auth.InjectName) && authVars.Count > 0)
            {
                string injectTemplate = string.IsNullOrWhiteSpace(auth.InjectValueTemplate)
                    ? "Bearer ${auth.token}"
                    : auth.InjectValueTemplate;
                string injectVal = ApiExpressionEvaluator.EvaluateTemplate(injectTemplate, authVars, now);

                if (auth.InjectLocation == HttpApiAuthInjectLocation.Query)
                {
                    resolvedCtx.QueryParameters[auth.InjectName.Trim()] = injectVal;
                }
                else
                {
                    HttpApiUrlGuard.ValidateHeader(auth.InjectName.Trim(), injectVal);
                    resolvedCtx.Headers[auth.InjectName.Trim()] = injectVal;
                }
            }

            // 4. 若配置了有效期路径或默认缓存秒数，则写入 TTL 缓存
            int ttlSeconds = ResolveCacheTtlSeconds(jsonDoc, auth);
            if (ttlSeconds > 0 && source.DataSourceId != Guid.Empty)
            {
                _tokenCache[source.DataSourceId] = new CachedAuthEntry(
                    resolvedCtx,
                    DateTimeOffset.UtcNow.AddSeconds(ttlSeconds));
            }

            _logger.LogInformation(
                "HTTP API 数据源 [{DataSource}] 同步前认证成功，提取字段数：{FieldCount}，缓存 TTL：{TtlSeconds}s",
                source.DataSourceName,
                authVars.Count,
                ttlSeconds);

            return resolvedCtx;
        }
        finally
        {
            jsonDoc?.Dispose();
        }
    }

    private static string? ExtractAuthValue(HttpResponseMessage response, JsonDocument? jsonDoc, string path)
    {
        string trimmed = path.Trim();
        // 支持从 HTTP 响应头提取令牌或 Cookie（语法：$header:X-Auth-Token 或 $header:Set-Cookie）
        if (trimmed.StartsWith("$header:", StringComparison.OrdinalIgnoreCase))
        {
            string headerName = trimmed["$header:".Length..].Trim();
            if (response.Headers.TryGetValues(headerName, out IEnumerable<string>? values))
            {
                return string.Join("; ", values);
            }

            if (response.Content.Headers.TryGetValues(headerName, out IEnumerable<string>? contentValues))
            {
                return string.Join("; ", contentValues);
            }

            return null;
        }

        if (jsonDoc is null)
        {
            return null;
        }

        return JsonRecordFlattener.ExtractScalarString(jsonDoc.RootElement, trimmed);
    }

    private static int ResolveCacheTtlSeconds(JsonDocument? jsonDoc, HttpApiAuthOptions auth)
    {
        if (jsonDoc is not null && !string.IsNullOrWhiteSpace(auth.ExpiresInJsonPath))
        {
            string? raw = JsonRecordFlattener.ExtractScalarString(jsonDoc.RootElement, auth.ExpiresInJsonPath);
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
            {
                return parsed;
            }
        }

        return Math.Max(0, auth.DefaultCacheSeconds);
    }
}
