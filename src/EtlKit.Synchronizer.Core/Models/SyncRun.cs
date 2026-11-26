using EtlKit.Synchronizer.Core.Enums;

namespace EtlKit.Synchronizer.Core.Models;

/// <summary>
/// 单次触发执行 <see cref="SyncJob"/> 的作业级运行历史与汇总指标记录。
/// </summary>
public sealed class SyncRun
{
    /// <summary>本次作业运行的唯一主键标识。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>关联的同步作业 <see cref="SyncJob.Id"/>。</summary>
    public Guid SyncJobId { get; set; }

    /// <summary>触发时刻记录的作业名称快照。</summary>
    public string JobNameSnapshot { get; set; } = string.Empty;

    /// <summary>本次运行实际用于变量插值的环境键（<see cref="EnvironmentProfile.Key"/>）。</summary>
    public string EnvironmentKey { get; set; } = "Dev";

    /// <summary>触发来源标识（如 <c>Manual</c> 手动触发、<c>Schedule</c> Cron 定时触发、<c>Retry</c> 重试）。</summary>
    public string TriggerSource { get; set; } = "Manual";

    /// <summary>作业运行的整体生命周期状态。</summary>
    public SyncRunStatus Status { get; set; } = SyncRunStatus.Queued;

    /// <summary>本次运行纳入调度的启用表任务总数。</summary>
    public int TotalTables { get; set; }

    /// <summary>执行成功的表任务数量。</summary>
    public int SucceededTables { get; set; }

    /// <summary>执行失败的表任务数量。</summary>
    public int FailedTables { get; set; }

    /// <summary>所有表任务累计读取的总行数。</summary>
    public long RowsRead { get; set; }

    /// <summary>所有表任务累计写入的总行数。</summary>
    public long RowsWritten { get; set; }

    /// <summary>所有表任务累计处理的微批次总数。</summary>
    public int BatchesProcessed { get; set; }

    /// <summary>运行记录入队创建时间（UTC）。</summary>
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>运行实际开始执行时间（UTC）。</summary>
    public DateTime? StartedAtUtc { get; set; }

    /// <summary>运行进入终态（成功/失败/取消）的完成时间（UTC）。</summary>
    public DateTime? FinishedAtUtc { get; set; }

    /// <summary>最近一次批次进度上报刷新的心跳时间（UTC）。</summary>
    public DateTime? LastHeartbeatUtc { get; set; }

    /// <summary>当存在表同步失败时的顶层错误摘要。</summary>
    public string? ErrorSummary { get; set; }

    /// <summary>经过脱敏处理的运行级诊断摘要（严禁包含明文密码或含密连接串）。</summary>
    public string? DiagnosticExcerpt { get; set; }

    /// <summary>隶属于本次作业运行的逐表执行明细日志列表。</summary>
    public List<SyncTableRunLog> TableLogs { get; set; } = [];
}

/// <summary>
/// 单次 <see cref="SyncRun"/> 内某一张表任务（<see cref="SyncTableTask"/>）的细粒度读写计数、水位线推进、自增序列重置及诊断日志记录。
/// </summary>
public sealed class SyncTableRunLog
{
    /// <summary>表运行日志的唯一主键标识。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>所属父级作业运行 <see cref="SyncRun.Id"/>。</summary>
    public Guid SyncRunId { get; set; }

    /// <summary>所属同步作业 <see cref="SyncJob.Id"/>。</summary>
    public Guid SyncJobId { get; set; }

    /// <summary>对应的表任务定义 <see cref="SyncTableTask.Id"/>。</summary>
    public Guid SyncTableTaskId { get; set; }

    /// <summary>本次运行生效的环境键。</summary>
    public string EnvironmentKey { get; set; } = "Dev";

    /// <summary>继承自父级 <see cref="SyncRun.TriggerSource"/> 的触发来源标识。</summary>
    public string TriggerSource { get; set; } = "Manual";

    /// <summary>该表任务所属的执行阶段编号。</summary>
    public int ExecutionStage { get; set; } = 1;

    /// <summary>用于前端监控展示的源表限定名称。</summary>
    public string SourceTable { get; set; } = string.Empty;

    /// <summary>用于前端监控展示的目标表限定名称。</summary>
    public string TargetTable { get; set; } = string.Empty;

    /// <summary>本次执行的同步写入模式。</summary>
    public SyncMode SyncMode { get; set; }

    /// <summary>该表任务的当前执行状态。</summary>
    public SyncRunStatus Status { get; set; } = SyncRunStatus.Queued;

    /// <summary>从 1 开始的执行尝试次数（发生 Polly 瞬态重试时递增）。</summary>
    public int AttemptCount { get; set; } = 1;

    /// <summary>从源表提取的行数。</summary>
    public long RowsRead { get; set; }

    /// <summary>成功提交至目标表的行数。</summary>
    public long RowsWritten { get; set; }

    /// <summary>已处理的 <see cref="RowBatch"/> 微批次数。</summary>
    public int BatchesProcessed { get; set; }

    /// <summary>全表完成后记录的新增量水位线值（若启用了水位线增量）。</summary>
    public string? NewWatermarkValue { get; set; }

    /// <summary>同步完成后目标表自增序列校准到的高水位值（若适用）。</summary>
    public long? AutoIncrementReseededTo { get; set; }

    /// <summary>单表任务开始时间（UTC）。</summary>
    public DateTime? StartedAtUtc { get; set; }

    /// <summary>单表任务结束时间（UTC）。</summary>
    public DateTime? FinishedAtUtc { get; set; }

    /// <summary>最近一次批次写入刷新的心跳时间（UTC）。</summary>
    public DateTime? LastHeartbeatUtc { get; set; }

    /// <summary>表任务失败时的简明错误原因。</summary>
    public string? ErrorSummary { get; set; }

    /// <summary>脱敏后的详细诊断摘要（如自适应回退说明或 Doris <c>ErrorURL</c> 前 8 KB 错误明细）。</summary>
    public string? DiagnosticExcerpt { get; set; }
}
