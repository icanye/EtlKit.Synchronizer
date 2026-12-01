/**
 * 全局时间、耗时、千分位数值与字节数格式化工具：
 * 统一兼容后端 JsonIgnoreCondition.WhenWritingNull 省略的 undefined 字段，输出对齐等宽表格的简洁文本。
 */

function pad2(value: number): string {
  return value < 10 ? `0${value}` : String(value);
}

/** 匹配不含时区后缀（Z / ±HH:mm）的 ISO-8601 日期时间字符串，如 2026-12-01T01:35:00 或 2026-12-01 01:35:00.123 */
const NAIVE_ISO_DATETIME_RE = /^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?$/;

/**
 * 将后端返回的 UTC ISO-8601 字符串安全解析为 Date 对象：
 * 若历史接口或数据库驱动省略了末尾的 'Z' / 时区偏移，自动按 UTC 补齐 'Z'，
 * 避免浏览器将其误判为本地时间而丢失时区偏移（例如北京时间 UTC+8 少加 8 小时）。
 */
export function parseUtcDate(iso?: string | null): Date | null {
  if (!iso) {
    return null;
  }
  const trimmed = iso.trim();
  if (!trimmed) {
    return null;
  }
  const normalized = NAIVE_ISO_DATETIME_RE.test(trimmed)
    ? `${trimmed.replace(' ', 'T')}Z`
    : trimmed;
  const date = new Date(normalized);
  return Number.isNaN(date.getTime()) ? null : date;
}

/** 将后端 UTC ISO-8601 字符串格式化为本地时间 YYYY-MM-DD HH:mm:ss */
export function formatDateTime(iso?: string | null, fallback = '—'): string {
  const date = parseUtcDate(iso);
  if (!date) {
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

/** 仅展示本地时分秒（适用于高频心跳时间戳） */
export function formatTimeOnly(iso?: string | null, fallback = '—'): string {
  const date = parseUtcDate(iso);
  if (!date) {
    return fallback;
  }
  return `${pad2(date.getHours())}:${pad2(date.getMinutes())}:${pad2(date.getSeconds())}`;
}

/** 格式化相对时间（如“刚刚”、“3 分钟前”、“2 小时后”） */
export function formatRelativeTime(iso?: string | null, fallback = '—'): string {
  const date = parseUtcDate(iso);
  if (!date) {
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
  const startDate = parseUtcDate(startedAtUtc);
  if (!startDate) {
    return fallback;
  }
  const endDate = finishedAtUtc ? parseUtcDate(finishedAtUtc) : null;
  const endMs = finishedAtUtc ? (endDate ? endDate.getTime() : Number.NaN) : Date.now();
  if (Number.isNaN(endMs)) {
    return fallback;
  }
  const totalSec = Math.max(0, Math.floor((endMs - startDate.getTime()) / 1000));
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
    parseUtcDate,
    formatDateTime,
    formatTimeOnly,
    formatRelativeTime,
    formatDuration,
    formatNumber,
    formatBytes,
  };
}
