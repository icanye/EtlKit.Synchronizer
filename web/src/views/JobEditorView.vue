<script setup lang="ts">
import { computed, nextTick, onUnmounted, reactive, ref, watch } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { NAlert, NButton, NEmpty, NInput, NInputNumber, NSelect, NSpace, NSpin, NSwitch, NTag, useMessage } from 'naive-ui';
import { ArrowLeft, Play, Plus, Save, Share2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  ResourceAccessLevel, SchemaPlanRequest, SyncJobDetailResponse, SyncTableTaskResponse,
  UpsertSyncJobRequest, UpsertSyncTableTaskRequest,
} from '@/api/types';
import {
  canEditResource,
  canOperateResource,
  canShareResource,
} from '@/constants/auth';
import {
  CRON_PRESETS,
  DEFAULT_BATCH_SIZE,
  DEFAULT_MAX_BATCH_BYTES,
  buildTimeZoneOptions,
  getClientDefaultTimeZone,
} from '@/constants/syncPolicies';
import { useAuthStore } from '@/stores/auth';
import { useDataSourceStore } from '@/stores/datasources';
import { useEnvironmentStore } from '@/stores/environments';
import { useHealthStore } from '@/stores/health';
import { useUiStore } from '@/stores/ui';
import StageTaskCard from '@/components/jobs/StageTaskCard.vue';
import TaskConfigDrawer, { type TaskDataSourceSnapshot } from '@/components/jobs/TaskConfigDrawer.vue';
import SchemaPlanModal from '@/components/jobs/SchemaPlanModal.vue';
import JobShareModal from '@/components/jobs/JobShareModal.vue';

/** 编辑器本地表任务包装：附加稳定 clientKey 与数据源内联只读快照，提交后端时仅传递 UpsertSyncTableTaskRequest */
interface EditorTaskEntry {
  clientKey: string;
  data: UpsertSyncTableTaskRequest;
  snapshot?: TaskDataSourceSnapshot;
}

const route = useRoute();
const router = useRouter();
const message = useMessage();
const authStore = useAuthStore();
const envStore = useEnvironmentStore();
const dsStore = useDataSourceStore();
const healthStore = useHealthStore();
const uiStore = useUiStore();

const jobId = computed(() => (typeof route.params.id === 'string' ? route.params.id : null));
const isEditMode = computed(() => Boolean(jobId.value));
const jobDetail = ref<SyncJobDetailResponse | null>(null);

/** 统一消费后端详情下发的 effectiveAccess（新建态按当前角色赋予编辑权） */
const effectiveAccess = computed<ResourceAccessLevel>(() => {
  if (!isEditMode.value) {
    return authStore.isAdmin ? 'Admin' : 'Owner';
  }
  return jobDetail.value?.effectiveAccess ?? 'ReadOnly';
});
const canEdit = computed(() => (!isEditMode.value ? authStore.canWrite : canEditResource(effectiveAccess.value)));
const canOperate = computed(() => (!isEditMode.value ? authStore.canWrite : canOperateResource(effectiveAccess.value)));
const canShare = computed(() => isEditMode.value && !loadError.value && canShareResource(effectiveAccess.value));

const loading = ref(false);
const loadError = ref<string | null>(null);
const saving = ref(false);
const triggering = ref(false);
const togglingEnabled = ref(false);
const manualParallelOverride = ref(false);
const extraStages = ref<number[]>([1]);
const tasks = ref<EditorTaskEntry[]>([]);
const taskDrawerRef = ref<InstanceType<typeof TaskConfigDrawer> | null>(null);
const drawerShow = ref(false);
const drawerMounted = ref(false);
const drawerSessionKey = ref(0);
const editingClientKey = ref<string | null>(null);
const drawerTaskDraft = ref<UpsertSyncTableTaskRequest | null>(null);
const drawerTaskSnapshot = ref<TaskDataSourceSnapshot | null>(null);
const schemaModalShow = ref(false);
const schemaModalMounted = ref(false);
const schemaModalKey = ref(0);
const schemaPlanReq = ref<SchemaPlanRequest | null>(null);
const shareModalShow = ref(false);
const shareModalMounted = ref(false);
const shareModalKey = ref(0);
const highlightedClientKey = ref<string | null>(null);
let highlightTimer: number | null = null;

function scrollToTask(clientKey: string) {
  highlightedClientKey.value = clientKey;
  if (highlightTimer !== null) window.clearTimeout(highlightTimer);
  highlightTimer = window.setTimeout(() => {
    highlightedClientKey.value = null;
    highlightTimer = null;
  }, 2400);
  void nextTick(() => {
    const el = document.querySelector(`[data-task-key="${clientKey}"]`);
    el?.scrollIntoView({ behavior: 'smooth', block: 'center' });
  });
}

