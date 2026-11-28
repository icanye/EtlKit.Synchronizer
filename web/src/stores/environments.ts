import { computed, ref, watch } from 'vue';
import { defineStore } from 'pinia';
import { apiClient, unwrapApiResponse } from '@/api/client';
import type { EnvironmentResponse } from '@/api/types';

const STORAGE_KEY = 'etlkit.env.currentKey';

function readInitialEnvKey(): string {
  try {
    return window.localStorage.getItem(STORAGE_KEY) ?? '';
  } catch {
    return '';
  }
}

/**
 * 运行环境与 ${VAR} 变量字典全局缓存 Store：
 * 驱动顶栏全局环境切换器、环境管理页以及所有 VarInsertInput 的变量联想与实时值预览。
 */
export const useEnvironmentStore = defineStore('environments', () => {
  const items = ref<EnvironmentResponse[]>([]);
  const loading = ref(false);
  const loaded = ref(false);
  const currentEnvironmentKey = ref<string>(readInitialEnvKey());

  watch(currentEnvironmentKey, (next) => {
    try {
      if (next) {
        window.localStorage.setItem(STORAGE_KEY, next);
      } else {
        window.localStorage.removeItem(STORAGE_KEY);
      }
    } catch {
      // 忽略本地存储写入异常。
    }
  });

  const currentEnvironment = computed<EnvironmentResponse | undefined>(() =>
    items.value.find(
      (env) => env.key?.toLowerCase() === currentEnvironmentKey.value.toLowerCase(),
    ),
  );

  function reconcileSelectedKey() {
    if (items.value.length === 0) {
      // 删除最后一个环境后同步清空当前环境 Key 与 localStorage，避免顶栏残留已删环境标识（BUG-FE-11）。
      currentEnvironmentKey.value = '';
      return;
    }
    const exists = items.value.some(
      (env) => env.key?.toLowerCase() === currentEnvironmentKey.value.toLowerCase(),
    );
    if (!exists) {
      // 优先默认选 Dev，否则选列表首个环境。
      const dev = items.value.find((env) => env.key?.toLowerCase() === 'dev');
      currentEnvironmentKey.value = dev?.key ?? items.value[0]?.key ?? '';
    }
  }

  /** 强制从后端刷新全部环境列表 */
  async function refresh(): Promise<EnvironmentResponse[]> {
    loading.value = true;
    try {
      const res = await apiClient.GET('/api/environments');
      const data = unwrapApiResponse(res) ?? [];
      items.value = data;
      loaded.value = true;
      reconcileSelectedKey();
      return data;
    } finally {
      loading.value = false;
    }
  }

  /** 仅当尚未加载过时拉取环境列表 */
  async function ensureLoaded(): Promise<EnvironmentResponse[]> {
    if (loaded.value) {
      return items.value;
    }
    return refresh();
  }

  /** 按环境 Key 查找完整环境配置（大小写不敏感） */
  function byKey(key?: string | null): EnvironmentResponse | undefined {
    const target = key?.trim();
    if (!target) {
      return undefined;
    }
    return items.value.find((env) => env.key?.toLowerCase() === target.toLowerCase());
  }

  /**
   * 获取指定环境的 ${VAR} 变量字典：
   * 若未指定 envKey，则回退使用当前顶栏选中的全局环境，方便数据源抽屉即时预览插值结果。
   */
  function getVariablesByEnv(envKey?: string | null): Record<string, string> {
    const resolvedKey = envKey?.trim() || currentEnvironmentKey.value;
    const found = byKey(resolvedKey);
    return found?.variables ?? {};
  }

  function setCurrentEnvironmentKey(key: string) {
    currentEnvironmentKey.value = key;
  }

  /** 登出或会话失效时清空环境缓存，防止切换账号后残留上一个会话数据 */
  function reset() {
    items.value = [];
    loading.value = false;
    loaded.value = false;
  }

  return {
    items,
    loading,
    loaded,
    currentEnvironmentKey,
    currentEnvironment,
    refresh,
    ensureLoaded,
    byKey,
    getVariablesByEnv,
    setCurrentEnvironmentKey,
    reset,
  };
});
