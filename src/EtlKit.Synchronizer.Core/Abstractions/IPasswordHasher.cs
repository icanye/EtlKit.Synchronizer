namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 密码单向加盐哈希与恒定时间校验器抽象，禁止明文存储密码或使用易受时序攻击的字符串直接比对。
/// </summary>
public interface IPasswordHasher
{
    /// <summary>
    /// 使用密码学安全随机盐与 PBKDF2-SHA256 算法派生密码存储哈希。
    /// </summary>
    /// <param name="password">明文密码。</param>
    /// <returns>包含算法版本、迭代次数、Base64 盐与摘要的编码哈希字符串。</returns>
    string HashPassword(string password);

    /// <summary>
    /// 以恒定时间安全校验明文密码是否与存储的哈希匹配。
    /// </summary>
    /// <param name="password">待校验的明文密码。</param>
    /// <param name="passwordHash">持久化保存的编码密码哈希。</param>
    /// <returns>匹配返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    bool VerifyPassword(string password, string passwordHash);
}
