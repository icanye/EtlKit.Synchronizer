using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 源数据库流式批次读取器契约：使用单向游标、参数化水位线与双阈值（行数 + 字节上限）定界切分 <see cref="RowBatch"/>。
/// 在 DI 容器中按 <see cref="DbEngine"/> 注册为无状态键控单例。
/// </summary>
public interface IDbSourceReader
{
    /// <summary>当前读取器负责的源数据库引擎类型。</summary>
    DbEngine Engine { get; }

    /// <summary>
    /// 按 <paramref name="task"/> 的批次行数、内存字节上限、列映射及水位线条件，从 <paramref name="source"/> 异步流式拉取 <see cref="RowBatch"/> 序列。
    /// </summary>
    /// <param name="source">源库安全连接上下文。</param>
    /// <param name="task">当前表同步任务配置。</param>
    /// <param name="sourceSchema">源表结构元数据。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>按序产出的有界微批次异步流。</returns>
    IAsyncEnumerable<RowBatch> ReadBatchesAsync(
        ResolvedConnectionContext source,
        SyncTableTask task,
        TableSchema sourceSchema,
        CancellationToken ct = default);
}