/** 递增加载序号、卸载守卫与新建保存切编辑态跳过冗余重载标记（BUG-FE-05 / BUG-FE-08 / BUG-FE-09） */
let loadSeq = 0;
let disposed = false;
let skipNextLoadForJobId: string | null = null;

const form = reactive({
  name: '', description: '' as string | null, environmentKey: '', cronExpression: '' as string | null,
  timeZoneId: getClientDefaultTimeZone(), maxParallelTables: 4, maxRetryAttempts: 2, isEnabled: true, continueOnStageFailure: false,
});

/** 动态调度时区下拉：自动置顶并标注当前浏览器时区，编辑态兼容非常用 IANA 时区回显 */
const timezoneOptions = computed(() => buildTimeZoneOptions(form.timeZoneId));

let keySeq = 0;
const nextClientKey = () => `task-${Date.now()}-${++keySeq}`;
const envOptions = computed(() => {
  const list = envStore.items.map((e) => ({ label: `${e.key} · ${e.name ?? ''}`, value: e.key ?? '' }));
  // Viewer / 非编辑态不拉取 /api/environments，确保当前环境 Key 仍正常回显。
  if (form.environmentKey && !list.some((item) => item.value === form.environmentKey)) {
    list.unshift({ label: form.environmentKey, value: form.environmentKey });
  }
  return list;
});
const currentEnvBatchSize = computed(() => envStore.byKey(form.environmentKey)?.defaultBatchSize ?? DEFAULT_BATCH_SIZE);
const stageNumbers = computed(() => {
  const set = new Set<number>([1, ...extraStages.value]);
  for (const entry of tasks.value) set.add(Math.max(1, entry.data.executionStage ?? 1));
  return Array.from(set).sort((a, b) => a - b);
});
const tasksInStage = (stage: number) => tasks.value.filter((e) => (e.data.executionStage ?? 1) === stage);

/** 统一构造 UpsertSyncTableTaskRequest，确保字段默认值一致并可控保留/剥离 id 与水位线 */
function normalizeTask(src: Partial<SyncTableTaskResponse | UpsertSyncTableTaskRequest>, preserveIdentity: boolean): UpsertSyncTableTaskRequest {
  const sourceKind = src.sourceKind ?? 'Table';
  return {
    id: preserveIdentity ? (src.id ?? null) : null, title: src.title ?? '', description: src.description ?? '', executionStage: src.executionStage ?? 1, isEnabled: src.isEnabled ?? true,
    sourceDataSourceId: src.sourceDataSourceId ?? '', sourceKind,
    sourceSchema: sourceKind === 'CustomSql' ? null : (src.sourceSchema ?? null),
    sourceTable: src.sourceTable ?? '',
    sourceQuerySql: sourceKind === 'CustomSql' ? (src.sourceQuerySql ?? null) : null,
    sourceApiConfig: sourceKind === 'HttpApi' ? (src.sourceApiConfig ?? null) : null,
    parameterizedFilterSql: src.parameterizedFilterSql ?? null, targetDataSourceId: src.targetDataSourceId ?? '',
    targetSchema: src.targetSchema ?? null, targetTable: src.targetTable ?? '', syncMode: src.syncMode ?? 'FullOverwrite',
    schemaSyncPolicy: src.schemaSyncPolicy ?? 'AutoSyncSafeAdditive', batchSize: src.batchSize ?? currentEnvBatchSize.value,
    maxBatchBytes: src.maxBatchBytes ?? DEFAULT_MAX_BATCH_BYTES, watermarkColumn: src.watermarkColumn ?? null,
    lastWatermarkValue: preserveIdentity ? (src.lastWatermarkValue ?? null) : null,
    resetWatermark: preserveIdentity ? Boolean('resetWatermark' in src && src.resetWatermark) : false,
    logicalKeyColumns: [...(src.logicalKeyColumns ?? [])], columnMappings: (src.columnMappings ?? []).map((m) => ({ ...m })),
    oracleEmptyStringPolicy: src.oracleEmptyStringPolicy ?? 'RelaxColumnNullability',
    highPrecisionNumericPolicy: src.highPrecisionNumericPolicy ?? 'PassThroughAsStringOrRound',
  };
}

