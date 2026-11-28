import type { MessageApi } from 'naive-ui';

/**
 * 全局轻量提示桥接器：
 * 允许路由守卫与 apiClient 401/403 拦截器在非组件上下文中调用当前 Naive UI NMessageProvider，
 * 保持浅色/暗黑主题一致并避免跨层重复实例化独立反馈容器。
 */
let messageApi: MessageApi | null = null;

/** 由 AppRoot 在 NMessageProvider 内部注册当前 message 实例 */
export function registerGlobalMessage(api: MessageApi | null): void {
  messageApi = api;
}

/** 发出全局警告提示（未注册时静默降级，避免启动期异常） */
export function notifyWarning(content: string): void {
  messageApi?.warning(content);
}

/** 发出全局错误提示 */
export function notifyError(content: string): void {
  messageApi?.error(content);
}

/** 发出全局成功提示 */
export function notifySuccess(content: string): void {
  messageApi?.success(content);
}
