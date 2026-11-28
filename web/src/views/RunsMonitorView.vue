<script setup lang="ts">
import { computed, h, onMounted, onUnmounted, reactive, ref, watch } from 'vue';
import { useRoute, useRouter, type LocationQueryRaw } from 'vue-router';
import {
  NButton, NDataTable, NEmpty, NPopconfirm, NSelect, NSpace, NTag, useMessage,
  type DataTableColumns, type PaginationProps, type SelectOption,
} from 'naive-ui';
import { RefreshCw } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type { PagedRunsResponse, SyncJobSummaryResponse, SyncRunStatus, SyncRunSummaryResponse } from '@/api/types';
import EnvTag from '@/components/common/EnvTag.vue';
import RunStatusBadge from '@/components/common/RunStatusBadge.vue';
import { useFormatters } from '@/composables/useFormatters';
import { canOperateResource } from '@/constants/auth';
import { RUN_STATUS_META, RUN_STATUS_OPTIONS, isActiveRunStatus } from '@/constants/syncPolicies';
import { useAuthStore } from '@/stores/auth';
import { useHealthStore } from '@/stores/health';

/**
 * 运行历史分页监控页（/runs）：
 * 与 URL 查询串 ?jobId=&status= 双向同步，承接作业页“历史”入口与顶栏活跃状态快捷筛选；
 * 仅对 Queued/Running 活跃运行暴露协作式取消按钮（POST /api/runs/{runId}/cancel）。
 */
const route = useRoute();
const router = useRouter();
const message = useMessage();
const authStore = useAuthStore();
const healthStore = useHealthStore();
const canWrite = computed(() => authStore.canWrite);
const { formatDateTime, formatDuration, formatNumber } = useFormatters();

const loading = ref(false);
const cancellingId = ref<string | null>(null);
const jobs = ref<SyncJobSummaryResponse[]>([]);
const runs = ref<SyncRunSummaryResponse[]>([]);
const totalCount = ref(0);
const page = ref(1);
const pageSize = ref(20);
const selectedJobId = ref<string | null>(null);
const selectedStatus = ref<SyncRunStatus | null>(null);
/** 列表分页/筛选防竞态序号与卸载守卫（BUG-FE-10） */
let loadSeq = 0;
let disposed = false;

const validStatuses = new Set<string>(RUN_STATUS_OPTIONS.map((o) => o.value));
const readQuery = (val: unknown): string | null => {
  const first = Array.isArray(val) ? val[0] : val;
  return typeof first === 'string' && first.trim() ? first.trim() : null;
};
const parseStatus = (val: unknown): SyncRunStatus | null => {
  const raw = readQuery(val);
  return raw && validStatuses.has(raw) ? (raw as SyncRunStatus) : null;
};
const formatTrigger = (src?: string | null): string => {
  const v = src?.trim().toLowerCase();
  if (v === 'manual') return '手动';
  if (v === 'cron') return '定时';
  return src || '—';
};

const jobOptions = computed<SelectOption[]>(() =>
  jobs.value
    .filter((j): j is SyncJobSummaryResponse & { id: string } => Boolean(j.id))
    .map((j) => ({ label: j.name || j.id, value: j.id })),
);

/** 按作业 ID 映射当前用户有效权限，确保仅对 Operate / Owner / Admin 展示活跃运行取消按钮 */
const jobAccessMap = computed(() => {
  const map = new Map<string, SyncJobSummaryResponse['effectiveAccess']>();
  for (const j of jobs.value) {
    if (j.id) map.set(j.id, j.effectiveAccess);
  }
  return map;
});

function canCancelRunRow(row: SyncRunSummaryResponse): boolean {
  if (!row.id || !isActiveRunStatus(row.status)) return false;
  if (authStore.isAdmin) return true;
  if (!canWrite.value) return false;
  if (!row.syncJobId) return false;
  return canOperateResource(jobAccessMap.value.get(row.syncJobId));
}

async function loadJobs() {
  try {
    jobs.value = unwrapApiResponse<SyncJobSummaryResponse[]>(await apiClient.GET('/api/jobs')) ?? [];
  } catch (err) {
    message.error(extractErrorMessage(err, '加载作业筛选项失败'));
  }
}

async function loadRuns() {
  const seq = ++loadSeq;
  loading.value = true;
  try {
    const res = await apiClient.GET('/api/runs', {
      params: {
        query: {
          jobId: selectedJobId.value ?? undefined,
          status: selectedStatus.value ?? undefined,
          page: page.value,
          pageSize: pageSize.value,
        },
      },
    });
    // 丢弃快速切页或切换状态胶囊后才返回的过期响应，避免旧数据覆盖当前页。
    if (disposed || seq !== loadSeq) return;
    const data = unwrapApiResponse<PagedRunsResponse>(res);
    runs.value = data.items ?? [];
    totalCount.value = data.totalCount ?? 0;
  } catch (err) {
    if (disposed || seq !== loadSeq) return;
    message.error(extractErrorMessage(err, '加载运行历史失败'));
  } finally {
    if (!disposed && seq === loadSeq) loading.value = false;
  }
}

