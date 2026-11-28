/**
 * Bearer Token 本地存储存取器：
 * 独立于 Pinia auth Store，供 apiClient 中间件直接读取令牌，彻底避免循环依赖。
 */
export const AUTH_TOKEN_STORAGE_KEY = 'etlkit.auth.token';

/** 读取本地持久化的 Bearer Token */
export function getStoredAuthToken(): string {
  try {
    return window.localStorage.getItem(AUTH_TOKEN_STORAGE_KEY) ?? '';
  } catch {
    return '';
  }
}

/** 写入或清空本地 Bearer Token */
export function setStoredAuthToken(token: string | null | undefined): void {
  try {
    const trimmed = token?.trim() ?? '';
    if (trimmed) {
      window.localStorage.setItem(AUTH_TOKEN_STORAGE_KEY, trimmed);
    } else {
      window.localStorage.removeItem(AUTH_TOKEN_STORAGE_KEY);
    }
  } catch {
    // 隐私模式或存储受限时降级为内存态令牌，不阻塞登录流程。
  }
}

/** 清除本地持久化的 Bearer Token */
export function clearStoredAuthToken(): void {
  setStoredAuthToken(null);
}
