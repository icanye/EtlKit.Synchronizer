using System.Text.RegularExpressions;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Infrastructure.Security;

/// <summary>
/// 无状态的环境变量占位符解析器，负责将 <c>${VAR_NAME}</c> 替换为指定 <see cref="EnvironmentProfile"/> 中的变量值。
/// </summary>
public sealed partial class EnvironmentInterpolator : IEnvironmentInterpolator
{
    [GeneratedRegex(@"\$\{(?<name>[^}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidVariableNameRegex();

    /// <summary>
    /// 将模板字符串中的所有 <c>${VAR_NAME}</c> 占位符按目标环境的变量字典进行替换。
    /// </summary>
    /// <param name="template">可能包含 <c>${VAR_NAME}</c> 占位符的原始配置字符串。</param>
    /// <param name="env">当前生效的运行环境配置。</param>
    /// <returns>完成变量替换后的字符串；若模板为 <see langword="null"/> 则原样返回 <see langword="null"/>。</returns>
    /// <exception cref="InvalidOperationException">当存在非法变量名或环境配置中缺失所需变量时抛出。</exception>
    public string? Interpolate(string? template, EnvironmentProfile? env)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("${", StringComparison.Ordinal))
        {
            return template;
        }

        // 先检测是否存在未闭合的 "${"，避免前端误输半边花括号导致带占位符的脏主机名直达底层驱动。
        if (HasUnclosedPlaceholder(template))
        {
            throw new InvalidOperationException(
                $"Unclosed environment variable placeholder detected in template '{template}'.");
        }

        var missingVariables = new List<string>();

        string resolved = PlaceholderRegex().Replace(template, match =>
        {
            string rawName = match.Groups["name"].Value.Trim();
            if (!ValidVariableNameRegex().IsMatch(rawName))
            {
                throw new InvalidOperationException(
                    $"Invalid environment variable placeholder '${{{rawName}}}'. Variable names must match [A-Za-z_][A-Za-z0-9_]*.");
            }

            if (env?.Variables is not null && env.Variables.TryGetValue(rawName, out string? value))
            {
                return value;
            }

            if (!missingVariables.Contains(rawName, StringComparer.OrdinalIgnoreCase))
            {
                missingVariables.Add(rawName);
            }

            return match.Value;
        });

        if (missingVariables.Count > 0)
        {
            string envLabel = env?.Key ?? "<none>";
            string missingJoined = string.Join(", ", missingVariables.Select(v => $"${{{v}}}"));
            throw new InvalidOperationException(
                $"Missing required environment variable(s) [{missingJoined}] in environment '{envLabel}'.");
        }

        return resolved;
    }

    /// <summary>
    /// 检查模板中是否存在未闭合的 <c>${</c> 片段。
    /// </summary>
    private static bool HasUnclosedPlaceholder(string template)
    {
        int index = 0;
        while ((index = template.IndexOf("${", index, StringComparison.Ordinal)) >= 0)
        {
            int closeIndex = template.IndexOf('}', index + 2);
            if (closeIndex < 0)
            {
                return true;
            }

            index = closeIndex + 1;
        }

        return false;
    }
}
