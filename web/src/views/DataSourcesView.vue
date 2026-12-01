<script setup lang="ts">
import { computed, h, onMounted, ref } from 'vue';
import {
  NButton, NDataTable, NEmpty, NInput, NPopover, NTag, useDialog, useMessage, type DataTableColumns,
} from 'naive-ui';
import { Pencil, PlugZap, Plus, RefreshCw, Search, Trash2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type { ConnectionTestResult, DataSourceResponse, DbEngine } from '@/api/types';
import {
  DATA_SOURCE_SHARE_SCOPE_META,
  canEditResource,
  formatOwnerDisplay,
} from '@/constants/auth';
import { DB_ENGINES, ENGINE_META } from '@/constants/engines';
import { useAuthStore } from '@/stores/auth';
import { useDataSourceStore } from '@/stores/datasources';
import { useEnvironmentStore } from '@/stores/environments';
import EngineBadge from '@/components/common/EngineBadge.vue';
import EnvTag from '@/components/common/EnvTag.vue';
import DataSourceFormDrawer from '@/components/datasources/DataSourceFormDrawer.vue';
import ConnectionTestResultBar from '@/components/datasources/ConnectionTestResultBar.vue';

/**
 * 五库数据源管理页（/datasources）：
 * 支持按引擎筛选、关键词检索、${VAR} 占位符高亮、按指定环境快速测通与抽屉式结构化编辑。
 */
const message = useMessage();
const dialog = useDialog();
const authStore = useAuthStore();
const dsStore = useDataSourceStore();
const envStore = useEnvironmentStore();
const canWrite = computed(() => authStore.canWrite);

const selectedScope = ref<'ALL' | 'MINE' | 'SHARED'>('ALL');
const selectedEngine = ref<'ALL' | DbEngine>('ALL');
const keyword = ref('');
const drawerVisible = ref(false);
const drawerMounted = ref(false);
const drawerSessionKey = ref(0);
const editingId = ref<string | null>(null);
const testingId = ref<string | null>(null);
const openPopoverId = ref<string | null>(null);
const lastTestTitle = ref('');
const lastTestResult = ref<ConnectionTestResult | null>(null);

const isPublicDataSource = (item: DataSourceResponse) =>
  item.shareScope === 'SharedReadOnly' || item.shareScope === 'SharedReadWrite';

const isOwnedByMe = (item: DataSourceResponse) =>
  Boolean(authStore.user?.id && item.ownerUserId && item.ownerUserId === authStore.user.id);

const scopeFilteredRows = computed(() => {
  if (selectedScope.value === 'MINE') return dsStore.items.filter(isOwnedByMe);
  if (selectedScope.value === 'SHARED') return dsStore.items.filter(isPublicDataSource);
  return dsStore.items;
});

const scopedEngineCounts = computed<Record<DbEngine, number>>(() => {
  const counts: Record<DbEngine, number> = {
    SqlServer: 0,
    MySql: 0,
    Doris: 0,
    Oracle: 0,
    Postgres: 0,
    HttpApi: 0,
  };
  for (const ds of scopeFilteredRows.value) {
    if (ds.engine && ds.engine in counts) counts[ds.engine] += 1;
  }
  return counts;
});

const filteredRows = computed(() => {
  const kw = keyword.value.trim().toLowerCase();
  return scopeFilteredRows.value.filter((item) => {
    if (selectedEngine.value !== 'ALL' && item.engine !== selectedEngine.value) return false;
    if (!kw) return true;
    return [
      item.name,
      item.host,
      item.databaseName,
      item.defaultSchema,
      item.environmentKey,
      item.ownerDisplayName,
      item.ownerUsername,
    ]
      .filter(Boolean)
      .some((field) => field!.toLowerCase().includes(kw));
  });
});

/** 将含 ${VAR} 的连接地址拆分为普通文本与高亮胶囊，直观呈现环境变量插值 */
function renderEndpointAddress(row: DataSourceResponse) {
  const host = row.host ?? '';
  const port = row.effectivePort ?? row.port ?? 0;
  const parts = host.split(/(\$\{[A-Za-z_][A-Za-z0-9_]*\})/g).filter(Boolean);
  const nodes = parts.map((seg) =>
    seg.startsWith('${') && seg.endsWith('}') ? h('span', { class: 'var-chip' }, seg) : h('span', seg),
  );
  if (port > 0) nodes.push(h('span', { class: 'muted-text' }, `:${port}`));
  return h('div', { class: 'ds-endpoint mono tabular-nums' }, nodes);
}

/** 每次打开新增/编辑均递增会话键并挂载独立抽屉实例，彻底杜绝表单值与子组件状态共享 */
function openCreate() {
  editingId.value = null;
  drawerSessionKey.value += 1;
  drawerMounted.value = true;
  drawerVisible.value = true;
}

function openEdit(id?: string) {
  if (!id) return;
  editingId.value = id;
  drawerSessionKey.value += 1;
  drawerMounted.value = true;
  drawerVisible.value = true;
}

/** 关闭动画结束后彻底销毁本次抽屉实例，确保下次打开 100% 干净独立 */
function handleDrawerAfterLeave() {
  if (!drawerVisible.value) {
    drawerMounted.value = false;
    editingId.value = null;
  }
}

async function runSavedTest(row: DataSourceResponse, envKey?: string) {
  if (!row.id) return;
  openPopoverId.value = null;
  const effectiveEnv = envKey?.trim() || row.environmentKey || envStore.currentEnvironmentKey || '';
  testingId.value = row.id;
  try {
    const res = await apiClient.POST('/api/datasources/{id}/test', {
      params: { path: { id: row.id }, query: effectiveEnv ? { environmentKey: effectiveEnv } : undefined },
    });
    lastTestTitle.value = `${row.name ?? '数据源'}${effectiveEnv ? ` (${effectiveEnv})` : ''}`;
    lastTestResult.value = unwrapApiResponse(res);
  } catch (e) {
    message.error(extractErrorMessage(e, '连通性测试失败'));
  } finally {
    testingId.value = null;
  }
}

function confirmDelete(row: DataSourceResponse) {
  if (!row.id) return;
  const targetId = row.id;
  dialog.warning({
    title: `删除数据源「${row.name ?? ''}」`,
    content: '若该数据源已被同步作业表任务引用，后端将返回 409 冲突并阻止删除。确认继续吗？',
    positiveText: '确认删除',
    negativeText: '取消',
    onPositiveClick: async () => {
      try {
        unwrapVoidResponse(await apiClient.POST('/api/datasources/{id}/delete', { params: { path: { id: targetId } } }));
        message.success('数据源已删除');
        await dsStore.refresh();
      } catch (e) {
        message.error(extractErrorMessage(e, '删除数据源失败'));
      }
    },
  });
}

function renderTestAction(row: DataSourceResponse) {
  const rowId = row.id ?? '';
  const defaultEnv = row.environmentKey || envStore.currentEnvironmentKey || '';
  return h(
    NPopover,
    {
      trigger: 'click',
      placement: 'bottom-end',
      show: openPopoverId.value === rowId,
      'onUpdate:show': (val: boolean) => { openPopoverId.value = val ? rowId : null; },
    },
    {
      trigger: () =>
        h(NButton, { size: 'tiny', quaternary: true, loading: testingId.value === rowId }, {
          icon: () => h(PlugZap, { size: 13 }),
          default: () => '测通',
        }),
      default: () =>
        h('div', { class: 'ds-test-popover' }, [
          h('div', { class: 'muted-text' }, '选择测通环境（解析 ${VAR}）'),
          h(
            'div',
            { class: 'ds-test-popover__envs' },
            envStore.items.length > 0
              ? envStore.items.map((env) =>
                  h(
                    NButton,
                    {
                      size: 'tiny',
                      type: env.key === defaultEnv ? 'primary' : 'default',
                      secondary: env.key !== defaultEnv,
                      onClick: () => runSavedTest(row, env.key),
                    },
                    { default: () => env.key },
                  ),
                )
              : [h(NButton, { size: 'tiny', type: 'primary', onClick: () => runSavedTest(row) }, { default: () => '直接测通' })],
          ),
        ]),
    },
  );
}

const columns = computed<DataTableColumns<DataSourceResponse>>(() => [
  {
    title: '名称',
    key: 'name',
    minWidth: 210,
    render: (row) => {
      const scope = row.shareScope;
      const scopeMeta =
        scope === 'SharedReadOnly' || scope === 'SharedReadWrite'
          ? DATA_SOURCE_SHARE_SCOPE_META[scope]
          : null;
      return h('div', { class: 'ds-name-cell' }, [
        h('span', { class: 'ds-name', title: row.name ?? '未命名' }, row.name ?? '未命名'),
        scopeMeta
          ? h(NTag, { size: 'tiny', type: scopeMeta.tagType, bordered: false }, () => scopeMeta.badgeText)
          : null,
      ]);
    },
  },
  { title: '引擎', key: 'engine', width: 118, render: (row) => h(EngineBadge, { engine: row.engine }) },
  {
    title: '连接地址',
    key: 'host',
    minWidth: 180,
    ellipsis: { tooltip: true },
    render: renderEndpointAddress,
  },
  {
    title: '数据库 / Schema',
    key: 'databaseName',
    minWidth: 145,
    ellipsis: { tooltip: true },
    render: (row) => h('div', { class: 'mono ds-ellipsis' }, [
      h('span', row.databaseName ?? '—'),
      row.defaultSchema ? h('span', { class: 'muted-text' }, ` / ${row.defaultSchema}`) : null,
    ]),
  },
  { title: '环境', key: 'environmentKey', width: 88, render: (row) => h(EnvTag, { envKey: row.environmentKey }) },
  {
    title: '归属人',
    key: 'owner',
    width: 112,
    ellipsis: { tooltip: true },
    render: (row) => {
      const label = formatOwnerDisplay(row.ownerDisplayName, row.ownerUsername);
      return h('span', { class: 'muted-text' }, isOwnedByMe(row) ? `${label} (我)` : label);
    },
  },
  { title: '密码', key: 'hasPassword', width: 70, render: (row) => h('span', { class: 'mono muted-text' }, row.hasPassword ? '******' : '无') },
  {
    title: '操作',
    key: 'actions',
    width: 186,
    fixed: 'right' as const,
    render: (row: DataSourceResponse) => {
      // 严格消费后端下发的 effectiveAccess（Admin / Owner 可编辑与删除；公共数据源对非归属运维仅开放测通）。
      const allowEdit = canEditResource(row.effectiveAccess);
      return h('div', { class: 'ds-actions' }, [
        renderTestAction(row),
        allowEdit
          ? h(NButton, { size: 'tiny', quaternary: true, onClick: () => openEdit(row.id) }, { icon: () => h(Pencil, { size: 13 }), default: () => '编辑' })
          : null,
        allowEdit
          ? h(NButton, { size: 'tiny', quaternary: true, type: 'error', onClick: () => confirmDelete(row) }, { icon: () => h(Trash2, { size: 13 }), default: () => '删除' })
          : null,
      ]);
    },
  },
]);

async function handleRefresh() {
  try {
    await dsStore.refresh();
  } catch (e) {
    message.error(extractErrorMessage(e, '刷新数据源列表失败'));
  }
}

onMounted(async () => {
  try {
    await Promise.all([dsStore.refresh(), envStore.ensureLoaded()]);
  } catch (e) {
    message.error(extractErrorMessage(e, '加载数据源列表失败'));
  }
});
</script>

<template>
  <div class="page-container">
    <div class="page-toolbar">
      <div class="ds-toolbar-filters">
        <!-- 轻量作用域胶囊：全部 | 我的 | 公共 -->
        <div class="ds-scope-pills" role="group" aria-label="按数据源作用域筛选">
          <button
            type="button"
            class="ds-scope-pill"
            :class="{ 'is-active': selectedScope === 'ALL' }"
            @click="selectedScope = 'ALL'"
          >
            全部
          </button>
          <button
            type="button"
            class="ds-scope-pill"
            :class="{ 'is-active': selectedScope === 'MINE' }"
            @click="selectedScope = 'MINE'"
          >
            我的
          </button>
          <button
            type="button"
            class="ds-scope-pill"
            :class="{ 'is-active': selectedScope === 'SHARED' }"
            @click="selectedScope = 'SHARED'"
          >
            公共
          </button>
        </div>

        <div class="ds-filter-tabs" role="tablist">
          <button type="button" class="ds-filter-tab" :class="{ 'is-active': selectedEngine === 'ALL' }" @click="selectedEngine = 'ALL'">
            全部引擎 <span class="mono tabular-nums">{{ scopeFilteredRows.length }}</span>
          </button>
          <button
            v-for="eng in DB_ENGINES" :key="eng" type="button" class="ds-filter-tab"
            :class="{ 'is-active': selectedEngine === eng }" @click="selectedEngine = eng"
          >
            {{ ENGINE_META[eng].shortName }} <span class="mono tabular-nums">{{ scopedEngineCounts[eng] }}</span>
          </button>
        </div>
      </div>

      <div class="page-toolbar-group">
        <NInput v-model:value="keyword" size="small" clearable placeholder="搜索名称 / 主机 / 数据库 / 归属人..." style="width: 230px">
          <template #prefix><Search :size="14" /></template>
        </NInput>
        <NButton size="small" secondary :loading="dsStore.loading" @click="handleRefresh">
          <template #icon><RefreshCw :size="14" /></template>
        </NButton>
        <NButton v-if="canWrite" size="small" type="primary" @click="openCreate">
          <template #icon><Plus :size="14" /></template>
          新建数据源
        </NButton>
      </div>
    </div>

    <ConnectionTestResultBar :result="lastTestResult" :title="lastTestTitle" closable @close="lastTestResult = null" />

    <div class="surface-card ds-table-card">
      <NDataTable
        :columns="columns" :data="filteredRows" :loading="dsStore.loading"
        :row-key="(row: DataSourceResponse) => row.id ?? row.name ?? ''"
        :bordered="false" :scroll-x="1100" size="small"
      >
        <template #empty>
          <NEmpty description="暂无匹配的数据源配置" size="small" style="padding: 28px 0">
            <template v-if="canWrite" #extra><NButton size="small" type="primary" @click="openCreate">新建数据源</NButton></template>
          </NEmpty>
        </template>
      </NDataTable>
    </div>

    <DataSourceFormDrawer
      v-if="drawerMounted"
      :key="drawerSessionKey"
      v-model:show="drawerVisible"
      :data-source-id="editingId"
      @saved="handleRefresh"
      @after-leave="handleDrawerAfterLeave"
    />
  </div>
</template>

<style scoped>
.ds-toolbar-filters { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.ds-scope-pills { display: inline-flex; align-items: center; padding: 2px; border: 1px solid var(--border-color); border-radius: var(--radius-sm); background: var(--bg-surface-muted); gap: 2px; }
.ds-scope-pill {
  padding: 3px 10px; border: none; border-radius: calc(var(--radius-sm) - 1px);
  background: transparent; color: var(--text-secondary); font-size: 12px; font-weight: 500; cursor: pointer;
}
.ds-scope-pill:hover { color: var(--text-primary); }
.ds-scope-pill.is-active { background: var(--bg-surface); color: var(--color-primary); font-weight: 600; box-shadow: 0 1px 2px rgba(15, 23, 42, 0.06); }
.ds-filter-tabs { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.ds-filter-tab {
  display: inline-flex; align-items: center; gap: 6px; padding: 5px 10px;
  border: 1px solid var(--border-color); border-radius: var(--radius-sm);
  background: var(--bg-surface); color: var(--text-secondary); font-size: 12px; font-weight: 500; cursor: pointer;
}
.ds-filter-tab:hover { background: var(--bg-hover); }
.ds-filter-tab.is-active { background: var(--bg-active); border-color: var(--color-primary); color: var(--color-primary); font-weight: 600; }
.ds-table-card { overflow: hidden; }
.ds-name-cell { display: inline-flex; align-items: center; gap: 6px; max-width: 100%; min-width: 0; }
.ds-name { font-weight: 600; color: var(--text-primary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ds-endpoint { display: inline-flex; align-items: center; gap: 2px; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ds-ellipsis { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ds-actions { display: inline-flex; align-items: center; gap: 2px; white-space: nowrap; }
.ds-test-popover { display: flex; flex-direction: column; gap: 8px; max-width: 240px; }
.ds-test-popover__envs { display: flex; flex-wrap: wrap; gap: 6px; }
</style>
