<script setup lang="ts">
import { computed, h, onMounted, onUnmounted, reactive, ref, watch } from 'vue';
import { useRouter } from 'vue-router';
import {
  NButton, NDataTable, NEmpty, NInput, NPopover, NSelect, NSpace, NSwitch, NTag, NTooltip,
  type DataTableColumns, type PaginationProps, useDialog, useMessage,
} from 'naive-ui';
import { ChevronDown, Eye, History, Pencil, Play, Plus, RefreshCw, Search, Share2, Trash2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type { SyncJobSummaryResponse } from '@/api/types';
import { formatDateTime, formatNumber, formatRelativeTime } from '@/composables/useFormatters';
import {
  canEditResource,
  canOperateResource,
  canShareResource,
} from '@/constants/auth';
import { useAuthStore } from '@/stores/auth';
import { useEnvironmentStore } from '@/stores/environments';
import { useHealthStore } from '@/stores/health';
import EnvTag from '@/components/common/EnvTag.vue';
import RunStatusBadge from '@/components/common/RunStatusBadge.vue';
import JobShareModal from '@/components/jobs/JobShareModal.vue';
import JobTasksExpandPanel from '@/components/jobs/JobTasksExpandPanel.vue';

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
const totalCount = ref(0);
const page = ref(1);
const pageSize = ref(20);
const scopeFilter = ref<'ALL' | 'MINE' | 'SHARED'>('ALL');
const keyword = ref('');
const envFilter = ref<string | null>(null);
let loadSeq = 0;
let disposed = false;
let keywordTimer: ReturnType<typeof setTimeout> | null = null;
const togglingId = ref<string | null>(null);
const triggeringId = ref<string | null>(null);
/** 受控记录当前展开环境覆盖触发浮层的作业 ID，点击任意触发项后立即关闭（BUG-FE-10） */
const openTriggerPopoverId = ref<string | null>(null);
const expandedRowKeys = ref<string[]>([]);

function toggleRowExpand(rowId?: string) {
  if (!rowId) return;
  if (expandedRowKeys.value.includes(rowId)) {
    expandedRowKeys.value = expandedRowKeys.value.filter((id) => id !== rowId);
  } else {
    expandedRowKeys.value = [...expandedRowKeys.value, rowId];
  }
}

// 作业共享弹窗独立实例控制
const shareModalShow = ref(false);
const shareModalMounted = ref(false);
const shareModalKey = ref(0);
const sharingJob = ref<SyncJobSummaryResponse | null>(null);

const isOwnedByMe = (job: SyncJobSummaryResponse) =>
  Boolean(authStore.user?.id && job.ownerUserId && job.ownerUserId === authStore.user.id);

const isSharedToMe = (job: SyncJobSummaryResponse) =>
  !isOwnedByMe(job) && (job.effectiveAccess === 'Operate' || job.effectiveAccess === 'ReadOnly');

const envFilterOptions = computed(() => {
  if (canWrite.value && envStore.items.length > 0) {
    return [
      { label: '全部环境', value: '__ALL__' },
      ...envStore.items.map((e) => ({ label: `${e.key} · ${e.name ?? ''}`, value: e.key ?? '' })),
    ];
  }
  // Viewer 禁止调用 /api/environments，直接从已授权作业列表提取环境筛选项，确保零 403。
  const keys = Array.from(new Set(jobs.value.map((j) => j.environmentKey).filter((k): k is string => Boolean(k))));
  return [{ label: '全部环境', value: '__ALL__' }, ...keys.map((k) => ({ label: k, value: k }))];
});

const hasActiveFilter = computed(() =>
  Boolean(keyword.value.trim())
  || Boolean(envFilter.value && envFilter.value !== '__ALL__')
  || (canWrite.value && scopeFilter.value !== 'ALL'),
);

function openShareModal(row: SyncJobSummaryResponse) {
  if (!row.id) return;
  sharingJob.value = row;
  shareModalKey.value += 1;
  shareModalMounted.value = true;
  shareModalShow.value = true;
}

function handleShareModalAfterLeave() {
  if (!shareModalShow.value) {
    shareModalMounted.value = false;
    sharingJob.value = null;
  }
}

async function handleOwnerTransferred() {
  const currentId = sharingJob.value?.id;
  await loadJobs();
  if (currentId) {
    // 过户后实时同步弹窗绑定的负责人信息，避免弹窗未关闭前仍显示旧负责人。
    const refreshed = jobs.value.find((j) => j.id === currentId);
    if (refreshed) sharingJob.value = refreshed;
  }
}

async function loadJobs() {
  const seq = ++loadSeq;
  loading.value = true;
  try {
    const q = keyword.value.trim();
    const env = envFilter.value && envFilter.value !== '__ALL__' ? envFilter.value : undefined;
    const scope = canWrite.value && scopeFilter.value !== 'ALL' ? scopeFilter.value : undefined;
    const res = await apiClient.GET('/api/jobs/paged', {
      params: {
        query: {
          keyword: q || undefined,
          environmentKey: env,
          scope,
          page: page.value,
          pageSize: pageSize.value,
        },
      },
    });
    const data = unwrapApiResponse(res);
    if (disposed || seq !== loadSeq) return;
    const items = data.items ?? [];
    const total = data.totalCount ?? 0;
    // 若删除或筛选导致当前页越界，自动回退到最后一有效页重新加载。
    if (page.value > 1 && items.length === 0 && total > 0) {
      page.value = Math.max(1, Math.ceil(total / pageSize.value));
      void loadJobs();
      return;
    }
    jobs.value = items;
    totalCount.value = total;
  } catch (err) {
    if (!disposed && seq === loadSeq) {
      message.error(extractErrorMessage(err, '加载同步作业列表失败'));
    }
  } finally {
    if (!disposed && seq === loadSeq) {
      loading.value = false;
    }
  }
}

const pagination = reactive<PaginationProps>({
  page: 1,
  pageSize: 20,
  itemCount: 0,
  showSizePicker: true,
  pageSizes: [10, 20, 50, 100],
  prefix: ({ itemCount }) => `共 ${formatNumber(itemCount)} 条作业`,
  onChange: (nextPage: number) => {
    page.value = nextPage;
    expandedRowKeys.value = [];
    void loadJobs();
  },
  onUpdatePageSize: (nextSize: number) => {
    pageSize.value = nextSize;
    page.value = 1;
    expandedRowKeys.value = [];
    void loadJobs();
  },
});

watch([page, pageSize, totalCount], ([p, ps, total]) => {
  pagination.page = p;
  pagination.pageSize = ps;
  pagination.itemCount = total;
});

watch([scopeFilter, envFilter], () => {
  page.value = 1;
  expandedRowKeys.value = [];
  void loadJobs();
});

watch(keyword, () => {
  if (keywordTimer) clearTimeout(keywordTimer);
  keywordTimer = setTimeout(() => {
    page.value = 1;
    expandedRowKeys.value = [];
    void loadJobs();
  }, 250);
});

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
    type: 'expand',
    expandable: (row) => (row.taskSummaries?.length ?? 0) > 0,
    renderExpand: (row) =>
      h(JobTasksExpandPanel, {
        jobId: row.id ?? '',
        tasks: row.taskSummaries ?? [],
        canEdit: canEditResource(row.effectiveAccess),
        onLocateTask: (taskId: string) => {
          if (row.id) {
            void router.push({ path: `/jobs/${row.id}/edit`, query: { taskId } });
          }
        },
      }),
  },
  {
    title: '作业名称',
    key: 'name',
    minWidth: 210,
    render: (row) => {
      // 仅对非自建共享作业贴轻量标签（共享·只读 / 共享·运维），自己建的不贴标保持视觉干净。
      const showSharedTag = isSharedToMe(row);
      const sharedLabel = row.effectiveAccess === 'Operate' ? '共享·运维' : '共享·只读';
      const sharedType = row.effectiveAccess === 'Operate' ? 'info' : 'default';
      return h('div', { class: 'job-name-cell' }, [
        h('div', { class: 'job-name-row' }, [
          h('button', { type: 'button', class: 'job-name-link', onClick: () => row.id && router.push(`/jobs/${row.id}/edit`) }, row.name ?? '未命名作业'),
          showSharedTag ? h(NTag, { size: 'tiny', type: sharedType, bordered: false }, () => sharedLabel) : null,
        ]),
        row.description ? h('div', { class: 'muted-text job-desc', title: row.description }, row.description) : null,
      ]);
    },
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
  {
    title: '任务数',
    key: 'taskCount',
    width: 68,
    align: 'right',
    render: (row) =>
      h(
        'button',
        {
          type: 'button',
          class: 'task-count-toggle mono tabular-nums',
          title: '点击展开/收起该作业内的同步任务明细',
          onClick: () => toggleRowExpand(row.id),
        },
        String(row.taskCount ?? 0),
      ),
  },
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
    render: (row) =>
      h(NSwitch, {
        size: 'small',
        value: Boolean(row.isEnabled),
        // 严格消费后端 effectiveAccess：Admin / Owner / Operate 允许启停，ReadOnly 禁用。
        disabled: !canOperateResource(row.effectiveAccess),
        loading: togglingId.value === row.id,
        onUpdateValue: (v: boolean) => handleToggleEnabled(row, v),
      }),
  },
  {
    title: '操作',
    key: 'actions',
    width: canWrite.value ? 306 : 132,
    fixed: 'right',
    render: (row) => {
      // 统一按后端 DTO 下发的 effectiveAccess 控制全部行操作按钮，彻底消除角色硬猜。
      const allowEdit = canEditResource(row.effectiveAccess);
      const allowOperate = canOperateResource(row.effectiveAccess);
      const allowShare = canShareResource(row.effectiveAccess);
      return h(NSpace, { size: 2, wrap: false, align: 'center', class: 'ops-row' }, {
        default: () => [
          allowOperate ? renderTriggerAction(row) : null,
          h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => router.push({ path: '/runs', query: { jobId: row.id } }) }, { icon: () => h(History, { size: 12 }), default: () => '历史' }),
          allowEdit
            ? h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => row.id && router.push(`/jobs/${row.id}/edit`) }, { icon: () => h(Pencil, { size: 12 }), default: () => '编辑' })
            : h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => row.id && router.push(`/jobs/${row.id}/edit`) }, { icon: () => h(Eye, { size: 12 }), default: () => '查看' }),
          allowShare
            ? h(NButton, { size: 'tiny', quaternary: true, class: 'op-btn', onClick: () => openShareModal(row) }, { icon: () => h(Share2, { size: 12 }), default: () => '共享' })
            : null,
          allowEdit
            ? h(NTooltip, { disabled: !row.isRunning }, {
                trigger: () => h(NButton, { size: 'tiny', quaternary: true, type: 'error', class: 'op-btn', disabled: Boolean(row.isRunning), onClick: () => confirmDelete(row) }, { icon: () => h(Trash2, { size: 12 }), default: () => '删除' }),
                default: () => '作业运行中，请先取消活跃运行后再删除',
              })
            : null,
        ],
      });
    },
  },
]);

