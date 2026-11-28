import { ref } from 'vue';
import { defineStore } from 'pinia';
import { apiClient } from '@/api/client';
import type { HealthStatusResponse } from '@/api/types';
import { useAuthStore } from './auth';

const HEALTH_POLL_INTERVAL_MS = 15_000;

/**
 * 后端健康与活跃运行计数 Store：
 * 1. 每 15 秒探测 GET /health 判断服务端在线状态；
 * 2. 已认证时同步拉取 GET /api/runs/active-count，按当前用户可见作业范围精准驱动侧边栏与顶栏蓝点，
 *    避免向 Viewer/Operator 泄露全局未授权活跃计数导致幽灵红点。
 */
export const useHealthStore = defineStore('health', () => {
  const isOnline = ref(false);
  const status = ref<string>('Unknown');
  const activeRuns = ref(0);
  const timestampUtc = ref<string | null>(null);
  const lastCheckedAt = ref<number | null>(null);

  let timerId: number | null = null;
  let polling = false;
  let inFlight = false;

  async function refresh(): Promise<boolean> {
    if (inFlight) {
      return isOnline.value;
    }
    inFlight = true;
    try {
      const authStore = useAuthStore();
      const shouldFetchScopedCount = authStore.isAuthenticated;

      const [healthRes, activeCountRes] = await Promise.all([
        apiClient.GET('/health'),
        shouldFetchScopedCount
          ? apiClient.GET('/api/runs/active-count').catch(() => null)
          : Promise.resolve(null),
      ]);

      if (!healthRes.response.ok) {
        isOnline.value = false;
        status.value = 'Offline';
        return false;
      }

      // OpenAPI 中 /health 为匿名对象（content?: never），openapi-fetch 运行期仍会自动解析 JSON 放入 data。
      const payload = healthRes.data as Partial<HealthStatusResponse> | undefined;
      isOnline.value = true;
      status.value = typeof payload?.status === 'string' ? payload.status : 'Healthy';
      timestampUtc.value = typeof payload?.timestampUtc === 'string' ? payload.timestampUtc : null;

      if (shouldFetchScopedCount) {
        if (activeCountRes?.response.ok && typeof activeCountRes.data?.activeRuns === 'number') {
          activeRuns.value = activeCountRes.data.activeRuns;
        }
      } else {
        activeRuns.value = 0;
      }

      lastCheckedAt.value = Date.now();
      return true;
    } catch {
      isOnline.value = false;
      status.value = 'Offline';
      return false;
    } finally {
      inFlight = false;
    }
  }

  function scheduleNext() {
    if (!polling) {
      return;
    }
    if (timerId !== null) {
      window.clearTimeout(timerId);
    }
    timerId = window.setTimeout(async () => {
      await refresh();
      scheduleNext();
    }, HEALTH_POLL_INTERVAL_MS);
  }

  /** 启动 15s 周期健康探测（幂等，重复调用不会产生多个定时器） */
  function startPolling() {
    if (polling) {
      return;
    }
    polling = true;
    void refresh().finally(() => {
      scheduleNext();
    });
  }

  /** 停止周期健康探测并清理活跃运行计数（登出或卸载壳层时调用） */
  function stopPolling() {
    polling = false;
    if (timerId !== null) {
      window.clearTimeout(timerId);
      timerId = null;
    }
  }

  /** 登出时停止轮询并重置健康状态缓存 */
  function reset() {
    stopPolling();
    activeRuns.value = 0;
    lastCheckedAt.value = null;
  }

  return {
    isOnline,
    status,
    activeRuns,
    timestampUtc,
    lastCheckedAt,
    refresh,
    startPolling,
    stopPolling,
    reset,
  };
});
