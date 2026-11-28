<script setup lang="ts">
import { computed, h, onUnmounted, ref, watch } from 'vue';
import { RouterLink, useRoute } from 'vue-router';
import { NButton, NDataTable, NEmpty, NSpin, NTag, NTooltip, useDialog, useMessage, type DataTableColumns } from 'naive-ui';
import { AlertCircle, Copy, FileText, RefreshCw, XCircle } from 'lucide-vue-next';
import { ApiProblemError, apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type { ResourceAccessLevel, SyncRunDetailResponse, SyncRunStatus, SyncTableRunLog } from '@/api/types';
import EnvTag from '@/components/common/EnvTag.vue';
import RunStatusBadge from '@/components/common/RunStatusBadge.vue';
import SyncModeBadge from '@/components/common/SyncModeBadge.vue';
import DiagnosticDrawer from '@/components/runs/DiagnosticDrawer.vue';
import { useAdaptivePolling } from '@/composables/useAdaptivePolling';
import { useClipboard } from '@/composables/useClipboard';
import { useFormatters } from '@/composables/useFormatters';
import { canOperateResource } from '@/constants/auth';
import { RUN_STATUS_META, isActiveRunStatus, isTerminalRunStatus } from '@/constants/syncPolicies';
import { useAuthStore } from '@/stores/auth';
import { useHealthStore } from '@/stores/health';
import { useUiStore } from '@/stores/ui';

/**
 * 单次运行详情与实时监控页（/runs/:runId）：
 * 严格状态机控制：仅 Queued/Running 活跃态启动 2s 串行轮询（后台降频 6s）并显示取消按钮；
 * 一旦进入终态（Succeeded/PartiallyFailed/Failed/Cancelled），立即停止轮询、隐藏轮询指示与取消按钮，
 * 切换展示完成时间与总耗时，确保零无效请求与零终态误操作。
 */
const route = useRoute();
const dialog = useDialog();
const message = useMessage();
const uiStore = useUiStore();
const authStore = useAuthStore();
const healthStore = useHealthStore();
const parentJobAccess = ref<ResourceAccessLevel | null>(null);
const canCancelRun = computed(() => {
  if (authStore.isAdmin) return true;
  if (!authStore.canWrite) return false;
  return canOperateResource(parentJobAccess.value);
});
const { copyText } = useClipboard();
const { formatDateTime, formatDuration, formatNumber, formatTimeOnly } = useFormatters();

const initialLoading = ref(true);
const refreshing = ref(false);
const cancelling = ref(false);
const loadError = ref<string | null>(null);
const run = ref<SyncRunDetailResponse | null>(null);
const nowTick = ref(Date.now());
const drawer = ref({ show: false, title: '', status: null as SyncRunStatus | null, errorSummary: null as string | null, diagnosticExcerpt: null as string | null, filePrefix: 'diagnostic' });

const runId = computed(() => (Array.isArray(route.params.runId) ? (route.params.runId[0] ?? '') : String(route.params.runId ?? '')));
const shortRunId = computed(() => runId.value.slice(0, 8));
const isActive = computed(() => isActiveRunStatus(run.value?.status));
const isTerminal = computed(() => isTerminalRunStatus(run.value?.status));
const hasRunDiag = computed(() => Boolean(run.value?.errorSummary?.trim() || run.value?.diagnosticExcerpt?.trim()));

/** 按 executionStage 升序、sourceTable 升序稳定排列子表执行明细 */
const sortedTableLogs = computed<SyncTableRunLog[]>(() =>
  [...(run.value?.tableLogs ?? [])].sort((a, b) => ((a.executionStage ?? 0) - (b.executionStage ?? 0)) || (a.sourceTable ?? '').localeCompare(b.sourceTable ?? '')),
);

/** 6px 多段进度条宽度占比：绿（成功）/ 红（失败）/ 蓝（进行中） */
const progressSegs = computed(() => {
  const total = run.value?.totalTables ?? 0;
  if (total <= 0) return { ok: 0, err: 0, run: 0 };
  const ok = Math.min(total, run.value?.succeededTables ?? 0);
  const err = Math.min(total - ok, run.value?.failedTables ?? 0);
  const activeCount = isActive.value ? Math.min(Math.max(0, total - ok - err), sortedTableLogs.value.filter((t) => t.status === 'Running').length) : 0;
  return { ok: (ok / total) * 100, err: (err / total) * 100, run: (activeCount / total) * 100 };
});

const elapsedDuration = computed(() => {
  void nowTick.value;
  return formatDuration(run.value?.startedAtUtc ?? run.value?.createdAtUtc, run.value?.finishedAtUtc);
});

const triggerLabel = computed(() => {
  const v = run.value?.triggerSource?.trim().toLowerCase();
  return v === 'manual' ? '手动触发' : v === 'cron' ? '定时调度' : run.value?.triggerSource || '未知触发';
});

const { start: startPolling, stop: stopPolling } = useAdaptivePolling(async () => fetchRunDetail(false), { visibleIntervalMs: 2000, hiddenIntervalMs: 6000, immediate: false });

/** 递增请求序号与卸载标记（BUG-FE-03）：丢弃离开页面或切换 runId 后的过期响应，严防复活轮询与脏写 */
let requestSeq = 0;
let disposed = false;
let resolvedAccessJobId: string | null = null;

async function ensureParentJobAccess(syncJobId?: string | null, seq?: number) {
  if (authStore.isAdmin || !authStore.canWrite || !syncJobId || resolvedAccessJobId === syncJobId) {
    return;
  }
  resolvedAccessJobId = syncJobId;
  try {
    const jobRes = await apiClient.GET('/api/jobs/{id}', { params: { path: { id: syncJobId } } });
    if (disposed || (seq !== undefined && seq !== requestSeq)) return;
    const job = unwrapApiResponse(jobRes);
    parentJobAccess.value = job.effectiveAccess ?? 'ReadOnly';
  } catch {
    if (!disposed) parentJobAccess.value = 'ReadOnly';
  }
}

async function fetchRunDetail(isInitial: boolean) {
  const targetRunId = runId.value;
  if (!targetRunId || disposed) return;
  const seq = ++requestSeq;
  if (isInitial) { initialLoading.value = true; loadError.value = null; } else { refreshing.value = true; }
  const wasActive = isActiveRunStatus(run.value?.status);
  try {
    const res = await apiClient.GET('/api/runs/{runId}', { params: { path: { runId: targetRunId } } });
    if (disposed || seq !== requestSeq) return;
    const detail = unwrapApiResponse<SyncRunDetailResponse>(res);
    run.value = detail;
    nowTick.value = Date.now();
    loadError.value = null;
    if (detail.syncJobId) {
      void ensureParentJobAccess(detail.syncJobId, seq);
    }
    // 严格终态停表：活跃态维持 2s 轮询，任一终态立即停表并同步刷新顶栏活跃计数。
    if (isActiveRunStatus(detail.status)) { startPolling(); } else { stopPolling(); if (wasActive) void healthStore.refresh(); }
  } catch (err) {
    if (disposed || seq !== requestSeq) return;
    const msg = extractErrorMessage(err, '加载运行详情失败');
    if (isInitial || (err instanceof ApiProblemError && err.status === 404)) { loadError.value = msg; stopPolling(); } else { message.error(msg); }
  } finally {
    if (!disposed && seq === requestSeq) {
      initialLoading.value = false;
      refreshing.value = false;
    }
  }
}

function openDiag(title: string, status: SyncRunStatus | null | undefined, errorSummary: string | null | undefined, diagnosticExcerpt: string | null | undefined, filePrefix: string) {
  drawer.value = { show: true, title, status: status ?? null, errorSummary: errorSummary ?? null, diagnosticExcerpt: diagnosticExcerpt ?? null, filePrefix };
}

function confirmCancelRun() {
  const targetRunId = runId.value;
  if (!targetRunId || !isActive.value) return;
  dialog.warning({
    title: '确认取消本次运行',
    content: '将向执行引擎发送协作式取消信号，安全中断读写流并保留生产目标表不受损，是否继续？',
    positiveText: '确认取消运行',
    negativeText: '继续执行',
    onPositiveClick: async () => {
      cancelling.value = true;
      try {
        const res = await apiClient.POST('/api/runs/{runId}/cancel', { params: { path: { runId: targetRunId } } });
        if (disposed) return;
        const result = unwrapApiResponse(res);
        if (result.cancelSignaled) {
          message.success('取消信号已送达（cancelSignaled = true），等待运行安全收敛');
        } else {
          message.info(`未触发新取消信号（cancelSignaled = false，当前状态：${result.status ? RUN_STATUS_META[result.status].label : '已结束'}）`);
        }
        await Promise.all([fetchRunDetail(false), healthStore.refresh()]);
      } catch (err) {
        if (!disposed) message.error(extractErrorMessage(err, '发送取消信号失败'));
      } finally {
        if (!disposed) cancelling.value = false;
      }
    },
  });
}

watch(runId, (nextId) => {
  requestSeq += 1;
  resolvedAccessJobId = null;
  parentJobAccess.value = null;
  stopPolling();
  drawer.value.show = false;
  run.value = null;
  loadError.value = null;
  uiStore.setBreadcrumbLabel(nextId ? `运行详情 #${nextId.slice(0, 8)}` : '运行详情');
  if (nextId) void fetchRunDetail(true);
}, { immediate: true });

onUnmounted(() => {
  disposed = true;
  requestSeq += 1;
  stopPolling();
  uiStore.setBreadcrumbLabel(null);
});

const tableColumns = computed<DataTableColumns<SyncTableRunLog>>(() => [
  { title: 'Stage', key: 'executionStage', width: 74, render: (row) => h('span', { class: 'stage-chip mono' }, `S${row.executionStage ?? 1}`) },
  { title: '源表 → 目标表', key: 'tablePair', minWidth: 230, ellipsis: { tooltip: true }, render: (row) => h('span', { class: 'mono' }, `${row.sourceTable || '—'} → ${row.targetTable || '—'}`) },
  { title: '模式', key: 'syncMode', width: 94, render: (row) => h(SyncModeBadge, { mode: row.syncMode }) },
  { title: '状态', key: 'status', width: 104, render: (row) => h(RunStatusBadge, { status: row.status }) },
  {
    title: '重试', key: 'attemptCount', width: 68,
    render: (row) => (row.attemptCount ?? 1) > 1
      ? h(NTag, { size: 'tiny', type: 'warning', bordered: false, round: true }, () => `${row.attemptCount} 次`)
      : h('span', { class: 'mono muted-text tabular-nums' }, String(row.attemptCount ?? 1)),
  },
  {
    title: '读 / 写行数', key: 'rows', width: 162,
    render: (row) => h(NTooltip, { trigger: 'hover' }, {
      trigger: () => h('span', { class: 'mono tabular-nums' }, `${formatNumber(row.rowsRead)} / ${formatNumber(row.rowsWritten)}`),
      default: () => `已处理批次数：${formatNumber(row.batchesProcessed)}`,
    }),
  },
  {
    title: '推进水位线', key: 'newWatermarkValue', width: 152, ellipsis: { tooltip: true },
    render: (row) => row.newWatermarkValue ? h('span', { class: 'mono tabular-nums' }, row.newWatermarkValue) : h('span', { class: 'muted-text' }, '—'),
  },
  {
    title: '自增校准', key: 'autoIncrementReseededTo', width: 132,
    render: (row) => row.autoIncrementReseededTo != null
      ? h('span', { class: 'reseed-pill mono tabular-nums' }, `→ ${formatNumber(row.autoIncrementReseededTo)}`)
      : h('span', { class: 'muted-text' }, '—'),
  },
  {
    title: '诊断', key: 'diagnostics', width: 88, fixed: 'right',
    render(row) {
      if (!row.errorSummary?.trim() && !row.diagnosticExcerpt?.trim()) return h('span', { class: 'muted-text' }, '—');
      return h(NButton, {
        size: 'tiny', quaternary: true, type: 'error',
        onClick: () => openDiag(`${row.sourceTable || '未知源表'} → ${row.targetTable || '未知目标表'}`, row.status, row.errorSummary, row.diagnosticExcerpt, `run-${shortRunId.value}-${row.targetTable || row.sourceTable || 'table'}`),
      }, () => '查看日志');
    },
  },
]);
</script>

<template>
  <div class="page-container">
    <NSpin :show="initialLoading">
      <div v-if="loadError && !run" class="surface-card error-fallback">
        <NEmpty :description="loadError">
          <template #extra><NButton size="small" type="primary" @click="void fetchRunDetail(true)">重试加载</NButton></template>
        </NEmpty>
      </div>

      <template v-else-if="run">
        <section class="surface-card summary-card">
          <div class="summary-row1">
            <div class="summary-identity">
              <RouterLink v-if="run.syncJobId" :to="`/jobs/${run.syncJobId}/edit`" class="job-title-link">{{ run.jobNameSnapshot || '未命名作业' }}</RouterLink>
              <span v-else class="job-title-plain">{{ run.jobNameSnapshot || '未命名作业' }}</span>
              <RunStatusBadge :status="run.status" size="medium" />
              <EnvTag :env-key="run.environmentKey" />
              <NTag size="small" :bordered="false">{{ triggerLabel }}</NTag>
              <button v-if="run.id" type="button" class="run-id-chip mono" :title="`点击复制完整 Run ID: ${run.id}`" @click="void copyText(run.id, '运行 ID 已复制')">
                <span>#{{ shortRunId }}</span><Copy :size="11" />
              </button>
            </div>

            <div class="summary-controls">
              <template v-if="isActive">
                <span class="polling-pill"><span class="polling-pill__dot" aria-hidden="true" /><span>2s 轮询</span></span>
                <NButton v-if="canCancelRun" size="small" type="error" secondary :loading="cancelling" @click="confirmCancelRun">
                  <template #icon><XCircle :size="14" /></template>取消运行
                </NButton>
                <NTag v-else size="small" :bordered="false">只读模式 · 不可取消</NTag>
              </template>
              <template v-else-if="isTerminal">
                <span class="terminal-meta mono tabular-nums">已完成 · {{ formatDateTime(run.finishedAtUtc) }} · 总耗时 {{ elapsedDuration }}</span>
                <NButton size="small" quaternary :loading="refreshing" @click="void fetchRunDetail(false)"><template #icon><RefreshCw :size="14" /></template></NButton>
              </template>
            </div>
          </div>

          <div class="summary-metrics">
            <div class="metrics-strip">
              <div class="metric-item"><span class="metric-item__label">表进度</span><span class="metric-item__value mono tabular-nums">{{ run.succeededTables ?? 0 }} / {{ run.totalTables ?? 0 }}<span v-if="(run.failedTables ?? 0) > 0" class="metric-failed">({{ run.failedTables }} 失败)</span></span></div>
              <div class="metric-item"><span class="metric-item__label">读取行数</span><span class="metric-item__value mono tabular-nums">{{ formatNumber(run.rowsRead) }}</span></div>
              <div class="metric-item"><span class="metric-item__label">写入行数</span><span class="metric-item__value mono tabular-nums">{{ formatNumber(run.rowsWritten) }}</span></div>
              <div class="metric-item"><span class="metric-item__label">批次</span><span class="metric-item__value mono tabular-nums">{{ formatNumber(run.batchesProcessed) }}</span></div>
              <div class="metric-item"><span class="metric-item__label">耗时</span><span class="metric-item__value mono tabular-nums">{{ elapsedDuration }}</span></div>
            </div>
            <span class="heartbeat-text mono tabular-nums">最后心跳 {{ formatTimeOnly(run.lastHeartbeatUtc) }}</span>
          </div>

          <div class="progress-track" aria-label="表执行进度条">
            <div class="progress-seg progress-seg--ok" :style="{ width: `${progressSegs.ok}%` }" />
            <div class="progress-seg progress-seg--err" :style="{ width: `${progressSegs.err}%` }" />
            <div class="progress-seg progress-seg--run" :style="{ width: `${progressSegs.run}%` }" />
          </div>

          <div v-if="hasRunDiag" class="run-error-bar" role="alert">
            <div class="run-error-bar__msg"><AlertCircle :size="15" class="run-error-bar__icon" /><span>{{ run.errorSummary || '本次运行产生运行级异常诊断信息' }}</span></div>
            <NButton size="tiny" type="error" secondary @click="openDiag(`运行级诊断 #${shortRunId}`, run.status, run.errorSummary, run.diagnosticExcerpt, `run-${shortRunId}-summary`)">
              <template #icon><FileText :size="12" /></template>查看运行诊断
            </NButton>
          </div>
        </section>

        <section class="surface-card table-card">
          <div class="table-card__head">
            <h2 class="section-title">表级执行明细</h2>
            <span class="muted-text tabular-nums">共 {{ sortedTableLogs.length }} 张表</span>
          </div>
          <NDataTable :columns="tableColumns" :data="sortedTableLogs" :row-key="(row: SyncTableRunLog) => row.id ?? `${row.executionStage}-${row.sourceTable}`" :scroll-x="1140" size="small">
            <template #empty><NEmpty description="暂无表级执行明细" /></template>
          </NDataTable>
        </section>
      </template>
    </NSpin>

    <DiagnosticDrawer
      v-model:show="drawer.show"
      :title="drawer.title"
      :status="drawer.status"
      :error-summary="drawer.errorSummary"
      :diagnostic-excerpt="drawer.diagnosticExcerpt"
      :file-prefix="drawer.filePrefix"
    />
  </div>
</template>

<style scoped>
.error-fallback { padding: 48px 20px; }
.summary-card { padding: 14px 16px; display: flex; flex-direction: column; gap: 12px; }
.summary-row1 { display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
.summary-identity { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; min-width: 0; }
.job-title-link, .job-title-plain { font-size: 16px; font-weight: 700; color: var(--text-primary); text-decoration: none; }
.job-title-link:hover { color: var(--color-primary); text-decoration: underline; }
.run-id-chip { display: inline-flex; align-items: center; gap: 4px; padding: 2px 7px; border-radius: var(--radius-sm); border: 1px solid var(--border-color); background-color: var(--bg-surface-muted); color: var(--text-secondary); font-size: 11px; cursor: pointer; }
.run-id-chip:hover { border-color: var(--border-strong); color: var(--text-primary); }
.summary-controls { display: flex; align-items: center; gap: 10px; flex-shrink: 0; }
.polling-pill { display: inline-flex; align-items: center; gap: 6px; padding: 3px 9px; border-radius: 999px; background-color: var(--status-info-bg); color: var(--status-info-fg); font-size: 12px; font-weight: 600; }
.polling-pill__dot { width: 6px; height: 6px; border-radius: 50%; background-color: currentColor; animation: pulse-live 1.5s ease-in-out infinite; }
@keyframes pulse-live { 0%, 100% { opacity: 1; } 50% { opacity: 0.3; } }
.terminal-meta { font-size: 12px; color: var(--text-secondary); white-space: nowrap; }
.summary-metrics { display: flex; align-items: center; justify-content: space-between; gap: 16px; overflow-x: auto; }
.metrics-strip { display: flex; align-items: center; gap: 24px; flex-wrap: nowrap; }
.metric-item { display: inline-flex; align-items: baseline; gap: 6px; white-space: nowrap; }
.metric-item__label { font-size: 12px; color: var(--text-muted); }
.metric-item__value { font-size: 14px; font-weight: 600; color: var(--text-primary); }
.metric-failed { color: var(--status-error-fg); font-size: 12px; margin-left: 2px; }
.heartbeat-text { font-size: 11px; color: var(--text-muted); white-space: nowrap; flex-shrink: 0; }
.progress-track { height: 6px; border-radius: 999px; background-color: var(--bg-table-header); overflow: hidden; display: flex; }
.progress-seg { height: 100%; transition: width 0.25s ease; }
.progress-seg--ok { background-color: var(--status-success-fg); }
.progress-seg--err { background-color: var(--status-error-fg); }
.progress-seg--run { background-color: var(--status-info-fg); }
.run-error-bar { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 8px 12px; border-radius: var(--radius-md); background-color: var(--status-error-bg); color: var(--status-error-fg); font-size: 12px; }
.run-error-bar__msg { display: flex; align-items: center; gap: 8px; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.run-error-bar__icon { flex-shrink: 0; }
.table-card { padding: 12px 14px 14px; display: flex; flex-direction: column; gap: 10px; }
.table-card__head { display: flex; align-items: center; justify-content: space-between; }
:deep(.stage-chip) { display: inline-block; padding: 1px 7px; border-radius: var(--radius-sm); background-color: var(--bg-table-header); color: var(--text-secondary); font-size: 11px; font-weight: 600; }
:deep(.reseed-pill) { display: inline-block; padding: 2px 7px; border-radius: 999px; background-color: var(--status-success-bg); color: var(--status-success-fg); font-size: 11px; font-weight: 600; white-space: nowrap; }
</style>
