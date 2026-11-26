namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 异常消息与诊断摘要敏感凭据擦除工具，防止底层驱动异常意外回显明文密码。
/// </summary>
public static class SecretRedactor
{
    /// <summary>
    /// 将诊断文本中可能出现的敏感密钥子串替换为固定脱敏掩码，并截断超长诊断输出。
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

        if (sanitized.Length > maxLength)
        {
            sanitized = string.Concat(sanitized.AsSpan(0, maxLength), "...[truncated]");
        }

        return sanitized;
    }
}
