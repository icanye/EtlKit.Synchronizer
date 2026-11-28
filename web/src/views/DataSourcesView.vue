<script setup lang="ts">
import { computed, h, onMounted, ref } from 'vue';
import {
  NAlert, NButton, NDataTable, NEmpty, NInput, NPopover, useDialog, useMessage, type DataTableColumns,
} from 'naive-ui';
import { Pencil, PlugZap, Plus, RefreshCw, Search, Trash2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type { ConnectionTestResult, DataSourceResponse, DbEngine } from '@/api/types';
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

const filteredRows = computed(() => {
  const kw = keyword.value.trim().toLowerCase();
  return dsStore.items.filter((item) => {
    if (selectedEngine.value !== 'ALL' && item.engine !== selectedEngine.value) return false;
    if (!kw) return true;
    return [item.name, item.host, item.databaseName, item.defaultSchema, item.environmentKey]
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
    width: 168,
    ellipsis: { tooltip: true },
    render: (row) => h('span', { class: 'ds-name' }, row.name ?? '未命名'),
  },
  { title: '引擎', key: 'engine', width: 118, render: (row) => h(EngineBadge, { engine: row.engine }) },
  {
    title: '连接地址',
    key: 'host',
    minWidth: 190,
    ellipsis: { tooltip: true },
    render: renderEndpointAddress,
  },
  {
    title: '数据库 / Schema',
    key: 'databaseName',
    minWidth: 150,
    ellipsis: { tooltip: true },
    render: (row) => h('div', { class: 'mono ds-ellipsis' }, [
      h('span', row.databaseName ?? '—'),
      row.defaultSchema ? h('span', { class: 'muted-text' }, ` / ${row.defaultSchema}`) : null,
    ]),
  },
  { title: '环境', key: 'environmentKey', width: 96, render: (row) => h(EnvTag, { envKey: row.environmentKey }) },
  { title: '密码', key: 'hasPassword', width: 74, render: (row) => h('span', { class: 'mono muted-text' }, row.hasPassword ? '******' : '无') },
  ...(canWrite.value
    ? [
        {
          title: '操作',
          key: 'actions',
          width: 186,
          fixed: 'right' as const,
          render: (row: DataSourceResponse) => h('div', { class: 'ds-actions' }, [
            renderTestAction(row),
            h(NButton, { size: 'tiny', quaternary: true, onClick: () => openEdit(row.id) }, { icon: () => h(Pencil, { size: 13 }), default: () => '编辑' }),
            h(NButton, { size: 'tiny', quaternary: true, type: 'error', onClick: () => confirmDelete(row) }, { icon: () => h(Trash2, { size: 13 }), default: () => '删除' }),
          ]),
        },
      ]
    : []),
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
    <NAlert v-if="!canWrite" type="info" :bordered="false">
      当前为只读角色（Viewer），仅支持查看已配置的数据源摘要，无法新建、编辑、删除或执行连通性测试。
    </NAlert>

    <div class="page-toolbar">
      <div class="ds-filter-tabs" role="tablist">
        <button type="button" class="ds-filter-tab" :class="{ 'is-active': selectedEngine === 'ALL' }" @click="selectedEngine = 'ALL'">
          全部 <span class="mono tabular-nums">{{ dsStore.items.length }}</span>
        </button>
        <button
          v-for="eng in DB_ENGINES" :key="eng" type="button" class="ds-filter-tab"
          :class="{ 'is-active': selectedEngine === eng }" @click="selectedEngine = eng"
        >
          {{ ENGINE_META[eng].shortName }} <span class="mono tabular-nums">{{ dsStore.countByEngine[eng] }}</span>
        </button>
      </div>

      <div class="page-toolbar-group">
        <NInput v-model:value="keyword" size="small" clearable placeholder="搜索名称 / 主机 / 数据库..." style="width: 220px">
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
        :bordered="false" :scroll-x="980" size="small"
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
.ds-filter-tabs { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.ds-filter-tab {
  display: inline-flex; align-items: center; gap: 6px; padding: 5px 10px;
  border: 1px solid var(--border-color); border-radius: var(--radius-sm);
  background: var(--bg-surface); color: var(--text-secondary); font-size: 12px; font-weight: 500; cursor: pointer;
}
.ds-filter-tab:hover { background: var(--bg-hover); }
.ds-filter-tab.is-active { background: var(--bg-active); border-color: var(--color-primary); color: var(--color-primary); font-weight: 600; }
.ds-table-card { overflow: hidden; }
.ds-name { font-weight: 600; color: var(--text-primary); }
.ds-endpoint { display: inline-flex; align-items: center; gap: 2px; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ds-ellipsis { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.ds-actions { display: inline-flex; align-items: center; gap: 2px; white-space: nowrap; }
.ds-test-popover { display: flex; flex-direction: column; gap: 8px; max-width: 240px; }
.ds-test-popover__envs { display: flex; flex-wrap: wrap; gap: 6px; }
</style>
