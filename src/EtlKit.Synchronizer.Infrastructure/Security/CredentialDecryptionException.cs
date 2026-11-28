using System.Security.Cryptography;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 数据源加密凭据解密失败异常：当 ASP.NET Core DataProtection 密钥环缺失、已轮换或与原密文不匹配时抛出，
/// 以便 API 层与运行日志向运维人员提供明确可操作的恢复指引。
/// </summary>
public sealed class CredentialDecryptionException : CryptographicException
{
    /// <summary>
    /// 默认的可诊断错误指引文案（不暴露任何密文片段）。
    /// </summary>
    public const string DefaultGuidanceMessage =
        "无法解密已保存的数据源凭据：当前 DataProtection 密钥环缺失或与加密时不一致。请恢复原密钥目录（如 App_Data/keys）或重新编辑该数据源并重新输入密码。";

    /// <summary>
    /// 初始化 <see cref="CredentialDecryptionException"/> 实例。
    /// </summary>
    /// <param name="innerException">底层 DataProtection 抛出的加密异常。</param>
    public CredentialDecryptionException(Exception innerException)
        : base(DefaultGuidanceMessage, innerException)
    {
    }
}
