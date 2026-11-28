using System.Security.Cryptography;
using EtlKit.Synchronizer.Core.Abstractions;
using Microsoft.AspNetCore.DataProtection;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 基于 ASP.NET Core DataProtection 持久化密钥环实现的数据库凭据加解密与脱敏器。
/// </summary>
public sealed class DataProtectionCredentialProtector : ICredentialProtector
{
    /// <summary>
    /// 凭据加密用途隔离标识，确保不同子系统的密文不可交叉解密。
    /// </summary>
    public const string ProtectorPurpose = "EtlKit.Synchronizer.Credentials.v1";

    /// <summary>
    /// 统一返回给前端和日志的非可逆脱敏掩码字符串。
    /// </summary>
    public const string DefaultMask = "******";

    private readonly IDataProtector _protector;

    /// <summary>
    /// 初始化 <see cref="DataProtectionCredentialProtector"/> 实例。
    /// </summary>
    /// <param name="dataProtectionProvider">ASP.NET Core 数据保护提供程序。</param>
    public DataProtectionCredentialProtector(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
    }

    /// <summary>
    /// 将明文敏感凭据加密为带完整性校验的密文载荷。
    /// </summary>
    /// <param name="plainText">待加密的明文密码。</param>
    /// <returns>受保护的密文字符串；若输入为空字符串则返回空字符串。</returns>
    public string Protect(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        if (plainText.Length == 0)
        {
            return string.Empty;
        }

        return _protector.Protect(plainText);
    }

    /// <summary>
    /// 将持久化密文还原为内存态明文密码，仅供连接构造器瞬时消费。
    /// </summary>
    /// <param name="cipherText">加密存储的密文字符串。</param>
    /// <returns>解密后的原始明文密码；若输入为空字符串则返回空字符串。</returns>
    public string Unprotect(string cipherText)
    {
        ArgumentNullException.ThrowIfNull(cipherText);
        if (cipherText.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return _protector.Unprotect(cipherText);
        }
        catch (CryptographicException ex)
        {
            // 将底层晦涩的密钥未找到/验签失败异常转换为带恢复指引的语义化异常，防止 API 层仅返回模糊 500。
            throw new CredentialDecryptionException(ex);
        }
    }

    /// <summary>
    /// 对任意明文或密文凭据进行单向脱敏展示，践行只写凭据（Write-Only Secrets）安全护栏。
    /// </summary>
    /// <param name="secretOrCipherText">原始明文或加密后的密文。</param>
    /// <returns>当存在凭据时返回固定掩码 <c>"******"</c>，未设置时返回空字符串。</returns>
    public string Mask(string? secretOrCipherText)
    {
        // 只写脱敏原因：无论数据库存储的密文长度如何，统一返回固定 6 位星号掩码，防止通过掩码长度侧信道推测真实密码位数。
        return string.IsNullOrEmpty(secretOrCipherText) ? string.Empty : DefaultMask;
    }
}
