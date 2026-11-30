import createClient, { type Middleware } from 'openapi-fetch';
import type { paths } from './schema';
import { getStoredAuthToken } from './authToken';
import {
  ApiProblemError,
  extractErrorMessage,
  formatProblemMessage,
  parseProblemDetails,
} from './problemDetails';

/** 收到 401 时不触发全局会话过期跳转的认证类端点路径 */
const AUTH_401_EXEMPT_PATHS = new Set<string>([
  '/api/auth/login',
  '/api/auth/setup',
  '/api/auth/setup/test-database',
  '/api/auth/change-password',
  '/api/auth/logout',
]);

type UnauthorizedHandler = (pathname: string) => boolean | void;
let unauthorizedHandler: UnauthorizedHandler | null = null;
/** 401 回调防抖标记，防止并发多请求同时 401 触发重复跳转与多次弹窗 */
let unauthorizedNotified = false;

/** 注册全局 401 会话过期处理回调（由应用启动阶段绑定 authStore + router） */
export function setUnauthorizedHandler(handler: UnauthorizedHandler | null): void {
  unauthorizedHandler = handler;
}

/** 重新登录后重置 401 去重锁，确保下次会话过期能正常弹出提示 */
export function resetUnauthorizedNoticeLock(): void {
  unauthorizedNotified = false;
}

function resolveRequestPathname(url: string): string {
  try {
    return new URL(url, window.location.origin).pathname;
  } catch {
    return url;
  }
}
/**
 * 補齊無 Body 的 POST 請求 Content-Type：
 * 避免後端或防火牆因缺少 Content-Type 回傳 415 Unsupported Media Type。
 */
const contentTypeMiddleware: Middleware = {
  onRequest({ request }) {
    if (request.method.toUpperCase() === 'POST' && !request.headers.has('Content-Type')) {
      request.headers.set('Content-Type', 'application/json');
    }
    return request;
  },
};
/**
 * HTTP 动词安全门控中间件（AGENTS.md §3.6）：
 * 企业防火墙与后端 FrontendCors 策略严格限定全站仅允许 GET 与 POST，
 * 在请求发出前强制断言阻断任何意外的 PUT / PATCH / DELETE 调用。
 */
const methodGuardMiddleware: Middleware = {
  onRequest({ request }) {
    const method = request.method.toUpperCase();
    if (method !== 'GET' && method !== 'POST') {
      throw new ApiProblemError(405, {
        status: 405,
        title: 'Method Not Allowed',
        detail: `安全策略拦截：前端仅允许发起 GET 或 POST 请求（已阻断 ${method}）。`,
      });
    }
    return request;
  },
};

/**
 * 全局 Bearer 身份认证与 401 失效拦截中间件：
 * 1. 请求前自动从本地持久化令牌注入 Authorization: Bearer <token>；
 * 2. 收到非登录/初始化/改密接口的 401 响应时，去重触发全局会话清理与登录页重定向。
 */
const authMiddleware: Middleware = {
  onRequest({ request }) {
    const token = getStoredAuthToken();
    if (token) {
      request.headers.set('Authorization', `Bearer ${token}`);
    }
    return request;
  },
  onResponse({ request, response }) {
    if (response.status === 401) {
      const pathname = resolveRequestPathname(request.url);
      if (!AUTH_401_EXEMPT_PATHS.has(pathname) && !unauthorizedNotified && unauthorizedHandler) {
        const handled = unauthorizedHandler(pathname);
        if (handled !== false) {
          unauthorizedNotified = true;
        }
      }
    }
    return response;
  },
};

/**
 * 全局唯一强类型 OpenAPI 客户端：
 * baseUrl 为空串以默认走同源相对路径（开发期由 vite.config.ts 代理至 http://localhost:54921）。
 */
export const apiClient = createClient<paths>({
  baseUrl: '',
});

apiClient.use(methodGuardMiddleware);
apiClient.use(authMiddleware);
apiClient.use(contentTypeMiddleware);

/**
 * 统一解包 openapi-fetch 响应：
 * 发生 HTTP 非 2xx 或服务端返回 RFC 9457 ProblemDetails 时抛出强类型 ApiProblemError，
 * 供视图层统一简洁提示，避免在每个页面重复编写 response.ok / error 判断样板。
 */
export function unwrapApiResponse<T>(result: {
  data?: T;
  error?: unknown;
  response: Response;
}): T {
  if (result.error !== undefined || !result.response.ok) {
    const problem = parseProblemDetails(result.error, result.response.status);
    throw new ApiProblemError(result.response.status, problem);
  }
  return result.data as T;
}

/** 统一解包无响应体接口（如 204 No Content 删除/登出/重置密码端点） */
export function unwrapVoidResponse(result: { error?: unknown; response: Response }): void {
  if (result.error !== undefined || !result.response.ok) {
    const problem = parseProblemDetails(result.error, result.response.status);
    throw new ApiProblemError(result.response.status, problem);
  }
}

export { ApiProblemError, extractErrorMessage, formatProblemMessage, parseProblemDetails };
