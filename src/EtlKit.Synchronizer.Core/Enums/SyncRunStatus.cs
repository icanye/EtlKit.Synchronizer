using System.Text.Json.Serialization;

namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 同步作业运行记录（<c>SyncRun</c>）或单表运行日志（<c>SyncTableRunLog</c>）的生命周期状态。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SyncRunStatus
{
    /// <summary>已入队等待执行槽位。</summary>
    Queued = 0,

    /// <summary>正在执行表结构同步或流式批次读写。</summary>
    Running = 1,

    /// <summary>所有启用的表同步任务均无错误完成。</summary>
    Succeeded = 2,

    /// <summary>部分成功：至少有一张表成功且至少有一张表失败。</summary>
    PartiallyFailed = 3,

    /// <summary>因不可重试错误或重试耗尽导致执行失败终止。</summary>
    Failed = 4,

    /// <summary>应用户取消请求或宿主停机信号主动协同取消。</summary>
    Cancelled = 5
}
