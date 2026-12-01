using System.Security.Cryptography;
using System.Text;

namespace EtlKit.Synchronizer.Infrastructure.Transfer;

/// <summary>
/// 全局导出包敏感凭据的口令信封加解密工具：
/// 基于 .NET 原生 <c>PBKDF2-SHA256</c>（100,000 次迭代）+ <c>AES-256-GCM</c> 认证加密，
/// 支持将数据源密码安全跨机导出并在导入时通过口令解密后由目标机 <c>ICredentialProtector</c> 重新加密落库。
/// </summary>
public static class TransferPassphraseCrypto
{
    private const string EnvelopePrefix = "enc:v1:";
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 100_000;

    /// <summary>最小允许的导出保护口令长度。</summary>
    public const int MinPassphraseLength = 8;

    /// <summary>使用保护口令将明文凭据加密为可跨机传输的认证密文信封。</summary>
    public static string Encrypt(string plaintext, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ValidatePassphrase(passphrase);

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] key = DeriveKey(passphrase, salt);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] cipherBytes = new byte[plainBytes.Length];
        byte[] tag = new byte[TagSize];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);
            return $"{EnvelopePrefix}{Convert.ToBase64String(salt)}.{Convert.ToBase64String(nonce)}.{Convert.ToBase64String(tag)}.{Convert.ToBase64String(cipherBytes)}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    /// <summary>使用导出保护口令解密认证密文信封；口令错误或信封被篡改时抛出 <see cref="CryptographicException"/>。</summary>
    public static string Decrypt(string envelope, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(envelope) || !envelope.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("无效的加密凭据信封格式。");
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            throw new CryptographicException("导出包包含加密凭据，请输入正确的导出保护口令。");
        }

        string[] parts = envelope[EnvelopePrefix.Length..].Split('.');
        if (parts.Length != 4)
        {
            throw new CryptographicException("加密凭据信封结构损坏。");
        }

        byte[] salt = Convert.FromBase64String(parts[0]);
        byte[] nonce = Convert.FromBase64String(parts[1]);
        byte[] tag = Convert.FromBase64String(parts[2]);
        byte[] cipherBytes = Convert.FromBase64String(parts[3]);
        byte[] key = DeriveKey(passphrase, salt);
        byte[] plainBytes = new byte[cipherBytes.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException("导出保护口令错误或凭据信封已被篡改，解密失败。", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    /// <summary>校验导出保护口令是否满足最小长度要求。</summary>
    public static void ValidatePassphrase(string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < MinPassphraseLength)
        {
            throw new ArgumentException($"导出保护口令长度不能少于 {MinPassphraseLength} 位。", nameof(passphrase));
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
}
