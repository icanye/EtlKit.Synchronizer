using System.Text.RegularExpressions;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 异常消息与诊断摘要敏感凭据擦除工具，防止底层驱动异常意外回显明文密码、连接串口令或 HTTP 认证头。
/// </summary>
public static partial class SecretRedactor
{
    // 兜底匹配常见连接串或参数文本中的 Password/Pwd/Secret/Token 键值对（支持带引号与不带引号值）。
    [GeneratedRegex(
        @"(?<prefix>(?:^|[;,\s&])(?:Password|Pwd|Pass|Secret|AccessKey|ApiKey|Token|Wallet_Password|Proxy\s*Password)\s*=\s*)(?<value>""[^""]*""|'[^']*'|[^;\r\n,]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionSecretPairRegex();

    // 兜底匹配 Authorization: Basic/Bearer 凭据头及独立的 Basic Base64 认证片段。
    [GeneratedRegex(
        @"(?<prefix>\b(?:Authorization\s*:\s*)?(?:Basic|Bearer)\s+)(?<value>[A-Za-z0-9+/=._~-]{4,})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderRegex();

    // 兜底匹配 URI 内嵌账号密码（如 http://user:secret@host 或 postgres://user:secret@host）。
    [GeneratedRegex(
        @"(?<prefix>://[^/\s:@]+:)(?<value>[^/\s@]+)(?<suffix>@)",
        RegexOptions.CultureInvariant)]
    private static partial Regex UriCredentialRegex();

    /// <summary>
    /// 将诊断文本中可能出现的敏感密钥子串、连接串密码键值对、认证头与 URI 凭据替换为固定脱敏掩码，并截断超长诊断输出。
    /// </summary>
    /// <param name="message">原始错误或诊断文本。</param>
    /// <param name="maxLength">最大保留字符数（默认 8192 字符，对齐 Doris ErrorURL 8KB 摘要上限）。</param>
    /// <param name="secrets">需要在文本中擦除的敏感明文集合。</param>
    /// <returns>已完成脱敏与长度截断的安全文本。</returns>
    public static string? Redact(string? message, int maxLength = 8192, params ReadOnlySpan<string?> secrets)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message;
        }

        string sanitized = message;
        foreach (string? secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                sanitized = sanitized.Replace(
                    secret,
                    DataProtectionCredentialProtector.DefaultMask,
                    StringComparison.Ordinal);
            }
        }

        // 即使调用方（如全局异常中间件）无法传入具体明文密码，也通过通用模式兜底擦除连接串密码、Basic/Bearer 凭据与 URI 口令。
        sanitized = ConnectionSecretPairRegex().Replace(
            sanitized,
            m => $"{m.Groups["prefix"].Value}{DataProtectionCredentialProtector.DefaultMask}");

        sanitized = AuthorizationHeaderRegex().Replace(
            sanitized,
            m => $"{m.Groups["prefix"].Value}{DataProtectionCredentialProtector.DefaultMask}");

        sanitized = UriCredentialRegex().Replace(
            sanitized,
            m => $"{m.Groups["prefix"].Value}{DataProtectionCredentialProtector.DefaultMask}{m.Groups["suffix"].Value}");

        if (sanitized.Length > maxLength)
        {
            sanitized = string.Concat(sanitized.AsSpan(0, maxLength), "...[truncated]");
        }

        return sanitized;
    }
}
