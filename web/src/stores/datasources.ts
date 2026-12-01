import { computed, ref } from 'vue';
import { defineStore } from 'pinia';
import { apiClient, unwrapApiResponse } from '@/api/client';
import type { DataSourceResponse, DbEngine } from '@/api/types';

/**
 * 数据源全局缓存 Store：
 * 供数据源列表、多阶段作业编辑器与单表配置抽屉共享已脱敏的 DataSourceResponse 列表，
 * 避免在作业编排切换表任务时重复请求 GET /api/datasources。
 */
export const useDataSourceStore = defineStore('datasources', () => {
  const items = ref<DataSourceResponse[]>([]);
  const loading = ref(false);
  const loaded = ref(false);

  const countByEngine = computed<Record<DbEngine, number>>(() => {
    const counts: Record<DbEngine, number> = {
      SqlServer: 0,
      MySql: 0,
      Doris: 0,
      Oracle: 0,
      Postgres: 0,
      HttpApi: 0,
    };
    for (const ds of items.value) {
      if (ds.engine && ds.engine in counts) {
        counts[ds.engine] += 1;
      }
    }
    return counts;
  });

  /** 强制刷新全部数据源列表 */
  async function refresh(): Promise<DataSourceResponse[]> {
    loading.value = true;
    try {
      const res = await apiClient.GET('/api/datasources');
      const data = unwrapApiResponse(res) ?? [];
      items.value = data;
      loaded.value = true;
      return data;
    } finally {
      loading.value = false;
    }
  }

  /** 仅当尚未加载过时拉取数据源列表 */
  async function ensureLoaded(): Promise<DataSourceResponse[]> {
    if (loaded.value) {
      return items.value;
    }
    return refresh();
  }

  /** 按 UUID 快速定位数据源摘要 */
  function byId(id?: string | null): DataSourceResponse | undefined {
    if (!id) {
      return undefined;
    }
    return items.value.find((ds) => ds.id === id);
  }

  /** 登出或会话失效时清空数据源缓存，防止跨账号残留前序会话数据 */
  function reset() {
    items.value = [];
    loading.value = false;
    loaded.value = false;
  }

  return {
    items,
    loading,
    loaded,
    countByEngine,
    refresh,
    ensureLoaded,
    byId,
    reset,
  };
});
