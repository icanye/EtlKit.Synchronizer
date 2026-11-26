using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EtlKit.Synchronizer.Infrastructure.Persistence;

/// <summary>
/// SQLite 连接打开拦截器：在每次物理连接打开时设置繁忙等待超时与外键约束。
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    /// <summary>
    /// 同步打开连接后设置连接级 PRAGMA 参数。
    /// </summary>
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyConnectionPragmas(connection);
        base.ConnectionOpened(connection, eventData);
    }

    /// <summary>
    /// 异步打开连接后设置连接级 PRAGMA 参数。
    /// </summary>
    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyConnectionPragmasAsync(connection, cancellationToken);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    private static void ApplyConnectionPragmas(DbConnection connection)
    {
        if (!IsSqliteConnection(connection))
        {
            return;
        }

        // SQLite 的 journal_mode=WAL 持久化在库文件头中，但 busy_timeout 与 foreign_keys 属于连接级会话状态；
        // 并行多表同步通过 IDbContextFactory 获取新连接刷新心跳时，必须在每个连接上设置 busy_timeout=5000 防止 SQLITE_BUSY 锁冲突。
        using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
    }

    private static async Task ApplyConnectionPragmasAsync(DbConnection connection, CancellationToken ct)
    {
        if (!IsSqliteConnection(connection))
        {
            return;
        }

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static bool IsSqliteConnection(DbConnection connection) =>
        connection.GetType().Name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
}
