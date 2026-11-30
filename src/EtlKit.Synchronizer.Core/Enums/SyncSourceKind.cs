using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 定义单表同步任务（<c>SyncTableTask</c>）的源数据提取方式。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncSourceKind
{
    /// <summary>
    /// 物理源表模式（默认）：直接从源数据库中的指定物理表读取元数据与行数据。
    /// </summary>
    Table = 0,

    /// <summary>
    /// 自定义只读 SQL 模式：基于用户编写的只读 <c>SELECT</c> / <c>WITH</c> 查询结果集自动推断列结构并同步至目标表。
    /// </summary>
    CustomSql = 1,

    /// <summary>
    /// HTTP/REST API 接口模式：从 <see cref="DbEngine.HttpApi"/> 数据源拉取 JSON 接口数据，
    /// 支持同步前认证、分页遍历、URL 参数化函数占位符、深度节点映射与嵌套数组一维化展开。
    /// </summary>
    HttpApi = 2
}
