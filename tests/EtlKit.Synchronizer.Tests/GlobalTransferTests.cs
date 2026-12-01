using System.Security.Cryptography;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Transfer;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 全局导入导出核心单元测试：
/// 覆盖 PBKDF2-SHA256 + AES-256-GCM 口令信封加解密、错误口令拦截以及导出包默认版本与模型约束。
/// </summary>
public sealed class GlobalTransferTests
{
    [Fact]
    public void TransferPassphraseCrypto_RoundTrip_EncryptsAndDecrypts()
    {
        const string secret = "P@ssw0rd!SqlServer#2026";
        const string passphrase = "ExportSecretPassphrase123!";

        string envelope = TransferPassphraseCrypto.Encrypt(secret, passphrase);
        Assert.StartsWith("enc:v1:", envelope);
        Assert.DoesNotContain(secret, envelope);

        string decrypted = TransferPassphraseCrypto.Decrypt(envelope, passphrase);
        Assert.Equal(secret, decrypted);
    }

    [Fact]
    public void TransferPassphraseCrypto_WrongPassphrase_ThrowsCryptographicException()
    {
        string envelope = TransferPassphraseCrypto.Encrypt("db-secret-01", "CorrectPassphrase123");
        Assert.Throws<CryptographicException>(() =>
            TransferPassphraseCrypto.Decrypt(envelope, "WrongPassphrase999"));
    }

    [Fact]
    public void TransferPassphraseCrypto_ShortPassphrase_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            TransferPassphraseCrypto.Encrypt("db-secret-01", "short"));
    }

    [Fact]
    public void TransferBundle_DefaultValues_MatchBackwardCompatibilityExpectations()
    {
        var bundle = new TransferBundle();
        Assert.Equal(TransferBundle.CurrentFormatVersion, bundle.FormatVersion);
        Assert.Equal(TransferSecretMode.Omit, bundle.SecretMode);
        Assert.Empty(bundle.Environments);
        Assert.Empty(bundle.Users);
        Assert.Empty(bundle.DataSources);
        Assert.Empty(bundle.Jobs);
        Assert.Empty(bundle.JobGrants);
    }
}
