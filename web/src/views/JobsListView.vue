<script setup lang="ts">
import { computed, h, onMounted, ref } from 'vue';
import { useRouter } from 'vue-router';
import {
  NAlert, NButton, NDataTable, NEmpty, NInput, NPopover, NSelect, NSpace, NSwitch, NTooltip,
  type DataTableColumns, useDialog, useMessage,
} from 'naive-ui';
import { ChevronDown, Eye, History, Pencil, Play, Plus, RefreshCw, Search, Trash2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type { SyncJobSummaryResponse } from '@/api/types';
import { formatDateTime, formatRelativeTime } from '@/composables/useFormatters';
import { useAuthStore } from '@/stores/auth';
import { useEnvironmentStore } from '@/stores/environments';
import { useHealthStore } from '@/stores/health';
import EnvTag from '@/components/common/EnvTag.vue';
import RunStatusBadge from '@/components/common/RunStatusBadge.vue';

/**
 * 同步作业列表（默认控制台首页 /jobs，Screen 3）：
 * 展示调度计划、下次执行时间、最近运行状态（可直达监控页）、行内启停开关，
 * 并提供支持默认环境或覆盖环境触发的 202 即时跳转入口。
 */
const router = useRouter();
const message = useMessage();
const dialog = useDialog();
const authStore = useAuthStore();
const envStore = useEnvironmentStore();
const healthStore = useHealthStore();
const canWrite = computed(() => authStore.canWrite);

const jobs = ref<SyncJobSummaryResponse[]>([]);
const loading = ref(false);
const keyword = ref('');
const envFilter = ref<string | null>(null);
const togglingId = ref<string | null>(null);
const triggeringId = ref<string | null>(null);
/** 受控记录当前展开环境覆盖触发浮层的作业 ID，点击任意触发项后立即关闭（BUG-FE-10） */
const openTriggerPopoverId = ref<string | null>(null);

const envFilterOptions = computed(() => [
  { label: '全部环境', value: '__ALL__' },
  ...envStore.items.map((e) => ({ label: `${e.key} · ${e.name ?? ''}`, value: e.key ?? '' })),
]);

const filteredJobs = computed(() => {
  const q = keyword.value.trim().toLowerCase();
  const env = envFilter.value && envFilter.value !== '__ALL__' ? envFilter.value.toLowerCase() : null;
  return jobs.value.filter((job) => {
    if (env && (job.environmentKey ?? '').toLowerCase() !== env) return false;
    return !q || (job.name ?? '').toLowerCase().includes(q) || (job.description ?? '').toLowerCase().includes(q);
  });
});

async function loadJobs() {
  loading.value = true;
  try {
    jobs.value = unwrapApiResponse(await apiClient.GET('/api/jobs')) ?? [];
  } catch (err) {
    message.error(extractErrorMessage(err, '加载同步作业列表失败'));
  } finally {
    loading.value = false;
  }
}

async function handleToggleEnabled(row: SyncJobSummaryResponse, nextVal: boolean) {
  if (!row.id) return;
  togglingId.value = row.id;
  try {
    const res = await apiClient.POST('/api/jobs/{id}/enabled', {
      params: { path: { id: row.id } },
      body: { isEnabled: nextVal },
    });
    const updated = unwrapApiResponse(res);
    const idx = jobs.value.findIndex((j) => j.id === row.id);
    if (idx >= 0) jobs.value[idx] = updated;
    message.success(nextVal ? `已启用「${row.name}」调度` : `已暂停「${row.name}」调度`);
  } catch (err) {
    message.error(extractErrorMessage(err, '切换作业启停状态失败'));
  } finally {
    togglingId.value = null;
  }
}

async function handleTrigger(row: SyncJobSummaryResponse, overrideEnvKey?: string) {
  if (!row.id) return;
  openTriggerPopoverId.value = null;
  triggeringId.value = row.id;
  try {
    const res = await apiClient.POST('/api/jobs/{id}/trigger', {
      params: { path: { id: row.id }, query: overrideEnvKey ? { environmentKey: overrideEnvKey } : undefined },
    });
    const run = unwrapApiResponse(res);
    void healthStore.refresh();
    void loadJobs();
    const runId = run.id;
    const envUsed = run.environmentKey ?? overrideEnvKey ?? row.environmentKey ?? '';
    message.success(
      () =>
        h('span', [
          `已触发「${row.name}」(${envUsed})`,
          runId
            ? h(NButton, { text: true, type: 'primary', size: 'tiny', style: 'margin-left:8px;font-weight:600;', onClick: () => router.push(`/runs/${runId}`) }, { default: () => '立即查看监控 →' })
            : null,
        ]),
      { duration: 6000 },
    );
  } catch (err) {
    message.error(extractErrorMessage(err, '触发同步作业失败'));
  } finally {
    triggeringId.value = null;
  }
}

function confirmDelete(row: SyncJobSummaryResponse) {
  if (!row.id || row.isRunning) return;
  dialog.warning({
    title: '确认删除同步作业',
    content: `确定永久删除同步作业「${row.name}」及其所有表任务配置吗？此操作不可撤销。`,
    positiveText: '删除',
    negativeText: '取消',
    onPositiveClick: async () => {
      try {
        unwrapVoidResponse(await apiClient.POST('/api/jobs/{id}/delete', { params: { path: { id: row.id! } } }));
        message.success(`已删除作业「${row.name}」`);
        await loadJobs();
      } catch (err) {
        message.error(extractErrorMessage(err, '删除作业失败'));
      }
    },
  });
}

function renderTriggerAction(row: SyncJobSummaryResponse) {
  const rowId = row.id ?? '';
  const isBusy = triggeringId.value === rowId;
  return h('span', { class: 'trigger-split' }, [
    h(NButton, { size: 'tiny', type: 'primary', secondary: true, loading: isBusy, disabled: Boolean(row.isRunning), onClick: () => handleTrigger(row) }, { icon: () => h(Play, { size: 12 }), default: () => '触发' }),
    h(
      NPopover,
      {
        trigger: 'click',
        placement: 'bottom-end',
        style: 'padding: 6px;',
        show: openTriggerPopoverId.value === rowId,
        'onUpdate:show': (val: boolean) => {
          openTriggerPopoverId.value = val ? rowId : null;
        },
      },
      {
        trigger: () => h(NButton, { size: 'tiny', type: 'primary', secondary: true, disabled: isBusy || Boolean(row.isRunning), style: 'padding: 0 4px;' }, { icon: () => h(ChevronDown, { size: 12 }) }),
        default: () =>
          h('div', { class: 'env-trigger-menu' }, [
            h('div', { class: 'env-trigger-menu__title muted-text' }, '选择执行环境触发'),
            h('button', { type: 'button', class: 'env-trigger-menu__item', onClick: () => handleTrigger(row) }, `默认环境 (${row.environmentKey ?? '—'})`),
            ...envStore.items
              .filter((e) => e.key && e.key !== row.environmentKey)
              .map((env) => h('button', { type: 'button', class: 'env-trigger-menu__item', onClick: () => handleTrigger(row, env.key!) }, `覆盖环境：${env.key} (${env.name ?? ''})`)),
          ]),
      },
    ),
  ]);
}

const columns = computed<DataTableColumns<SyncJobSummaryResponse>>(() => [
  {
    title: '作业名称',
    key: 'name',
    minWidth: 180,
    render: (row) =>
      h('div', { class: 'job-name-cell' }, [
        h('button', { type: 'button', class: 'job-name-link', onClick: () => row.id && router.push(`/jobs/${row.id}/edit`) }, row.name ?? '未命名作业'),
        row.description ? h('div', { class: 'muted-text job-desc', title: row.description }, row.description) : null,
      ]),
  },
  { title: '环境', key: 'environmentKey', width: 84, render: (row) => h(EnvTag, { envKey: row.environmentKey }) },
  {
    title: 'Cron / 下次执行',
    key: 'cronExpression',
    width: 196,
    render: (row) => {
      if (!row.cronExpression) return h('span', { class: 'muted-text' }, '手动触发');
      const nextText = row.nextRunAtUtc
        ? `${formatDateTime(row.nextRunAtUtc)} (${formatRelativeTime(row.nextRunAtUtc)})`
        : row.isEnabled
          ? '等待计算'
          : '已暂停';
      return h('div', { class: 'cron-cell' }, [
        h('span', { class: 'mono cron-expr' }, row.cronExpression),
        h('span', { class: 'muted-text tabular-nums cron-next', title: nextText }, nextText),
      ]);
    },
  },
  { title: '表数', key: 'taskCount', width: 56, align: 'right', render: (row) => h('span', { class: 'mono tabular-nums' }, String(row.taskCount ?? 0)) },
  {
    title: '最近状态',
    key: 'lastRunStatus',
    width: 108,
    render: (row) => {
      const displayStatus = row.isRunning ? 'Running' : row.lastRunStatus;
      if (!displayStatus) return h('span', { class: 'muted-text' }, '从未运行');
      const badge = h(RunStatusBadge, { status: displayStatus });
      return row.lastRunId
        ? h('button', { type: 'button', class: 'status-jump-btn', title: '点击查看最近运行详情', onClick: () => router.push(`/runs/${row.lastRunId}`) }, [badge])
        : badge;
    },
  },
  {
    title: '启用',
    key: 'isEnabled',
    width: 62,
    align: 'center',
    render: (row) => h(NSwitch, { size: 'small', value: Boolean(row.isEnabled), disabled: !canWrite.value, loading: togglingId.value === row.id, onUpdateValue: (v: boolean) => handleToggleEnabled(row, v) }),
  },
  {
    title: '操作',
    key: 'actions',
    width: canWrite.value ? 256 : 132,
    fixed: 'right',
    render: (row) =>
      h(NSpace, { size: 2, wrap: false, align: 'center', class: 'ops-row' }, {
        default: () =>
          canWrite.value
            ? [
                renderTriggerAction(row),
                h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => router.push({ path: '/runs', query: { jobId: row.id } }) }, { icon: () => h(History, { size: 12 }), default: () => '历史' }),
                h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => row.id && router.push(`/jobs/${row.id}/edit`) }, { icon: () => h(Pencil, { size: 12 }), default: () => '编辑' }),
                h(NTooltip, { disabled: !row.isRunning }, {
                  trigger: () => h(NButton, { size: 'tiny', quaternary: true, type: 'error', class: 'op-btn', disabled: Boolean(row.isRunning), onClick: () => confirmDelete(row) }, { icon: () => h(Trash2, { size: 12 }), default: () => '删除' }),
                  default: () => '作业运行中，请先取消活跃运行后再删除',
                }),
              ]
            : [
                h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => router.push({ path: '/runs', query: { jobId: row.id } }) }, { icon: () => h(History, { size: 12 }), default: () => '历史' }),
                h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => row.id && router.push(`/jobs/${row.id}/edit`) }, { icon: () => h(Eye, { size: 12 }), default: () => '查看' }),
              ],
      }),
  },
]);

