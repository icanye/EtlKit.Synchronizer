using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 环境变量插值器契约，负责结合当前选中的 <see cref="EnvironmentProfile"/> 解析数据源连接字段与驱动参数中的 <c>${VAR}</c> 占位符。
/// </summary>
public interface IEnvironmentInterpolator
{
    /// <summary>
    /// 使用 <paramref name="env"/> 中的变量字典替换 <paramref name="template"/> 内的所有 <c>${VAR}</c> 占位符。
    /// 若存在未定义的占位符变量，必须抛出 <see cref="InvalidOperationException"/> 快速失败。
    /// </summary>
    /// <param name="template">可能包含 <c>${VAR}</c> 占位符的原始模板字符串。</param>
    /// <param name="env">提供变量字典的运行环境配置。</param>
    /// <returns>完成变量替换后的结果字符串（输入为 <see langword="null"/> 时返回 <see langword="null"/>）。</returns>
    string? Interpolate(string? template, EnvironmentProfile? env);
}