/** 同步筛选条件至 URL 查询参数，确保浏览器刷新或分享链接可精准还原筛选视图 */
async function syncQueryAndReload(nextJobId: string | null, nextStatus: SyncRunStatus | null) {
  selectedJobId.value = nextJobId;
  selectedStatus.value = nextStatus;
  page.value = 1;

  const query: LocationQueryRaw = {};
  if (nextJobId) query.jobId = nextJobId;
  if (nextStatus) query.status = nextStatus;
  if (readQuery(route.query.jobId) !== nextJobId || parseStatus(route.query.status) !== nextStatus) {
    await router.replace({ path: '/runs', query });
    return;
  }
  await loadRuns();
}

async function handleCancelRun(runId: string) {
  cancellingId.value = runId;
  try {
    const res = await apiClient.POST('/api/runs/{runId}/cancel', { params: { path: { runId } } });
    const result = unwrapApiResponse(res);
    if (result.cancelSignaled) {
      message.success('已发送协作式取消信号，等待当前批次安全中断');
    } else {
      const label = result.status ? RUN_STATUS_META[result.status].label : '已结束';
      message.info(`未触发取消信号（当前状态：${label}）`);
    }
    await Promise.all([loadRuns(), healthStore.refresh()]);
  } catch (err) {
    message.error(extractErrorMessage(err, '取消运行失败'));
  } finally {
    cancellingId.value = null;
  }
}

const pagination = reactive<PaginationProps>({
  page: 1,
  pageSize: 20,
  itemCount: 0,
  showSizePicker: true,
  pageSizes: [20, 50, 100],
  prefix: ({ itemCount }) => `共 ${formatNumber(itemCount)} 条`,
  onChange: (nextPage: number) => {
    page.value = nextPage;
    void loadRuns();
  },
  onUpdatePageSize: (nextSize: number) => {
    pageSize.value = nextSize;
    page.value = 1;
    void loadRuns();
  },
});

watch([page, pageSize, totalCount], ([p, ps, total]) => {
  pagination.page = p;
  pagination.pageSize = ps;
  pagination.itemCount = total;
});

// 统一监听外部路由查询变化（例如从 /jobs 点“历史”或点顶栏健康胶囊跳转 /runs?status=Running）。
watch(
  () => [route.query.jobId, route.query.status],
  ([qJob, qStatus]) => {
    selectedJobId.value = readQuery(qJob);
    selectedStatus.value = parseStatus(qStatus);
    page.value = 1;
    void loadRuns();
  },
  { immediate: true },
);

onMounted(() => void loadJobs());
onUnmounted(() => {
  disposed = true;
  loadSeq += 1;
});

const columns = computed<DataTableColumns<SyncRunSummaryResponse>>(() => [
  {
    title: '作业名称', key: 'jobNameSnapshot', minWidth: 200, ellipsis: { tooltip: true },
    render(row) {
      const runId = row.id ?? '';
      return h('button', { type: 'button', class: 'run-job-link', onClick: () => runId && void router.push(`/runs/${runId}`) }, [
        h('span', { class: 'run-job-link__name' }, row.jobNameSnapshot || '未命名作业'),
        runId ? h('span', { class: 'run-job-link__id mono' }, `#${runId.slice(0, 8)}`) : null,
      ]);
    },
  },
  { title: '环境', key: 'environmentKey', width: 96, render: (row) => h(EnvTag, { envKey: row.environmentKey }) },
  {
    title: '触发方式', key: 'triggerSource', width: 86,
    render: (row) => h(NTag, { size: 'small', bordered: false, type: row.triggerSource === 'Cron' ? 'info' : 'default' }, () => formatTrigger(row.triggerSource)),
  },
  { title: '状态', key: 'status', width: 108, render: (row) => h(RunStatusBadge, { status: row.status }) },
  {
    title: '表进度', key: 'tables', width: 146,
    render(row) {
      const failed = row.failedTables ?? 0;
      return h('div', { class: 'table-progress-cell mono tabular-nums' }, [
        h('span', `${row.succeededTables ?? 0} / ${row.totalTables ?? 0}`),
        failed > 0 ? h(NTag, { size: 'tiny', type: 'error', bordered: false, round: true }, () => `${failed} 失败`) : null,
      ]);
    },
  },
  {
    title: '读 / 写行数', key: 'rows', width: 164,
    render: (row) => h('span', { class: 'mono tabular-nums' }, `${formatNumber(row.rowsRead)} / ${formatNumber(row.rowsWritten)}`),
  },
  {
    title: '开始时间 / 耗时', key: 'timing', width: 210,
    render(row) {
      const startIso = row.startedAtUtc ?? row.createdAtUtc;
      return h('div', { class: 'timing-cell mono tabular-nums' }, [
        h('span', formatDateTime(startIso)),
        h('span', { class: 'muted-text' }, formatDuration(startIso, row.finishedAtUtc)),
      ]);
    },
  },
  {
    title: '操作', key: 'actions', width: 118, fixed: 'right',
    render(row) {
      const runId = row.id ?? '';
      const canCancel = canCancelRunRow(row);
      return h(NSpace, { size: 6, align: 'center' }, () => [
        h(NButton, { size: 'tiny', quaternary: true, type: 'primary', disabled: !runId, onClick: () => runId && void router.push(`/runs/${runId}`) }, () => '详情'),
        canCancel
          ? h(NPopconfirm, { positiveText: '确认取消', negativeText: '再等等', onPositiveClick: () => handleCancelRun(runId) }, {
              default: () => '确认向该活跃运行发送协作式取消信号？',
              trigger: () => h(NButton, { size: 'tiny', quaternary: true, type: 'error', loading: cancellingId.value === runId }, () => '取消'),
            })
          : null,
      ]);
    },
  },
]);
</script>