onMounted(async () => {
  await Promise.all([envStore.ensureLoaded(), loadJobs()]);
});
</script>

<template>
  <div class="page-container">
    <NAlert v-if="!canWrite" type="info" :bordered="false">
      当前为只读角色（Viewer），仅支持浏览同步作业配置、预览目标表 DDL 与查看运行历史，无法新建、启停、触发或删除作业。
    </NAlert>

    <div class="page-toolbar">
      <div class="page-toolbar-group">
        <NInput v-model:value="keyword" size="small" clearable placeholder="搜索作业名称或描述..." style="width: 240px">
          <template #prefix><Search :size="14" class="muted-text" /></template>
        </NInput>
        <NSelect v-model:value="envFilter" size="small" clearable placeholder="全部环境" :options="envFilterOptions" style="width: 170px" />
        <NButton size="small" secondary :loading="loading" @click="loadJobs">
          <template #icon><RefreshCw :size="14" /></template>
          刷新
        </NButton>
      </div>
      <div v-if="canWrite" class="page-toolbar-group">
        <NButton size="small" type="primary" @click="router.push('/jobs/new')">
          <template #icon><Plus :size="15" /></template>
          新建作业
        </NButton>
      </div>
    </div>

    <div class="surface-card table-wrap">
      <!-- 7 列总最小宽 ~942px，1440px 桌面端免滚动完整展示，窄屏通过 scroll-x=960 与右侧固定操作列防裁切 -->
      <NDataTable :columns="columns" :data="filteredJobs" :loading="loading" :row-key="(row: SyncJobSummaryResponse) => row.id ?? row.name ?? ''" :bordered="false" size="small" :scroll-x="960">
        <template #empty>
          <NEmpty :description="canWrite ? '暂无同步作业，点击右上角创建首个 5×5 数据同步任务' : '暂无同步作业'">
            <template v-if="canWrite" #extra><NButton size="small" type="primary" @click="router.push('/jobs/new')">新建作业</NButton></template>
          </NEmpty>
        </template>
      </NDataTable>
    </div>
  </div>
