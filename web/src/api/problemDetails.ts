/**
 * RFC 9457 ProblemDetails 标准错误载荷定义。
 * 与后端 Program.cs 全局异常兜底及 Minimal API Results.Problem(...) 保持 1:1 映射。
 */
export interface ProblemDetails {
  type?: string;
  title?: string;
  status?: number;
  detail?: string;
  instance?: string;
  traceId?: string;
  errors?: Record<string, string[]>;
}

/**
 * 强类型 API 业务/协议错误对象：
 * 统一封装 HTTP 状态码、RFC 9457 字段以及可直接向用户呈现的脱敏中文消息。
 */
export class ApiProblemError extends Error {
  readonly status: number;
  readonly title: string;
  readonly detail?: string;
  readonly problem?: ProblemDetails;
  readonly userMessage: string;

  constructor(status: number, problem?: ProblemDetails, fallbackMessage?: string) {
    const userMessage = formatProblemMessage(problem, status, fallbackMessage);
    super(userMessage);
    this.name = 'ApiProblemError';
    this.status = status;
    this.title = problem?.title ?? defaultTitleForStatus(status);
    this.detail = problem?.detail;
    this.problem = problem;
    this.userMessage = userMessage;
  }
}

/** 根据 HTTP 状态码返回简洁准确的中文默认错误标题 */
export function defaultTitleForStatus(status?: number): string {
  switch (status) {
    case 400:
      return '请求参数校验失败';
    case 401:
      return '身份认证失败或会话已过期';
    case 403:
      return '当前账号无权执行该操作';
    case 404:
      return '请求的资源不存在';
    case 409:
      return '操作存在冲突或被安全策略阻断';
    case 429:
      return '登录尝试过于频繁，请稍后重试';
    case 502:
      return '上游数据库连接或执行异常';
    case 504:
      return '上游数据库请求超时';
    case 500:
      return '服务端内部处理异常';
    default:
      return '接口请求失败';
  }
}

/**
 * 防御性清洗错误详情：
 * 即使后端已脱敏，前端也再次剥离疑似多行堆栈跟踪并限制长度，严禁向界面裸露原始调用栈。
 */
function sanitizeDetail(raw?: string): string | undefined {
  if (!raw) {
    return undefined;
  }
  const firstLine = raw
    .split(/\r?\n/)
    .map((line) => line.trim())
    .find((line) => line.length > 0 && !line.startsWith('at '));
  if (!firstLine) {
    return undefined;
  }
  return firstLine.length > 360 ? `${firstLine.slice(0, 360)}...` : firstLine;
}

/** 将未知错误响应体归一化解析为 ProblemDetails */
export function parseProblemDetails(raw: unknown, fallbackStatus?: number): ProblemDetails {
  if (!raw || typeof raw !== 'object') {
    const detail = typeof raw === 'string' ? sanitizeDetail(raw) : undefined;
    return {
      status: fallbackStatus,
      title: defaultTitleForStatus(fallbackStatus),
      detail,
    };
  }

  const record = raw as Record<string, unknown>;
  const status = typeof record.status === 'number' ? record.status : fallbackStatus;
  const title = typeof record.title === 'string' ? record.title : undefined;
  const detail = typeof record.detail === 'string' ? sanitizeDetail(record.detail) : undefined;
  const type = typeof record.type === 'string' ? record.type : undefined;
  const instance = typeof record.instance === 'string' ? record.instance : undefined;
  const traceId = typeof record.traceId === 'string' ? record.traceId : undefined;
  const errors =
    record.errors && typeof record.errors === 'object'
      ? (record.errors as Record<string, string[]>)
      : undefined;

  return { type, title, status, detail, instance, traceId, errors };
}

/** 格式化供 Toast / 表单警示条直接显示的中文错误提示 */
export function formatProblemMessage(
  problem?: ProblemDetails,
  fallbackStatus?: number,
  fallbackMessage?: string,
): string {
  const status = problem?.status ?? fallbackStatus;
  const baseTitle = defaultTitleForStatus(status);

  // 优先展示结构化字段验证错误（ASP.NET Core ValidationProblemDetails）。
  if (problem?.errors) {
    const firstFieldErrors = Object.values(problem.errors).flat().filter(Boolean);
    if (firstFieldErrors.length > 0) {
      return `${baseTitle}：${sanitizeDetail(firstFieldErrors[0]) ?? firstFieldErrors[0]}`;
    }
  }

  const detail = sanitizeDetail(problem?.detail);
  if (detail) {
    return `${baseTitle}：${detail}`;
  }

  if (fallbackMessage) {
    return fallbackMessage;
  }

  return status ? `${baseTitle} (HTTP ${status})` : baseTitle;
}

/** 从任意 catch(err) 异常对象提取安全的中文提示文案 */
export function extractErrorMessage(err: unknown, fallback = '操作失败，请稍后重试'): string {
  if (err instanceof ApiProblemError) {
    return err.userMessage;
  }
  if (err instanceof Error) {
    // 浏览器网络断连（TypeError: Failed to fetch）给出明确的中文引导。
    if (/failed to fetch|networkerror|load failed/i.test(err.message)) {
      return '无法连接后端 API 服务，请确认服务已启动且网络畅通';
    }
    return sanitizeDetail(err.message) ?? fallback;
  }
  return fallback;
}
