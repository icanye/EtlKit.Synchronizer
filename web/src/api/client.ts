import createClient, { type Middleware } from 'openapi-fetch';
import type { paths } from './schema';
import {
  ApiProblemError,
  extractErrorMessage,
  formatProblemMessage,
  parseProblemDetails,
} from './problemDetails';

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
 * 全局唯一强类型 OpenAPI 客户端：
 * baseUrl 为空串以默认走同源相对路径（开发期由 vite.config.ts 代理至 http://localhost:54921）。
 */
export const apiClient = createClient<paths>({
  baseUrl: '',
});

apiClient.use(methodGuardMiddleware);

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

/** 统一解包无响应体接口（如 204 No Content 删除端点） */
export function unwrapVoidResponse(result: { error?: unknown; response: Response }): void {
  if (result.error !== undefined || !result.response.ok) {
    const problem = parseProblemDetails(result.error, result.response.status);
    throw new ApiProblemError(result.response.status, problem);
  }
}

export { ApiProblemError, extractErrorMessage, formatProblemMessage, parseProblemDetails };