function buildSnapshotFromTask(
  src: Partial<SyncTableTaskResponse> | Partial<UpsertSyncTableTaskRequest>,
): TaskDataSourceSnapshot {
  const srcDs = dsStore.byId(src.sourceDataSourceId);
  const tgtDs = dsStore.byId(src.targetDataSourceId);
  const typed = src as Partial<SyncTableTaskResponse>;
  return {
    sourceDataSourceName: typed.sourceDataSourceName ?? srcDs?.name ?? null,
    sourceEngine: typed.sourceEngine ?? srcDs?.engine ?? null,
    targetDataSourceName: typed.targetDataSourceName ?? tgtDs?.name ?? null,
    targetEngine: typed.targetEngine ?? tgtDs?.engine ?? null,
  };
}

/** 新建态切换环境时自动继承 maxParallelTables，用户手工修改后不再覆盖 */
watch(() => form.environmentKey, (nextKey) => {
  if (!isEditMode.value && !manualParallelOverride.value && nextKey) {
    const env = envStore.byKey(nextKey);
    if (env?.maxParallelTables) form.maxParallelTables = env.maxParallelTables;
  }
});

/** 切换作业或返回新建态前彻底重置表单、表任务与浮层状态，防止复用路由组件实例残留旧作业配置（BUG-FE-05） */
function resetEditorState() {
  jobDetail.value = null;
  Object.assign(form, {
    name: '', description: null, environmentKey: '', cronExpression: null,
    timeZoneId: getClientDefaultTimeZone(), maxParallelTables: 4, maxRetryAttempts: 2, isEnabled: true, continueOnStageFailure: false,
  });
  tasks.value = [];
  extraStages.value = [1];
  manualParallelOverride.value = false;
  loadError.value = null;
  drawerShow.value = false;
  drawerMounted.value = false;
  editingClientKey.value = null;
  drawerTaskDraft.value = null;
  drawerTaskSnapshot.value = null;
  schemaModalShow.value = false;
  schemaModalMounted.value = false;
  schemaPlanReq.value = null;
  shareModalShow.value = false;
  shareModalMounted.value = false;
}

function hydrateFromDetail(detail: SyncJobDetailResponse) {
  jobDetail.value = detail;
  Object.assign(form, {
    name: detail.name ?? '', description: detail.description ?? null, environmentKey: detail.environmentKey ?? '',
    cronExpression: detail.cronExpression ?? null, timeZoneId: detail.timeZoneId ?? 'UTC',
    maxParallelTables: detail.maxParallelTables ?? 4, maxRetryAttempts: detail.maxRetryAttempts ?? 2,
    isEnabled: detail.isEnabled ?? true, continueOnStageFailure: detail.continueOnStageFailure ?? false,
  });
  // 关键水位线保护：preserveIdentity=true 原样保留每个既有任务的 id 与 lastWatermarkValue，同时缓存数据源只读快照。
  const seenTaskIds = new Set<string>();
  const uniqueTasks = (detail.tasks ?? []).filter((t) => {
    if (!t.id) return true;
    if (seenTaskIds.has(t.id)) return false;
    seenTaskIds.add(t.id);
    return true;
  });
  tasks.value = uniqueTasks.map((t) => ({
    clientKey: t.id ?? nextClientKey(),
    data: normalizeTask(t, true),
    snapshot: buildSnapshotFromTask(t),
  }));
  extraStages.value = [1];
  manualParallelOverride.value = false;
  loadError.value = null;
  uiStore.setBreadcrumbLabel(detail.name ?? null);
  const targetTaskId = typeof route.query.taskId === 'string' ? route.query.taskId : null;
  if (targetTaskId) {
    const matched = tasks.value.find((e) => e.data.id === targetTaskId);
    if (matched) scrollToTask(matched.clientKey);
  }
}

async function initPage() {
  const seq = ++loadSeq;
  const targetJobId = jobId.value;
  resetEditorState();
  loading.value = true;
  try {
    if (targetJobId) {
      // 先拉取作业详情，仅当当前用户具备编辑权（Admin / Owner）时才按需加载环境与数据源，
      // 保证 Viewer 与非 Owner 的 Operate/ReadOnly 零 /api/datasources、零 /api/environments 请求。
      const detail = unwrapApiResponse(await apiClient.GET('/api/jobs/{id}', { params: { path: { id: targetJobId } } }));
      if (disposed || seq !== loadSeq) return;
      hydrateFromDetail(detail);
      if (canEditResource(detail.effectiveAccess)) {
        await Promise.all([
          envStore.ensureLoaded().catch(() => undefined),
          dsStore.ensureLoaded().catch(() => undefined),
        ]);
      }
    } else {
      await Promise.all([envStore.ensureLoaded(), dsStore.ensureLoaded()]);
      if (disposed || seq !== loadSeq) return;
      const defaultKey = envStore.currentEnvironmentKey || envStore.items[0]?.key || '';
      form.environmentKey = defaultKey;
      form.maxParallelTables = envStore.byKey(defaultKey)?.maxParallelTables ?? 4;
      uiStore.setBreadcrumbLabel('新建作业');
    }
  } catch (err) {
    if (disposed || seq !== loadSeq) return;
    const msg = extractErrorMessage(err, '加载同步作业详情失败');
    loadError.value = msg;
    message.error(msg);
  } finally {
    if (!disposed && seq === loadSeq) loading.value = false;
  }
}

