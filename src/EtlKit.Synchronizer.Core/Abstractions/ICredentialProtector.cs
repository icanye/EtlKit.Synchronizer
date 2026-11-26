namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 数据库敏感凭据加解密与脱敏服务契约，确保明文密码绝不落盘存储，也绝不泄露至 API 响应或日志中。
/// </summary>
public interface ICredentialProtector
{
    /// <summary>将明文敏感凭据加密为带完整性校验的密文载荷。</summary>
    /// <param name="plainText">待保护的明文密码或密钥。</param>
    /// <returns>加密后的密文字符串。</returns>
    string Protect(string plainText);

    /// <summary>将受保护的密文载荷解密还原为原始明文凭据。</summary>
    /// <param name="cipherText">持久化存储的加密密文。</param>
    /// <returns>还原后的明文密码。</returns>
    string Unprotect(string cipherText);

    /// <summary>生成不可逆的脱敏掩码展示值（存在凭据时返回固定掩码如 <c>"******"</c>，未配置时返回空字符串）。</summary>
    /// <param name="secretOrCipherText">待判断的密文或敏感字符串。</param>
    /// <returns>安全脱敏后的展示字符串。</returns>
    string Mask(string? secretOrCipherText);
}
