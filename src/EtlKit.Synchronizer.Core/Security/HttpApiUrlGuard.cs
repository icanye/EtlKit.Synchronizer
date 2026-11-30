using System.Net;

namespace EtlKit.Synchronizer.Core.Security;

/// <summary>
/// HTTP/REST API 安全 URL 与请求头卫士：
/// 拦截非 <c>http/https</c> 协议、云元数据链路本地地址（SSRF 防护）以及请求头 CRLF 注入。
/// </summary>
public static class HttpApiUrlGuard
{
    private static readonly HashSet<string> BlockedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "169.254.169.254",
        "169.254.170.2",
        "metadata.google.internal",
        "metadata.goog",
        "metadata",
        "fd00:ec2::254"
    };

    /// <summary>
    /// 校验基础 URL 或完整请求 URL 是否为合法的 <c>http/https</c> 绝对地址且不指向受禁的云元数据地址。
    /// </summary>
    /// <param name="rawUrl">待校验的 URL 文本。</param>
    /// <param name="fieldName">用于错误提示的字段名称。</param>
    /// <returns>校验通过的绝对 <see cref="Uri"/>。</returns>
    public static Uri ValidateAbsoluteUrl(string? rawUrl, string fieldName = "Url")
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new ArgumentException($"{fieldName} 不能为空。", fieldName);
        }

        string trimmed = rawUrl.Trim();
        if (ContainsControlChars(trimmed))
        {
            throw new ArgumentException($"{fieldName} 包含非法的控制字符或换行符。", fieldName);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            throw new ArgumentException($"{fieldName} 不是合法的绝对 HTTP/HTTPS URL：'{trimmed}'。", fieldName);
        }

        ValidateUriSafety(uri, fieldName);
        return uri;
    }

    /// <summary>
    /// 结合数据源基础 URL 与相对/绝对端点路径拼装最终请求地址，并执行 SSRF 与协议安全校验。
    /// </summary>
    /// <param name="baseUrl">数据源基础 URL（如 <c>https://api.example.com/v1</c>）。</param>
    /// <param name="endpointPath">端点相对路径（如 <c>/orders?page=1</c>）或完整绝对 URL。</param>
    /// <returns>经过安全校验的绝对请求 <see cref="Uri"/>。</returns>
    public static Uri CombineAndValidate(string? baseUrl, string? endpointPath)
    {
        string trimmedEndpoint = (endpointPath ?? string.Empty).Trim();
        if (ContainsControlChars(trimmedEndpoint))
        {
            throw new ArgumentException("API 端点路径包含非法的控制字符或换行符。", nameof(endpointPath));
        }

        // 若端点本身已是绝对 URL，直接对其执行安全校验（允许在任务级覆写完整端点或跟随 NextUrl）
        if (Uri.TryCreate(trimmedEndpoint, UriKind.Absolute, out Uri? absoluteEndpoint) &&
            (string.Equals(absoluteEndpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(absoluteEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            ValidateUriSafety(absoluteEndpoint, nameof(endpointPath));
            return absoluteEndpoint;
        }

        Uri validBase = ValidateAbsoluteUrl(baseUrl, nameof(baseUrl));
        if (string.IsNullOrEmpty(trimmedEndpoint))
        {
            return validBase;
        }

        // 保留基础 URL 的路径前缀（例如 https://api.example.com/v1 + /orders -> https://api.example.com/v1/orders）
        string baseText = validBase.ToString();
        string combined;
        if (trimmedEndpoint.StartsWith('?'))
        {
            combined = baseText.TrimEnd('/') + trimmedEndpoint;
        }
        else
        {
            combined = $"{baseText.TrimEnd('/')}/{trimmedEndpoint.TrimStart('/')}";
        }

        return ValidateAbsoluteUrl(combined, nameof(endpointPath));
    }

    /// <summary>
    /// 从数据源的 <c>Host</c>、<c>Port</c>、<c>UseSsl</c> 与可选 <c>BaseUrl</c> 推导规范化基础 URL。
    /// </summary>
    /// <param name="baseUrlOverride">显式配置的 <c>HttpApiDriverOptions.BaseUrl</c>。</param>
    /// <param name="host">数据源 <c>Host</c>（可直接填写完整 <c>https://...</c> 或纯主机名）。</param>
    /// <param name="port">数据源端口（0 表示按协议使用默认端口）。</param>
    /// <param name="useSsl">当 <paramref name="host"/> 不含协议前缀时，是否使用 <c>https</c>。</param>
    /// <returns>拼装后的基础 URL 字符串。</returns>
    public static string ResolveBaseUrlString(string? baseUrlOverride, string? host, int port, bool useSsl)
    {
        string candidate = !string.IsNullOrWhiteSpace(baseUrlOverride)
            ? baseUrlOverride.Trim()
            : (host ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return string.Empty;
        }

        if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return candidate;
        }

        string scheme = useSsl ? "https" : "http";
        bool includePort = port > 0 && !((useSsl && port == 443) || (!useSsl && port == 80));
        return includePort ? $"{scheme}://{candidate}:{port}" : $"{scheme}://{candidate}";
    }

    /// <summary>
    /// 校验单个 HTTP 请求头键名与值，防范 CRLF 请求头走私注入。
    /// </summary>
    /// <param name="headerName">请求头键名。</param>
    /// <param name="headerValue">请求头值。</param>
    public static void ValidateHeader(string headerName, string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerName))
        {
            throw new ArgumentException("HTTP 请求头名称不能为空。", nameof(headerName));
        }

        if (ContainsControlChars(headerName) || headerName.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException($"HTTP 请求头名称 '{headerName}' 包含非法字符。", nameof(headerName));
        }

        if (headerValue is not null && ContainsControlChars(headerValue))
        {
            throw new ArgumentException($"HTTP 请求头 '{headerName}' 的值包含非法换行或控制字符。", nameof(headerValue));
        }
    }

    /// <summary>
    /// 校验 HTTP 方法是否在允许集合内（默认仅允许只读或标准查询提交方法 <c>GET</c>/<c>POST</c>）。
    /// </summary>
    /// <param name="method">HTTP 方法名称。</param>
    /// <returns>归一化大写的 HTTP 方法名称。</returns>
    public static string ValidateHttpMethod(string? method)
    {
        string normalized = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        if (normalized is not ("GET" or "POST"))
        {
            throw new ArgumentException($"HTTP API 数据源仅支持 GET 或 POST 方法，不支持 '{method}'。", nameof(method));
        }

        return normalized;
    }

    private static void ValidateUriSafety(Uri uri, string fieldName)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{fieldName} 仅允许使用 http 或 https 协议（当前为 '{uri.Scheme}'）。", fieldName);
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException($"{fieldName} 缺少有效的主机名。", fieldName);
        }

        // 防御 SSRF 窃取云厂商实例元数据凭据（AWS/GCP/Azure/Alibaba Cloud 链路本地地址）
        if (BlockedHosts.Contains(uri.Host))
        {
            throw new ArgumentException($"{fieldName} 目标主机 '{uri.Host}' 属于受禁的云元数据地址，已被安全策略拦截。", fieldName);
        }

        if (IPAddress.TryParse(uri.Host, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            byte[] bytes = ip.GetAddressBytes();
            // 拦截 IPv4 169.254.0.0/16 链路本地网段（云元数据与 APIPA）
            if (bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254)
            {
                throw new ArgumentException($"{fieldName} 目标 IP '{uri.Host}' 属于受禁的链路本地元数据网段（169.254.0.0/16）。", fieldName);
            }
        }
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char c in value)
        {
            if (c is '\r' or '\n' or '\0' || char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