function openNewTask(stage: number) {
  editingClientKey.value = null;
  drawerTaskDraft.value = normalizeTask({ executionStage: stage, title: `State ${tasks.value.length + 1}`, description: '' }, false);
  drawerTaskSnapshot.value = null;
  drawerSessionKey.value += 1;
  drawerMounted.value = true;
  drawerShow.value = true;
}

function openEditTask(entry: EditorTaskEntry) {
  editingClientKey.value = entry.clientKey;
  drawerTaskDraft.value = normalizeTask(entry.data, true);
  drawerTaskSnapshot.value = entry.snapshot ?? null;
  drawerSessionKey.value += 1;
  drawerMounted.value = true;
  drawerShow.value = true;
}

function handleTaskDrawerAfterLeave() {
  if (!drawerShow.value) {
    drawerMounted.value = false;
    drawerTaskDraft.value = null;
    drawerTaskSnapshot.value = null;
  }
}

function openShareModal() {
  if (!jobId.value || !canShare.value) return;
  shareModalKey.value += 1;
  shareModalMounted.value = true;
  shareModalShow.value = true;
}

function handleShareModalAfterLeave() {
  if (!shareModalShow.value) shareModalMounted.value = false;
}

async function handleOperateToggleEnabled(nextVal: boolean) {
  if (!jobId.value || !canOperate.value) return;
  togglingEnabled.value = true;
  try {
    const updated = unwrapApiResponse(
      await apiClient.POST('/api/jobs/{id}/enabled', {
        params: { path: { id: jobId.value } },
        body: { isEnabled: nextVal },
      }),
    );
    form.isEnabled = Boolean(updated.isEnabled);
    if (jobDetail.value) jobDetail.value.isEnabled = updated.isEnabled;
    message.success(nextVal ? '已启用定时调度' : '已暂停定时调度');
  } catch (err) {
    message.error(extractErrorMessage(err, '切换作业启停状态失败'));
  } finally {
    togglingEnabled.value = false;
  }
}

async function handleOperateTriggerOnly() {
  if (!jobId.value || !canOperate.value) return;
  triggering.value = true;
  try {
    const run = unwrapApiResponse(
      await apiClient.POST('/api/jobs/{id}/trigger', { params: { path: { id: jobId.value } } }),
    );
    message.success('已触发作业运行');
    void healthStore.refresh();
    if (run.id) await router.push(`/runs/${run.id}`);
  } catch (err) {
    message.error(extractErrorMessage(err, '触发同步作业失败'));
  } finally {
    triggering.value = false;
  }
}

function openSchemaModal(req: SchemaPlanRequest) {
  schemaPlanReq.value = req;
  schemaModalKey.value += 1;
  schemaModalMounted.value = true;
  schemaModalShow.value = true;
}

function handleSchemaModalAfterLeave() {
  if (!schemaModalShow.value) {
    schemaModalMounted.value = false;
    schemaPlanReq.value = null;
  }
}

/** 目标表 DDL 执行成功后，若单表配置抽屉仍打开则同步刷新目标表清单与目标列缓存（BUG-FE-06） */
function handleSchemaApplied() {
  void taskDrawerRef.value?.refreshTargetMetadata();
}

function handleDrawerSave(updated: UpsertSyncTableTaskRequest) {
  const snapshot = buildSnapshotFromTask(updated);
  if (editingClientKey.value) {
    const idx = tasks.value.findIndex((t) => t.clientKey === editingClientKey.value);
    if (idx >= 0) tasks.value[idx] = { clientKey: editingClientKey.value, data: updated, snapshot };
  } else {
    tasks.value.push({ clientKey: nextClientKey(), data: updated, snapshot });
  }
}

function addNextStage() {
  extraStages.value = [...extraStages.value, (stageNumbers.value[stageNumbers.value.length - 1] ?? 1) + 1];
}

function moveTaskStage(entry: EditorTaskEntry, delta: -1 | 1) {
  const nextStage = Math.max(1, (entry.data.executionStage ?? 1) + delta);
  entry.data.executionStage = nextStage;
  if (!extraStages.value.includes(nextStage)) extraStages.value = [...extraStages.value, nextStage];
}

