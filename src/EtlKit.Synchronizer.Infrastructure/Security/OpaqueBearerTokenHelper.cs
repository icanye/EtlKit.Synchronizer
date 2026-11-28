using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 不透明 Bearer Token 生成、SHA-256 摘要哈希及账号/密码基础规则辅助类。
/// </summary>
public static partial class OpaqueBearerTokenHelper
{
    /// <summary>
    /// 不透明 Bearer Token 的原始随机熵字节数（32 字节 = 256 位密码学随机强度）。
    /// </summary>
    public const int TokenEntropyByteLength = 32;

    /// <summary>
    /// 密码最小允许字符长度。
    /// </summary>
    public const int MinPasswordLength = 8;

    /// <summary>
    /// 密码最大允许字符长度。
    /// </summary>
    public const int MaxPasswordLength = 128;

    /// <summary>
    /// 展示名称最大允许字符长度。
    /// </summary>
    public const int MaxDisplayNameLength = 128;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{3,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameRegex();

    /// <summary>
    /// 生成 256 位密码学随机熵的 URL 安全 Base64Url 不透明 Bearer Token 明文（仅签发瞬间返回给客户端，绝不落盘）。
    /// </summary>
    /// <returns>不透明 Bearer Token 明文。</returns>
    public static string GenerateRawToken()
    {
        byte[] randomBytes = RandomNumberGenerator.GetBytes(TokenEntropyByteLength);
        return Base64Url.EncodeToString(randomBytes);
    }

    /// <summary>
    /// 计算不透明 Bearer Token 的 SHA-256 小写十六进制摘要，用于存入 <c>AuthSessions.TokenHash</c> 并安全查表。
    /// </summary>
    /// <param name="rawToken">请求头携带的明文 Bearer Token。</param>
    /// <returns>64 位小写十六进制 SHA-256 摘要字符串。</returns>
    public static string ComputeTokenHash(string rawToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// 归一化用户名（去除首尾空白并转小写），用于大小写不敏感唯一性校验与查询。
    /// </summary>
    /// <param name="username">原始用户名。</param>
    /// <returns>归一化小写用户名。</returns>
    public static string NormalizeUsername(string username) =>
        (username ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// 校验用户名是否满足 <c>^[A-Za-z0-9._-]{3,64}$</c> 格式约束。
    /// </summary>
    /// <param name="username">待校验用户名。</param>
    /// <returns>合法返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool IsValidUsername(string? username) =>
        !string.IsNullOrWhiteSpace(username) && UsernameRegex().IsMatch(username.Trim());

    /// <summary>
    /// 校验明文密码是否满足长度 <c>8..128</c> 字符的安全基线要求。
    /// </summary>
    /// <param name="password">待校验明文密码。</param>
    /// <returns>合法返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool IsValidPassword(string? password) =>
        password is { Length: >= MinPasswordLength and <= MaxPasswordLength };
}