onMounted(async () => {
  // Viewer 禁止调用 /api/environments，确保首屏零 403。
  if (canWrite.value) {
    await Promise.all([envStore.ensureLoaded().catch(() => undefined), loadJobs()]);
  } else {
    await loadJobs();
  }
});

onUnmounted(() => {
  disposed = true;
  loadSeq += 1;
  if (keywordTimer) {
    clearTimeout(keywordTimer);
    keywordTimer = null;
  }
});
</script>

<template>
  <div class="page-container">
    <div class="page-toolbar">
      <div class="page-toolbar-group">
        <!-- 轻量作业归属筛选胶囊：仅运维与管理员展示；Viewer 直接查看被授权列表 -->
        <div v-if="canWrite" class="scope-pills" role="group" aria-label="按作业归属筛选">
          <button type="button" class="scope-pill" :class="{ 'is-active': scopeFilter === 'ALL' }" @click="scopeFilter = 'ALL'">
            全部
          </button>
          <button type="button" class="scope-pill" :class="{ 'is-active': scopeFilter === 'MINE' }" @click="scopeFilter = 'MINE'">
            我创建的
          </button>
          <button type="button" class="scope-pill" :class="{ 'is-active': scopeFilter === 'SHARED' }" @click="scopeFilter = 'SHARED'">
            共享给我
          </button>
        </div>

        <NInput v-model:value="keyword" size="small" clearable placeholder="搜索作业名称或描述..." style="width: 220px">
          <template #prefix><Search :size="14" class="muted-text" /></template>
        </NInput>
        <NSelect v-model:value="envFilter" size="small" clearable placeholder="全部环境" :options="envFilterOptions" style="width: 160px" />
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
      <NDataTable remote :columns="columns" :data="jobs" :loading="loading" :pagination="pagination" :row-key="(row: SyncJobSummaryResponse) => row.id ?? row.name ?? ''"
        v-model:expanded-row-keys="expandedRowKeys" :bordered="false" size="small" :scroll-x="1040">
        <template #empty>
          <NEmpty
            :description="
              hasActiveFilter
                ? '暂无符合筛选条件的同步作业'
                : !canWrite && totalCount === 0
                  ? '暂无已授权的同步作业，请联系管理员或作业负责人为您分配查看权限'
                  : '暂无同步作业，点击右上角创建首个 5×5 数据同步任务'
            "
          >
            <template v-if="canWrite && !hasActiveFilter" #extra><NButton size="small" type="primary" @click="router.push('/jobs/new')">新建作业</NButton></template>
          </NEmpty>
        </template>
      </NDataTable>
    </div>

    <JobShareModal
      v-if="shareModalMounted && sharingJob?.id"
      :key="shareModalKey"
      v-model:show="shareModalShow"
      :job-id="sharingJob.id"
      :job-name="sharingJob.name"
      :owner-user-id="sharingJob.ownerUserId"
      :owner-display-name="sharingJob.ownerDisplayName"
      :owner-username="sharingJob.ownerUsername"
      @owner-transferred="() => void handleOwnerTransferred()"
      @after-leave="handleShareModalAfterLeave"
    />
  </div>