/** 复制任务时剥离既有 id 与 lastWatermarkValue，避免误共享源任务的水位线状态 */
function cloneTask(entry: EditorTaskEntry) {
  tasks.value.push({
    clientKey: nextClientKey(),
    data: normalizeTask({ ...entry.data, title: `State ${tasks.value.length + 1}` }, false),
    snapshot: entry.snapshot ? { ...entry.snapshot } : undefined,
  });
  message.success('已复制表任务');
}

function openSchemaPreviewFromTask(task: UpsertSyncTableTaskRequest) {
  const sourceKind = task.sourceKind ?? 'Table';
  openSchemaModal({
    sourceDataSourceId: task.sourceDataSourceId,
    sourceKind,
    sourceSchema: sourceKind === 'CustomSql' ? null : (task.sourceSchema ?? null),
    sourceTable: task.sourceTable ?? '',
    sourceQuerySql: sourceKind === 'CustomSql' ? (task.sourceQuerySql?.trim() || null) : null,
    targetDataSourceId: task.targetDataSourceId, targetSchema: task.targetSchema ?? null, targetTable: task.targetTable ?? '',
    environmentKey: form.environmentKey || null, syncMode: task.syncMode ?? 'FullOverwrite',
    schemaSyncPolicy: task.schemaSyncPolicy ?? 'AutoSyncSafeAdditive',
    logicalKeyColumns: [...(task.logicalKeyColumns ?? [])], columnMappings: (task.columnMappings ?? []).map((m) => ({ ...m })),
    oracleEmptyStringPolicy: task.oracleEmptyStringPolicy ?? 'RelaxColumnNullability',
    highPrecisionNumericPolicy: task.highPrecisionNumericPolicy ?? 'PassThroughAsStringOrRound',
  });
}

function buildPayload(): UpsertSyncJobRequest | null {
  if (!form.name.trim()) { message.warning('请填写作业名称'); return null; }
  if (!form.environmentKey.trim()) { message.warning('请选择运行环境'); return null; }
  if (tasks.value.length === 0) { message.warning('请至少添加一个表同步任务'); return null; }
  return {
    name: form.name.trim(), description: form.description?.trim() || null, environmentKey: form.environmentKey,
    cronExpression: form.cronExpression?.trim() || null, timeZoneId: form.timeZoneId?.trim() || getClientDefaultTimeZone(),
    isEnabled: form.isEnabled, maxParallelTables: Math.max(1, form.maxParallelTables),
    maxRetryAttempts: Math.min(10, Math.max(0, form.maxRetryAttempts)), continueOnStageFailure: form.continueOnStageFailure,
    // 严禁丢失既有任务 id，且提交时必须置 lastWatermarkValue=null：
    // 否则后端 ApiDtoMapper 会用编辑器打开时的旧快照覆盖并发调度期间已推进的实时 DB 水位线。
    tasks: tasks.value.map((e, idx) => {
      const sourceKind = e.data.sourceKind ?? 'Table';
      return {
        ...e.data,
        id: e.data.id ?? null,
        title: e.data.title?.trim() || `State ${idx + 1}`,
        description: e.data.description?.trim() || null,
        sourceKind,
        sourceSchema: (sourceKind === 'CustomSql' || sourceKind === 'HttpApi') ? null : (e.data.sourceSchema?.trim() || null),
        sourceQuerySql: sourceKind === 'CustomSql' ? (e.data.sourceQuerySql?.trim() || null) : null,
        sourceApiConfig: sourceKind === 'HttpApi' ? (e.data.sourceApiConfig ?? null) : null,
        lastWatermarkValue: null,
        resetWatermark: Boolean(e.data.resetWatermark),
      };
    }),
  };
}

async function saveJob(triggerAfterSave: boolean) {
  if (loadError.value) return;
  const payload = buildPayload();
  if (!payload) return;
  const wasEditMode = isEditMode.value;
  if (triggerAfterSave) triggering.value = true;
  else saving.value = true;
  try {
    const res = jobId.value
      ? await apiClient.POST('/api/jobs/{id}/update', { params: { path: { id: jobId.value } }, body: payload })
      : await apiClient.POST('/api/jobs', { body: payload });
    const saved = unwrapApiResponse(res);
    hydrateFromDetail(saved);

    // 新建作业保存成功后、发起 trigger 之前立即切入编辑路由（BUG-FE-08）：
    // 即使后续触发失败，页面已处于编辑态，用户修正后再次保存会走 /update 而非重复 POST 触发 409 重名。
    if (!wasEditMode && saved.id) {
      skipNextLoadForJobId = saved.id;
      await router.replace(`/jobs/${saved.id}/edit`);
    }

    if (!triggerAfterSave) {
      message.success(wasEditMode ? '同步作业已更新' : '同步作业已创建');
      return;
    }

    if (saved.id) {
      try {
        const run = unwrapApiResponse(
          await apiClient.POST('/api/jobs/{id}/trigger', { params: { path: { id: saved.id } } }),
        );
        message.success(wasEditMode ? '同步作业已更新并触发运行' : '同步作业已创建并触发运行');
        void healthStore.refresh();
        if (run.id) await router.push(`/runs/${run.id}`);
      } catch (triggerErr) {
        message.warning(
          `作业已保存，但触发失败：${extractErrorMessage(triggerErr, '触发同步作业失败')}`,
          { duration: 6000 },
        );
      }
    }
  } catch (err) {
    message.error(extractErrorMessage(err, '保存同步作业失败'));
  } finally {
    saving.value = false;
    triggering.value = false;
  }
}