</template>

<style scoped>
.table-wrap { overflow: hidden; }
.job-name-cell { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.job-name-link { border: none; background: transparent; padding: 0; text-align: left; cursor: pointer; color: var(--color-primary); font-weight: 600; font-size: 13px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.job-name-link:hover { text-decoration: underline; }
.job-desc { max-width: 240px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.cron-cell { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.cron-expr { font-size: 12px; color: var(--text-primary); font-weight: 500; }
.cron-next { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.status-jump-btn { border: none; background: transparent; padding: 0; cursor: pointer; display: inline-flex; }
.status-jump-btn:hover { opacity: 0.85; }
.ops-row, .trigger-split { display: inline-flex; align-items: center; gap: 2px; white-space: nowrap; }
.ops-row :deep(.op-btn) { padding: 0 5px; }
.env-trigger-menu { display: flex; flex-direction: column; gap: 2px; min-width: 170px; }
.env-trigger-menu__title { padding: 4px 8px; font-size: 11px; }
.env-trigger-menu__item { border: none; background: transparent; text-align: left; padding: 6px 8px; border-radius: var(--radius-sm); font-size: 12px; color: var(--text-primary); cursor: pointer; }
.env-trigger-menu__item:hover { background-color: var(--bg-hover); color: var(--color-primary); }
</style>