</template>

<style scoped>
.scope-pills { display: inline-flex; align-items: center; padding: 2px; border: 1px solid var(--border-color); border-radius: var(--radius-sm); background: var(--bg-surface-muted); gap: 2px; }
.scope-pill { padding: 3px 10px; border: none; border-radius: calc(var(--radius-sm) - 1px); background: transparent; color: var(--text-secondary); font-size: 12px; font-weight: 500; cursor: pointer; white-space: nowrap; }
.scope-pill:hover { color: var(--text-primary); }
.scope-pill.is-active { background: var(--bg-surface); color: var(--color-primary); font-weight: 600; box-shadow: 0 1px 2px rgba(15, 23, 42, 0.06); }
.table-wrap { overflow: hidden; }
.job-name-cell { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.job-name-row { display: inline-flex; align-items: center; gap: 6px; min-width: 0; max-width: 100%; }
.job-name-link { border: none; background: transparent; padding: 0; text-align: left; cursor: pointer; color: var(--color-primary); font-weight: 600; font-size: 13px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.job-name-link:hover { text-decoration: underline; }
.job-desc { max-width: 240px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.cron-cell { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.cron-expr { font-size: 12px; color: var(--text-primary); font-weight: 500; }
.cron-next { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.status-jump-btn { border: none; background: transparent; padding: 0; cursor: pointer; display: inline-flex; }
.status-jump-btn:hover { opacity: 0.85; }
:deep(.ops-row), :deep(.trigger-split) { display: inline-flex; align-items: center; gap: 2px; white-space: nowrap; flex-wrap: nowrap; }
:deep(.ops-row .op-btn) { padding: 0 5px; }
.env-trigger-menu { display: flex; flex-direction: column; gap: 2px; min-width: 170px; }
.env-trigger-menu__title { padding: 4px 8px; font-size: 11px; }
.env-trigger-menu__item { border: none; background: transparent; text-align: left; padding: 6px 8px; border-radius: var(--radius-sm); font-size: 12px; color: var(--text-primary); cursor: pointer; }
.env-trigger-menu__item:hover { background-color: var(--bg-hover); color: var(--color-primary); }
.task-count-toggle { border: none; background: transparent; padding: 2px 6px; border-radius: var(--radius-sm); cursor: pointer; color: var(--color-primary); font-weight: 600; }
.task-count-toggle:hover { background: var(--bg-active); }
</style>