// 监听路由 jobId 变化（BUG-FE-05）：解决 /jobs/new 与 /jobs/:id/edit 复用组件实例时残留旧数据问题。
watch(
  jobId,
  (nextId) => {
    if (nextId && nextId === skipNextLoadForJobId) {
      skipNextLoadForJobId = null;
      return;
    }
    skipNextLoadForJobId = null;
    void initPage();
  },
  { immediate: true },
);

onUnmounted(() => {
  disposed = true;
  loadSeq += 1;
  uiStore.setBreadcrumbLabel(null);
});
</script>

<template>
  <div class="page-container">
    <NAlert v-if="isEditMode && !loading && !loadError && !canEdit" type="info" :bordered="false">
      {{
        canOperate
          ? '您对该作业拥有「协作运维」权限，可只读查看配置，并执行启停调度与手动触发运行（不可保存修改、删除或共享）。'
          : '当前为只读查看模式，仅可浏览作业配置与表任务快照，不可修改配置、预览 DDL 或触发运行。'
      }}
    </NAlert>

    <div class="page-toolbar">
      <div class="page-toolbar-group">
        <NButton size="small" quaternary @click="router.push('/jobs')"><template #icon><ArrowLeft :size="15" /></template>返回列表</NButton>
        <h2 class="editor-title">{{ isEditMode ? (canEdit ? '编辑作业' : '作业详情') : '新建同步作业' }}</h2>
      </div>
      <div class="page-toolbar-group">
        <NButton v-if="canShare" size="small" secondary :disabled="loading || saving || triggering" @click="openShareModal">
          <template #icon><Share2 :size="14" /></template>共享
        </NButton>
        <template v-if="canEdit">
          <NButton size="small" secondary :loading="saving" :disabled="triggering || loading || Boolean(loadError)" @click="saveJob(false)"><template #icon><Save :size="14" /></template>保存</NButton>
          <NButton size="small" type="primary" :loading="triggering" :disabled="saving || loading || Boolean(loadError)" @click="saveJob(true)"><template #icon><Play :size="14" /></template>保存并触发</NButton>
        </template>
        <template v-else-if="canOperate && isEditMode && !loadError">
          <label class="switch-label">
            <NSwitch
              size="small"
              :value="form.isEnabled"
              :loading="togglingEnabled"
              :disabled="loading"
              @update:value="handleOperateToggleEnabled"
            />
            <span>{{ form.isEnabled ? '调度已启用' : '调度已暂停' }}</span>
          </label>
          <NButton size="small" type="primary" :loading="triggering" :disabled="loading || Boolean(jobDetail?.isRunning)" @click="handleOperateTriggerOnly">
            <template #icon><Play :size="14" /></template>立即触发
          </NButton>
        </template>
      </div>
    </div>

    <NSpin :show="loading">
      <div v-if="loadError" class="surface-card error-fallback">
        <NEmpty :description="loadError">
          <template #extra>
            <NSpace :size="8">
              <NButton size="small" @click="router.push('/jobs')">返回列表</NButton>
              <NButton size="small" type="primary" @click="void initPage()">重试加载</NButton>
            </NSpace>
          </template>
        </NEmpty>
      </div>

      <div v-else class="editor-body">
        <div class="surface-card config-card">
          <div class="config-grid">
            <div class="field"><label>作业名称 *</label><NInput v-model:value="form.name" size="small" :disabled="!canEdit" placeholder="例如：订单中心 SQLServer → Doris" /></div>
            <div class="field"><label>运行环境 *</label><NSelect v-model:value="form.environmentKey" size="small" :disabled="!canEdit" :options="envOptions" placeholder="选择环境" /></div>
            <div class="field config-span-2"><label>作业描述</label><NInput v-model:value="form.description" size="small" :disabled="!canEdit" placeholder="简述同步范围或业务用途（选填）" /></div>
            <div class="field">
              <label>Cron 表达式（留空手动触发）</label>
              <NInput v-model:value="form.cronExpression" size="small" :disabled="!canEdit" class="mono" clearable placeholder="5/6 段 Cron，如 */5 * * * *" />
              <div v-if="canEdit" class="cron-chips">
                <button v-for="p in CRON_PRESETS" :key="p.value" type="button" class="cron-chip mono" @click="form.cronExpression = p.value">{{ p.value }} · {{ p.label }}</button>
              </div>
            </div>
            <div class="field"><label>调度时区</label><NSelect v-model:value="form.timeZoneId" size="small" :disabled="!canEdit" filterable tag :options="timezoneOptions" /></div>
            <div class="field"><label>表级最大并发数</label><NInputNumber v-model:value="form.maxParallelTables" size="small" :disabled="!canEdit" :min="1" :max="64" @update:value="manualParallelOverride = true" /></div>
            <div class="field"><label>单表失败重试次数 (0..10)</label><NInputNumber v-model:value="form.maxRetryAttempts" size="small" :disabled="!canEdit" :min="0" :max="10" /></div>
          </div>
          <div class="config-switches">
            <NSpace :size="18" align="center">
              <label class="switch-label"><NSwitch v-model:value="form.isEnabled" size="small" :disabled="!canEdit" /><span>启用定时调度</span></label>
              <label class="switch-label"><NSwitch v-model:value="form.continueOnStageFailure" size="small" :disabled="!canEdit" /><span>阶段失败后继续执行后续阶段</span></label>
            </NSpace>
          </div>
        </div>

        <!-- 独立多任务概览 Header 栏：展示当前作业内所有子任务标题，支持一键滚动定位 -->
        <div v-if="tasks.length > 0" class="surface-card tasks-overview-bar">
          <div class="tasks-overview-bar__summary">
            <span class="tasks-overview-bar__label">同步任务总览</span>
            <NTag size="tiny" :bordered="false" type="primary" class="mono tabular-nums">
              共 {{ tasks.length }} 个任务
            </NTag>
          </div>
          <div class="tasks-overview-bar__chips">
            <button
              v-for="(entry, idx) in tasks"
              :key="entry.clientKey"
              type="button"
              class="task-jump-chip"
              :class="{ 'task-jump-chip--active': highlightedClientKey === entry.clientKey }"
              :title="entry.data.description?.trim() || `${entry.data.sourceTable || '未配置'} -> ${entry.data.targetTable || '未配置'}`"
              @click="scrollToTask(entry.clientKey)"
            >
              <span class="task-jump-chip__stage mono">S{{ entry.data.executionStage ?? 1 }}</span>
              <span class="task-jump-chip__title">{{ entry.data.title?.trim() || `State ${idx + 1}` }}</span>
            </button>
          </div>
        </div>

        <div class="stages-wrap">
          <div v-for="stage in stageNumbers" :key="stage" class="surface-card stage-lane">
            <div class="stage-lane__header">
              <div class="stage-lane__title">
                <NTag size="small" type="info" :bordered="false" class="mono">Stage {{ stage }} · 并行</NTag>
                <span class="muted-text tabular-nums">{{ tasksInStage(stage).length }} 张表</span>
              </div>
              <NButton v-if="canEdit" size="tiny" secondary type="primary" @click="openNewTask(stage)"><template #icon><Plus :size="13" /></template>添加表</NButton>
            </div>
            <div class="stage-lane__body">
              <div v-if="tasksInStage(stage).length === 0" class="stage-lane__empty muted-text">
                {{ canEdit ? '当前阶段暂无表任务，点击右上角「+ 添加表」配置源/目标映射。' : '当前阶段暂无表任务。' }}
              </div>
              <StageTaskCard
                v-for="entry in tasksInStage(stage)" :key="entry.clientKey" :data-task-key="entry.clientKey"
                :task="entry.data" :stage-number="stage" :task-order="tasks.indexOf(entry) + 1"
                :highlighted="highlightedClientKey === entry.clientKey"
                :source-ds="canEdit ? dsStore.byId(entry.data.sourceDataSourceId) : undefined"
                :target-ds="canEdit ? dsStore.byId(entry.data.targetDataSourceId) : undefined"
                :source-name="entry.snapshot?.sourceDataSourceName"
                :source-engine="entry.snapshot?.sourceEngine"
                :target-name="entry.snapshot?.targetDataSourceName"
                :target-engine="entry.snapshot?.targetEngine"
                :readonly="!canEdit"
                :show-preview-ddl="canEdit"
                @edit="openEditTask(entry)" @preview-ddl="openSchemaPreviewFromTask(entry.data)"
                @clone="cloneTask(entry)" @delete="tasks = tasks.filter((t) => t.clientKey !== entry.clientKey)"
                @toggle-enabled="(v) => (entry.data.isEnabled = v)" @move-stage="(d) => moveTaskStage(entry, d)"
              />
            </div>
          </div>
          <NButton v-if="canEdit" size="small" dashed block @click="addNextStage"><template #icon><Plus :size="14" /></template>新增下一阶段 (Stage {{ (stageNumbers[stageNumbers.length - 1] ?? 1) + 1 }})</NButton>
        </div>
      </div>
    </NSpin>

    <TaskConfigDrawer
      v-if="drawerMounted"
      ref="taskDrawerRef"
      :key="drawerSessionKey"
      v-model:show="drawerShow"
      :task="drawerTaskDraft"
      :snapshot="drawerTaskSnapshot"
      :environment-key="form.environmentKey"
      :default-batch-size="currentEnvBatchSize"
      :readonly="!canEdit"
      :show-preview-ddl="canEdit"
      @save="handleDrawerSave"
      @preview-ddl="openSchemaModal"
      @after-leave="handleTaskDrawerAfterLeave"
    />
    <SchemaPlanModal
      v-if="schemaModalMounted"
      :key="schemaModalKey"
      v-model:show="schemaModalShow"
      :request="schemaPlanReq"
      @applied="handleSchemaApplied"
      @after-leave="handleSchemaModalAfterLeave"
    />
    <JobShareModal
      v-if="shareModalMounted && jobId"
      :key="shareModalKey"
      v-model:show="shareModalShow"
      :job-id="jobId"
      :job-name="jobDetail?.name ?? form.name"
      :owner-user-id="jobDetail?.ownerUserId"
      :owner-display-name="jobDetail?.ownerDisplayName"
      :owner-username="jobDetail?.ownerUsername"
      @owner-transferred="() => void initPage()"
      @after-leave="handleShareModalAfterLeave"
    />
  </div>