<template>
  <div class="page-container">
    <div class="page-toolbar">
      <div class="page-toolbar-group">
        <NSelect
          :value="selectedJobId"
          :options="jobOptions"
          placeholder="筛选同步作业"
          clearable
          filterable
          size="small"
          class="job-filter-select"
          @update:value="(val) => void syncQueryAndReload((val as string | null) ?? null, selectedStatus)"
        />
        <div class="status-pills" role="group" aria-label="按运行状态筛选">
          <button
            type="button"
            class="status-pill"
            :class="{ 'status-pill--active': selectedStatus === null }"
            @click="void syncQueryAndReload(selectedJobId, null)"
          >
            全部
          </button>
          <button
            v-for="opt in RUN_STATUS_OPTIONS"
            :key="opt.value"
            type="button"
            class="status-pill"
            :class="{ 'status-pill--active': selectedStatus === opt.value }"
            @click="void syncQueryAndReload(selectedJobId, opt.value)"
          >
            {{ opt.label }}
          </button>
        </div>
      </div>

      <NButton size="small" secondary :loading="loading" @click="void loadRuns()">
        <template #icon><RefreshCw :size="14" /></template>
        刷新
      </NButton>
    </div>

    <div class="surface-card runs-table-card">
      <NDataTable
        remote
        :columns="columns"
        :data="runs"
        :loading="loading"
        :pagination="pagination"
        :row-key="(row: SyncRunSummaryResponse) => row.id ?? ''"
        :scroll-x="1100"
        size="small"
      >
        <template #empty>
          <NEmpty
            :description="
              !canWrite && jobs.length === 0
                ? '暂无已授权作业的运行记录，请联系管理员或作业负责人为您分配查看权限'
                : '暂无符合条件的同步运行记录'
            "
          />
        </template>
      </NDataTable>
    </div>
  </div>
</template>

<style scoped>
.job-filter-select { width: 220px; }
.status-pills { display: flex; align-items: center; gap: 4px; flex-wrap: wrap; }
.status-pill { padding: 4px 10px; border-radius: 999px; border: 1px solid var(--border-color); background-color: var(--bg-surface); color: var(--text-secondary); font-size: 12px; cursor: pointer; transition: all 0.15s ease; }
.status-pill:hover { border-color: var(--border-strong); color: var(--text-primary); }
.status-pill--active { border-color: var(--color-primary); background-color: var(--color-primary-soft); color: var(--color-primary); font-weight: 600; }
.runs-table-card { padding: 8px 10px 12px; overflow: hidden; }
:deep(.run-job-link) { display: inline-flex; align-items: center; gap: 6px; padding: 0; border: none; background: transparent; color: var(--color-primary); cursor: pointer; font-size: 13px; text-align: left; max-width: 100%; }
:deep(.run-job-link:hover .run-job-link__name) { text-decoration: underline; }
:deep(.run-job-link__name) { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
:deep(.run-job-link__id) { font-size: 11px; color: var(--text-muted); flex-shrink: 0; }
:deep(.table-progress-cell) { display: inline-flex; align-items: center; gap: 6px; }
:deep(.timing-cell) { display: inline-flex; align-items: center; gap: 8px; font-size: 12px; }
</style>
