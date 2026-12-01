using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Infrastructure.Transfer;

/// <summary>
/// 全局配置导出包整包二次加密信封编解码器：
/// 在 <see cref="TransferSecretMode.PassphraseEncrypted"/> 模式下，将所有导出模块数据（含用户密码哈希与数据源密码）
/// 整体序列化后通过导出保护口令（PBKDF2-SHA256 + AES-256-GCM）加密写入 <see cref="TransferBundle.EncryptedPayload"/>，
/// 外层仅保留各模块条数摘要 <see cref="TransferBundle.PayloadCounts"/>，确保静态导出文件零明文与零哈希暴露。
/// 同时完整兼容无密码导出（<see cref="TransferSecretMode.Omit"/>）与 v1 逐数据源加密旧包。
/// </summary>
internal static class TransferBundleEnvelopeCodec
{
    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 使用导出保护口令对导出包数据体执行整包二次加密，并清空外层明文模块列表。
    /// </summary>
    /// <param name="bundle">已填充各模块数据的导出包对象（将被原地封箱）。</param>
    /// <param name="dataSourcePlaintextSecrets">按数据源列表下标索引的数据源明文密码集合（仅封装在整包密文内部）。</param>
    /// <param name="passphrase">用户导出时输入的保护口令。</param>
    public static void Seal(
        TransferBundle bundle,
        Dictionary<int, string> dataSourcePlaintextSecrets,
        string passphrase)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(dataSourcePlaintextSecrets);
        TransferPassphraseCrypto.ValidatePassphrase(passphrase);

        var payload = new EncryptedBundlePayload
        {
            Environments = bundle.Environments,
            Users = bundle.Users,
            DataSources = bundle.DataSources,
            Jobs = bundle.Jobs,
            JobGrants = bundle.JobGrants,
            DataSourceSecrets = dataSourcePlaintextSecrets
        };

        // 整包数据一次性走 PBKDF2-SHA256 + AES-256-GCM 认证加密，避免多数据源重复派生密钥的性能开销，
        // 同时将用户密码哈希、数据库连接凭据、环境敏感变量与 SQL 定义全部纳入密文保护。
        string payloadJson = JsonSerializer.Serialize(payload, PayloadJsonOptions);
        bundle.EncryptedPayload = TransferPassphraseCrypto.Encrypt(payloadJson, passphrase);
        bundle.PayloadCounts = new TransferBundlePayloadCounts
        {
            Environments = bundle.Environments.Count,
            Users = bundle.Users.Count,
            DataSources = bundle.DataSources.Count,
            Jobs = bundle.Jobs.Count,
            JobGrants = bundle.JobGrants.Count
        };

        // 清空外层明文集合，确保导出的 JSON 文件不泄漏任何业务表名、账号、哈希或连接参数。
        bundle.Environments = [];
        bundle.Users = [];
        bundle.DataSources = [];
        bundle.Jobs = [];
        bundle.JobGrants = [];
    }

    /// <summary>
    /// 解密 v2 整包二次加密载荷，还原内存态各模块数据与数据源密码字典。
    /// </summary>
    /// <param name="bundle">包含 <see cref="TransferBundle.EncryptedPayload"/> 的导出包。</param>
    /// <param name="passphrase">用户输入用于解密的保护口令。</param>
    /// <returns>解密还原后的内存态载荷对象。</returns>
    public static ResolvedTransferPayload Unseal(TransferBundle bundle, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (!bundle.HasEncryptedPayload)
        {
            throw new CryptographicException("导出包未包含整包加密载荷。");
        }

        string payloadJson = TransferPassphraseCrypto.Decrypt(bundle.EncryptedPayload!, passphrase);

        EncryptedBundlePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<EncryptedBundlePayload>(payloadJson, PayloadJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new CryptographicException("加密载荷内容已损坏，无法解析为有效的配置数据。", ex);
        }

        if (payload is null)
        {
            throw new CryptographicException("加密载荷解密结果为空，文件可能已损坏。");
        }

        return new ResolvedTransferPayload(
            payload.Environments ?? [],
            payload.Users ?? [],
            payload.DataSources ?? [],
            payload.Jobs ?? [],
            payload.JobGrants ?? [],
            payload.DataSourceSecrets ?? []);
    }

    /// <summary>
    /// 判断当前导入请求是否必须提供保护口令（v2 整包加密无论勾选哪个模块均必须提供口令；v1 仅勾选数据源且含旧凭据信封时需要）。
    /// </summary>
    public static bool RequiresPassphrase(TransferBundle bundle, TransferSelection selection)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(selection);

        if (bundle.HasEncryptedPayload)
        {
            return true;
        }

        return selection.IncludeDataSources &&
               bundle.SecretMode == TransferSecretMode.PassphraseEncrypted &&
               bundle.DataSources.Any(d => !string.IsNullOrEmpty(d.ProtectedPasswordEnvelope));
    }

    /// <summary>
    /// 读取外层可感知的模块总数摘要（v2 整包加密优先取 <see cref="TransferBundle.PayloadCounts"/>，其余取顶层集合长度）。
    /// </summary>
    public static TransferBundlePayloadCounts GetOuterCounts(TransferBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        if (bundle.HasEncryptedPayload && bundle.PayloadCounts is not null)
        {
            return bundle.PayloadCounts;
        }

        return new TransferBundlePayloadCounts
        {
            Environments = bundle.Environments.Count,
            Users = bundle.Users.Count,
            DataSources = bundle.DataSources.Count,
            Jobs = bundle.Jobs.Count,
            JobGrants = bundle.JobGrants.Count
        };
    }

    /// <summary>
    /// 整包加密信封内部载荷结构（绝不作为明文 DTO 暴露至 OpenAPI）。
    /// </summary>
    private sealed class EncryptedBundlePayload
    {
        public List<TransferEnvironmentItem>? Environments { get; set; }
        public List<TransferUserItem>? Users { get; set; }
        public List<TransferDataSourceItem>? DataSources { get; set; }
        public List<TransferJobItem>? Jobs { get; set; }
        public List<TransferJobGrantItem>? JobGrants { get; set; }
        public Dictionary<int, string>? DataSourceSecrets { get; set; }
    }
}

/// <summary>
/// 经解包或直读还原后的内存态导出包载荷，供预检与单事务导入统一消费。
/// </summary>
internal sealed record ResolvedTransferPayload(
    List<TransferEnvironmentItem> Environments,
    List<TransferUserItem> Users,
    List<TransferDataSourceItem> DataSources,
    List<TransferJobItem> Jobs,
    List<TransferJobGrantItem> JobGrants,
    Dictionary<int, string> DecryptedDataSourcePasswords);
