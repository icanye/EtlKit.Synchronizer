import { ref } from 'vue';
import { defineStore } from 'pinia';
import { apiClient } from '@/api/client';
import type { HealthStatusResponse } from '@/api/types';

const HEALTH_POLL_INTERVAL_MS = 15_000;

/**
 * 后端健康与活跃运行计数 Store：
 * 每 15 秒通过 apiClient 探测 GET /health，驱动顶栏“API 在线/离线”状态点与侧边栏“运行监控”蓝底胶囊计数。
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
      const result = await apiClient.GET('/health');
      if (!result.response.ok) {
        isOnline.value = false;
        status.value = 'Offline';
        return false;
      }

      // OpenAPI 中 /health 为匿名对象（content?: never），openapi-fetch 运行期仍会自动解析 JSON 放入 data。
      const payload = result.data as Partial<HealthStatusResponse> | undefined;
      isOnline.value = true;
      status.value = typeof payload?.status === 'string' ? payload.status : 'Healthy';
      activeRuns.value = typeof payload?.activeRuns === 'number' ? payload.activeRuns : 0;
      timestampUtc.value = typeof payload?.timestampUtc === 'string' ? payload.timestampUtc : null;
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
