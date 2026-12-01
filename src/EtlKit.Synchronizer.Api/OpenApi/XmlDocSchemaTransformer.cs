using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi.Models;

namespace EtlKit.Synchronizer.Api.OpenApi;

/// <summary>
/// OpenAPI v1 Schema XML 文档注释注入器（适配 .NET 9 <c>Microsoft.AspNetCore.OpenApi</c> + Scalar）：
/// 启动时一次性加载输出目录中的 <c>EtlKit.Synchronizer.*.xml</c> 文档注释文件，
/// 自动为所有模型类（<c>T:</c>）、属性（<c>P:</c>）及枚举值（<c>F:</c>）填充中文 <c>description</c>，
/// 使 Scalar 的模型面板与接口请求/响应字段完整展示中文说明。
/// </summary>
internal sealed partial class XmlDocSchemaTransformer : IOpenApiSchemaTransformer
{
    private readonly Dictionary<string, string> _summaries;

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    /// <summary>
    /// 初始化 <see cref="XmlDocSchemaTransformer"/> 实例并从程序运行目录加载项目 XML 文档注释。
    /// </summary>
    /// <param name="baseDirectory">可选的 XML 注释所在目录（默认使用 <see cref="AppContext.BaseDirectory"/>）。</param>
    public XmlDocSchemaTransformer(string? baseDirectory = null)
    {
        _summaries = LoadXmlSummaries(baseDirectory ?? AppContext.BaseDirectory);
    }

    /// <inheritdoc />
    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (_summaries.Count == 0)
        {
            return Task.CompletedTask;
        }

