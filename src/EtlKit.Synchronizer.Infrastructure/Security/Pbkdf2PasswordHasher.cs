using System.Security.Cryptography;
using System.Text;
using EtlKit.Synchronizer.Core.Abstractions;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 基于原生 .NET <see cref="Rfc2898DeriveBytes"/> PBKDF2（SHA-256）的加盐密码哈希实现，
/// 使用恒定时间比对（<see cref="CryptographicOperations.FixedTimeEquals"/>）抵御时序侧信道攻击。
/// </summary>
public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    /// <summary>
    /// 当前编码格式版本前缀。
    /// </summary>
    public const string CurrentVersion = "v1";

    /// <summary>
    /// 默认 PBKDF2 迭代次数（100,000 次，满足生产抗离线暴力破解强度要求）。
    /// </summary>
    public const int DefaultIterations = 100_000;

    /// <summary>
    /// 最小允许验证的迭代次数下限，拒绝降级弱哈希。
    /// </summary>
    private const int MinAllowedIterations = 100_000;

    /// <summary>
    /// 最大允许验证的迭代次数上限，防止篡改哈希导致 CPU DoS。
    /// </summary>
    private const int MaxAllowedIterations = 10_000_000;

    /// <summary>
    /// 随机盐字节长度（16 字节 / 128 位）。
    /// </summary>
    public const int SaltByteLength = 16;

    /// <summary>
    /// 派生摘要字节长度（32 字节 / 256 位）。
    /// </summary>
    public const int HashByteLength = 32;

    // 预生成固定占位哈希：当登录用户名不存在时执行一次等耗时校验，平衡响应时间以降低用户名枚举风险。
    private static readonly string DummyVerificationHash =
        $"v1${DefaultIterations}${Convert.ToBase64String(new byte[SaltByteLength])}${Convert.ToBase64String(new byte[HashByteLength])}";

    /// <inheritdoc />
    public string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        byte[] salt = RandomNumberGenerator.GetBytes(SaltByteLength);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            HashByteLength);

        return $"{CurrentVersion}${DefaultIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <inheritdoc />
    public bool VerifyPassword(string password, string passwordHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(passwordHash))
        {
            return false;
        }

        string[] parts = passwordHash.Split('$', StringSplitOptions.None);
        if (parts.Length != 4 || !string.Equals(parts[0], CurrentVersion, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], out int iterations) ||
            iterations is < MinAllowedIterations or > MaxAllowedIterations)
        {
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expectedHash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length < SaltByteLength || expectedHash.Length != HashByteLength)
        {
            return false;
        }

        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        // 必须使用恒定时间字节比对，避免提前返回暴露逐字节匹配耗时差异。
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    /// <summary>
    /// 对不存在账号的登录请求执行一次等计算量 PBKDF2 占位校验，缓解基于耗时的用户名枚举攻击。
    /// </summary>
    /// <param name="password">请求提交的密码文本。</param>
    public void PerformDummyVerification(string password)
    {
        _ = VerifyPassword(string.IsNullOrEmpty(password) ? "dummy_password_placeholder" : password, DummyVerificationHash);
    }
}