</template>

<style scoped>
.error-fallback { padding: 48px 20px; }
.editor-title { margin: 0; font-size: 16px; font-weight: 600; color: var(--text-primary); }
.editor-body { display: flex; flex-direction: column; gap: 16px; }
.config-card { padding: 14px 16px; display: flex; flex-direction: column; gap: 12px; }
.config-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px 14px; }
.config-span-2 { grid-column: span 2; }
.field { display: flex; flex-direction: column; gap: 4px; }
.field label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.cron-chips { display: flex; gap: 5px; flex-wrap: wrap; margin-top: 2px; }
.cron-chip { padding: 2px 6px; font-size: 11px; border: 1px solid var(--border-color); border-radius: var(--radius-sm); background-color: var(--bg-surface-muted); color: var(--text-secondary); cursor: pointer; }
.cron-chip:hover { border-color: var(--color-primary); color: var(--color-primary); background-color: var(--color-primary-soft); }
.config-switches { padding-top: 8px; border-top: 1px solid var(--border-color); }
.switch-label { display: inline-flex; align-items: center; gap: 8px; font-size: 12.5px; color: var(--text-primary); cursor: pointer; }
.stages-wrap { display: flex; flex-direction: column; gap: 12px; }
.stage-lane { overflow: hidden; }
.stage-lane__header { display: flex; align-items: center; justify-content: space-between; padding: 9px 14px; background-color: var(--bg-table-header); border-bottom: 1px solid var(--border-color); }
.stage-lane__title { display: flex; align-items: center; gap: 8px; }
.stage-lane__body { padding: 12px 14px; display: flex; flex-direction: column; gap: 8px; }
.stage-lane__empty { padding: 14px; text-align: center; border: 1px dashed var(--border-color); border-radius: var(--radius-md); }
@media (max-width: 1100px) { .config-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); } }

.tasks-overview-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 10px;
  padding: 10px 14px;
}
.tasks-overview-bar__summary {
  display: flex;
  align-items: center;
  gap: 8px;
}
.tasks-overview-bar__label {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
}
.tasks-overview-bar__chips {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}
.task-jump-chip {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 3px 8px;
  border: 1px solid var(--border-color);
  border-radius: var(--radius-sm);
  background: var(--bg-surface-muted);
  color: var(--text-primary);
  font-size: 12px;
  cursor: pointer;
  transition: border-color 0.15s ease, background-color 0.15s ease;
}
.task-jump-chip:hover,
.task-jump-chip--active {
  border-color: var(--color-primary);
  background: var(--bg-active);
}
.task-jump-chip__stage {
  font-size: 11px;
  color: var(--color-primary);
  font-weight: 600;
}
.task-jump-chip__title {
  font-weight: 500;
}
</style>