        // 1. 优先为属性 Schema 注入属性级 XML <summary>（例如 ApiFieldMapping.sourcePath）
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo propInfo)
        {
            string? propSummary = FindPropertySummary(propInfo);
            if (!string.IsNullOrWhiteSpace(propSummary) && string.IsNullOrWhiteSpace(schema.Description))
            {
                schema.Description = propSummary;
            }

            return Task.CompletedTask;
        }

        // 2. 为独立模型类型与枚举 Schema 注入类型级 <summary>（枚举同时附带全部枚举项中文说明）
        Type? rawType = context.JsonTypeInfo?.Type;
        if (rawType is null)
        {
            return Task.CompletedTask;
        }

        Type targetType = Nullable.GetUnderlyingType(rawType) ?? rawType;
        string? typeSummary = FindTypeSummary(targetType);

        if (targetType.IsEnum)
        {
            string enumDesc = BuildEnumDescription(targetType, typeSummary);
            if (!string.IsNullOrWhiteSpace(enumDesc))
            {
                schema.Description = enumDesc;
            }
        }
        else if (!string.IsNullOrWhiteSpace(typeSummary) && string.IsNullOrWhiteSpace(schema.Description))
        {
            schema.Description = typeSummary;
        }

        return Task.CompletedTask;
    }

    private string? FindTypeSummary(Type type)
    {
        string? xmlName = FormatXmlTypeName(type);
        return xmlName is not null && _summaries.TryGetValue($"T:{xmlName}", out string? summary)
            ? summary
            : null;
    }

    private string? FindPropertySummary(PropertyInfo prop)
    {
        // 沿声明类型及继承链逐级查找（支持 UpsertDataSourceRequest 子类继承属性）
        for (Type? current = prop.DeclaringType; current is not null && current != typeof(object); current = current.BaseType)
        {
            string? xmlType = FormatXmlTypeName(current);
            if (xmlType is not null && _summaries.TryGetValue($"P:{xmlType}.{prop.Name}", out string? summary))
            {
                return summary;
            }
        }

        return null;
    }

    private string BuildEnumDescription(Type enumType, string? typeSummary)
    {
        string? xmlType = FormatXmlTypeName(enumType);
        if (xmlType is null)
        {
            return typeSummary ?? string.Empty;
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(typeSummary))
        {
            sb.Append(typeSummary);
        }

        string[] names = Enum.GetNames(enumType);
        bool appendedHeader = false;
        foreach (string name in names)
        {
            if (_summaries.TryGetValue($"F:{xmlType}.{name}", out string? fieldSummary) &&
                !string.IsNullOrWhiteSpace(fieldSummary))
            {
                if (!appendedHeader)
                {
                    if (sb.Length > 0)
                    {
                        sb.AppendLine().AppendLine();
                    }

                    appendedHeader = true;
                }

                sb.Append("- `").Append(name).Append("`: ").AppendLine(fieldSummary);
            }
        }

        return sb.ToString().Trim();
    }

    private static string? FormatXmlTypeName(Type type)
    {
        if (type.IsGenericType)
        {
            type = type.GetGenericTypeDefinition();
        }

        return type.FullName?.Replace('+', '.');
    }

    private static Dictionary<string, string> LoadXmlSummaries(string directory)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return map;
        }

        foreach (string xmlPath in Directory.EnumerateFiles(directory, "EtlKit.Synchronizer.*.xml"))
        {
            try
            {
                XDocument doc = XDocument.Load(xmlPath);
                IEnumerable<XElement>? members = doc.Root?.Element("members")?.Elements("member");
                if (members is null)
                {
                    continue;
                }

                foreach (XElement member in members)
                {
                    string? name = member.Attribute("name")?.Value;
                    XElement? summaryEl = member.Element("summary");
                    if (string.IsNullOrWhiteSpace(name) || summaryEl is null)
                    {
                        continue;
                    }

                    string cleaned = CleanSummaryElement(summaryEl);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        map[name] = cleaned;
                    }
                }
            }
            catch
            {
                // 忽略损坏或不可读的 XML 注释文件，避免影响 OpenAPI 文档正常启动
            }
        }

        return map;
    }

    private static string CleanSummaryElement(XElement summaryElement)
    {
        var sb = new StringBuilder();
        AppendNodes(summaryElement.Nodes(), sb);
        return WhitespaceRegex().Replace(sb.ToString(), " ").Trim();
    }

    private static void AppendNodes(IEnumerable<XNode> nodes, StringBuilder sb)
    {
        foreach (XNode node in nodes)
        {
            switch (node)
            {
                case XText text:
                    sb.Append(text.Value);
                    break;

                case XElement el:
                {
                    string tag = el.Name.LocalName;
                    if (string.Equals(tag, "see", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(tag, "seealso", StringComparison.OrdinalIgnoreCase))
                    {
                        string? cref = el.Attribute("cref")?.Value;
                        string? langword = el.Attribute("langword")?.Value;
                        if (!string.IsNullOrWhiteSpace(langword))
                        {
                            sb.Append('`').Append(langword).Append('`');
                        }
                        else if (!string.IsNullOrWhiteSpace(cref))
                        {
                            // 去掉 T:/P:/M:/F: 前缀并取简短类名或属性名，保持中文注释整洁易读
                            string shortRef = cref.Contains(':', StringComparison.Ordinal)
                                ? cref[(cref.IndexOf(':') + 1)..]
                                : cref;
                            int lastDot = shortRef.LastIndexOf('.');
                            sb.Append('`').Append(lastDot >= 0 ? shortRef[(lastDot + 1)..] : shortRef).Append('`');
                        }
                    }
                    else if (string.Equals(tag, "paramref", StringComparison.OrdinalIgnoreCase))
                    {
                        string? paramName = el.Attribute("name")?.Value;
                        if (!string.IsNullOrWhiteSpace(paramName))
                        {
                            sb.Append('`').Append(paramName).Append('`');
                        }
                    }
                    else if (string.Equals(tag, "c", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append('`').Append(el.Value.Trim()).Append('`');
                    }
                    else
                    {
                        AppendNodes(el.Nodes(), sb);
                    }

                    break;
                }
            }
        }
    }
}
