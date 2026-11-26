using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 安全连接串构造卫士契约：强制通过各数据库官方强类型 <c>*ConnectionStringBuilder</c> 与白名单参数构造 ADO.NET 连接串，
/// 彻底阻断原始连接串注入、宿主机本地文件读取劫持与非法凭据路径重定向。
/// </summary>
public interface IConnectionStringGuard
{
    /// <summary>
    /// 根据已解析的连接上下文 <paramref name="ctx"/> 安全构造对应数据库驱动的 ADO.NET 连接字符串。
    /// 必须拦截任何不在该引擎白名单内的 <see cref="DriverProfileOptions.ExtraSafeParameters"/> 键，
    /// 且仅当 <see cref="DriverProfileOptions.TrustedForLocalInfile"/> 为 <see langword="true"/> 时才允许在 MySQL 中开启 <c>AllowLoadLocalInfile</c>。
    /// </summary>
    /// <param name="ctx">已完成变量插值与密码解密的连接上下文。</param>
    /// <returns>经过安全校验的 ADO.NET 连接字符串。</returns>
    string BuildSafeConnectionString(ResolvedConnectionContext ctx);
}
