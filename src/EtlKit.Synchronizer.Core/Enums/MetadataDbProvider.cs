using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 平台自身元数据存储支持的关系型数据库引擎类型（覆盖 9 张元数据、认证会话与作业授权表）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MetadataDbProvider
{
    /// <summary>嵌入式 SQLite（默认开箱即用，自动启用 WAL 并发模式）。</summary>
    Sqlite = 0,

    /// <summary>PostgreSQL 关系型元数据库（基于 <c>Npgsql.EntityFrameworkCore.PostgreSQL</c>）。</summary>
    Postgres = 1,

    /// <summary>MySQL / MariaDB 关系型元数据库（基于 <c>Pomelo.EntityFrameworkCore.MySql</c>）。</summary>
    MySql = 2,

    /// <summary>Microsoft SQL Server 关系型元数据库（基于 <c>Microsoft.EntityFrameworkCore.SqlServer</c>）。</summary>
    SqlServer = 3,

    /// <summary>Oracle Database 关系型元数据库（基于 <c>Oracle.EntityFrameworkCore</c>）。</summary>
    Oracle = 4
}
