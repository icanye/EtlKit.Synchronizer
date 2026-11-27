/**
 * 全局时间、耗时、千分位数值与字节数格式化工具：
 * 统一兼容后端 JsonIgnoreCondition.WhenWritingNull 省略的 undefined 字段，输出对齐等宽表格的简洁文本。
 */

function pad2(value: number): string {
  return value < 10 ? `0${value}` : String(value);
}

/** 将后端 UTC ISO-8601 字符串格式化为本地时间 YYYY-MM-DD HH:mm:ss */
export function formatDateTime(iso?: string | null, fallback = '—'): string {
  if (!iso) {
    return fallback;
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return fallback;
  }
  const y = date.getFullYear();
  const m = pad2(date.getMonth() + 1);
  const d = pad2(date.getDate());
  const hh = pad2(date.getHours());
  const mm = pad2(date.getMinutes());
  const ss = pad2(date.getSeconds());
  return `${y}-${m}-${d} ${hh}:${mm}:${ss}`;
}

/** 仅展示时分秒（适用于高频心跳时间戳） */
export function formatTimeOnly(iso?: string | null, fallback = '—'): string {
  if (!iso) {
    return fallback;
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return fallback;
  }
  return `${pad2(date.getHours())}:${pad2(date.getMinutes())}:${pad2(date.getSeconds())}`;
}

/** 格式化相对时间（如“刚刚”、“3 分钟前”、“2 小时后”） */
export function formatRelativeTime(iso?: string | null, fallback = '—'): string {
  if (!iso) {
    return fallback;
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return fallback;
  }
  const diffSec = Math.round((date.getTime() - Date.now()) / 1000);
  const absSec = Math.abs(diffSec);
  const suffix = diffSec >= 0 ? '后' : '前';

  if (absSec < 15) {
    return diffSec >= 0 ? '即将' : '刚刚';
  }
  if (absSec < 60) {
    return `${absSec} 秒${suffix}`;
  }
  const mins = Math.floor(absSec / 60);
  if (mins < 60) {
    return `${mins} 分钟${suffix}`;
  }
  const hours = Math.floor(mins / 60);
  if (hours < 24) {
    return `${hours} 小时${suffix}`;
  }
  const days = Math.floor(hours / 24);
  return `${days} 天${suffix}`;
}

/** 计算并格式化起止耗时（输出 mm:ss 或 hh:mm:ss；若未结束则以当前时间动态计算） */
export function formatDuration(
  startedAtUtc?: string | null,
  finishedAtUtc?: string | null,
  fallback = '—',
): string {
  if (!startedAtUtc) {
    return fallback;
  }
  const startMs = new Date(startedAtUtc).getTime();
  const endMs = finishedAtUtc ? new Date(finishedAtUtc).getTime() : Date.now();
  if (Number.isNaN(startMs) || Number.isNaN(endMs)) {
    return fallback;
  }
  const totalSec = Math.max(0, Math.floor((endMs - startMs) / 1000));
  const hours = Math.floor(totalSec / 3600);
  const minutes = Math.floor((totalSec % 3600) / 60);
  const seconds = totalSec % 60;

  if (hours > 0) {
    return `${pad2(hours)}:${pad2(minutes)}:${pad2(seconds)}`;
  }
  return `${pad2(minutes)}:${pad2(seconds)}`;
}

/** 格式化千分位整数，适合与 .tabular-nums 等宽列搭配 */
export function formatNumber(value?: number | null, fallback = '0'): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return fallback;
  }
  return value.toLocaleString('en-US');
}

/** 将字节数格式化为 MiB / KiB（例如 33554432 -> 32 MiB） */
export function formatBytes(bytes?: number | null, fallback = '—'): string {
  if (bytes === null || bytes === undefined || Number.isNaN(bytes) || bytes < 0) {
    return fallback;
  }
  if (bytes < 1024) {
    return `${bytes} B`;
  }
  const kib = bytes / 1024;
  if (kib < 1024) {
    return `${Number.isInteger(kib) ? kib : kib.toFixed(1)} KiB`;
  }
  const mib = kib / 1024;
  return `${Number.isInteger(mib) ? mib : mib.toFixed(1)} MiB`;
}

/** 组合式函数封装，方便在模板中解构使用 */
export function useFormatters() {
  return {
    formatDateTime,
    formatTimeOnly,
    formatRelativeTime,
    formatDuration,
    formatNumber,
    formatBytes,
  };
}
