using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Core.Abstractions;

/// <summary>
/// 表结构同步协调器契约：统一编排源端与目标端 <see cref="IDbDialectSchemaProvider"/>，
/// 支持同构无损建表、5x5 异构即时建表、安全增量加列/扩宽演进，以及破坏性变更熔断。
/// </summary>
public interface ISchemaSynchronizer
{
    /// <summary>
    /// 在不修改目标数据库的前提下对比源端与目标端元数据，生成可供前端预览的 <see cref="SchemaSyncPlan"/>（含安全 DDL、阻断项及警告）。
    /// </summary>
    /// <param name="source">源库连接上下文。</param>
    /// <param name="target">目标库连接上下文。</param>
    /// <param name="task">当前表同步任务配置。</param>
    /// <param name="preloadedSourceSchema">可选已预先探查的源表结构（避免重复查询系统目录）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表结构同步评估计划。</returns>
    Task<SchemaSyncPlan> BuildSyncPlanAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema? preloadedSourceSchema = null,
        CancellationToken ct = default);

    /// <summary>
    /// 为 <paramref name="task"/> 生成表结构同步计划，若存在 <see cref="SchemaSyncPlan.BlockingDiffs"/> 则立即抛出异常阻断执行；
    /// 否则在 <paramref name="target"/> 上按序执行策略允许的安全 DDL 并返回最终生效的结构计划。
    /// </summary>
    /// <param name="source">源库连接上下文。</param>
    /// <param name="target">目标库连接上下文。</param>
    /// <param name="task">当前表同步任务配置。</param>
    /// <param name="preloadedSourceSchema">可选已预先探查的源表结构。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>已执行生效的表结构同步计划。</returns>
    Task<SchemaSyncPlan> EnsureTargetSchemaAsync(
        ResolvedConnectionContext source,
        ResolvedConnectionContext target,
        SyncTableTask task,
        TableSchema? preloadedSourceSchema = null,
        CancellationToken ct = default);
}
