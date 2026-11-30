using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 支持全量及增量互导的数据源与目标数据库引擎类型。
/// 同时作为 <c>Microsoft.Extensions.DependencyInjection</c> 键控适配器注册的服务键（Service Key）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DbEngine
{
    /// <summary>Microsoft SQL Server（基于 <c>Microsoft.Data.SqlClient</c> 驱动）。</summary>
    SqlServer = 0,

    /// <summary>MySQL / MariaDB（基于 <c>MySqlConnector</c> 驱动）。</summary>
    MySql = 1,

    /// <summary>Apache Doris（通过 MySQL 协议执行元数据探查/DDL/读取，通过 HTTP Stream Load 执行高吞吐批量写入）。</summary>
    Doris = 2,

    /// <summary>Oracle Database 12.2+（基于 <c>Oracle.ManagedDataAccess.Core</c> 驱动）。</summary>
    Oracle = 3,

    /// <summary>PostgreSQL（基于 <c>Npgsql</c> 驱动）。</summary>
    Postgres = 4,

    /// <summary>HTTP/REST API 接口数据源（仅支持作为同步源端，支持同步前认证、分页拉取、深度节点解析与二维数组一维化展平）。</summary>
    HttpApi = 5
}
