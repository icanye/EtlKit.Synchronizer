<script setup lang="ts">
import { computed, onUnmounted, reactive, ref, watch } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { NAlert, NButton, NEmpty, NInput, NInputNumber, NSelect, NSpace, NSpin, NSwitch, NTag, useMessage } from 'naive-ui';
import { ArrowLeft, Play, Plus, Save } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type { SchemaPlanRequest, SyncJobDetailResponse, SyncTableTask, UpsertSyncJobRequest, UpsertSyncTableTaskRequest } from '@/api/types';
import { CRON_PRESETS, DEFAULT_BATCH_SIZE, DEFAULT_MAX_BATCH_BYTES, TIMEZONE_OPTIONS } from '@/constants/syncPolicies';
import { useAuthStore } from '@/stores/auth';
import { useDataSourceStore } from '@/stores/datasources';
import { useEnvironmentStore } from '@/stores/environments';
import { useHealthStore } from '@/stores/health';
import { useUiStore } from '@/stores/ui';
import StageTaskCard from '@/components/jobs/StageTaskCard.vue';
import TaskConfigDrawer from '@/components/jobs/TaskConfigDrawer.vue';
import SchemaPlanModal from '@/components/jobs/SchemaPlanModal.vue';

/** 编辑器本地表任务包装：附加稳定 clientKey 供列表渲染，提交后端时仅传递 UpsertSyncTableTaskRequest */
interface EditorTaskEntry {
  clientKey: string;
  data: UpsertSyncTableTaskRequest;
}

const route = useRoute();
const router = useRouter();
const message = useMessage();
const authStore = useAuthStore();
const envStore = useEnvironmentStore();
const dsStore = useDataSourceStore();
const healthStore = useHealthStore();
const uiStore = useUiStore();
const canWrite = computed(() => authStore.canWrite);

const timezoneOptions = [...TIMEZONE_OPTIONS];
const jobId = computed(() => (typeof route.params.id === 'string' ? route.params.id : null));
const isEditMode = computed(() => Boolean(jobId.value));

const loading = ref(false);
const loadError = ref<string | null>(null);
const saving = ref(false);
const triggering = ref(false);
const manualParallelOverride = ref(false);
const extraStages = ref<number[]>([1]);
const tasks = ref<EditorTaskEntry[]>([]);
const taskDrawerRef = ref<InstanceType<typeof TaskConfigDrawer> | null>(null);
const drawerShow = ref(false);
const drawerMounted = ref(false);
const drawerSessionKey = ref(0);
const editingClientKey = ref<string | null>(null);
const drawerTaskDraft = ref<UpsertSyncTableTaskRequest | null>(null);
const schemaModalShow = ref(false);
const schemaModalMounted = ref(false);
const schemaModalKey = ref(0);
const schemaPlanReq = ref<SchemaPlanRequest | null>(null);

/** 递增加载序号、卸载守卫与新建保存切编辑态跳过冗余重载标记（BUG-FE-05 / BUG-FE-08 / BUG-FE-09） */
let loadSeq = 0;
let disposed = false;
let skipNextLoadForJobId: string | null = null;

const form = reactive({
  name: '', description: '' as string | null, environmentKey: '', cronExpression: '' as string | null,
  timeZoneId: 'UTC', maxParallelTables: 4, maxRetryAttempts: 2, isEnabled: true, continueOnStageFailure: false,
});

let keySeq = 0;
const nextClientKey = () => `task-${Date.now()}-${++keySeq}`;
const envOptions = computed(() => envStore.items.map((e) => ({ label: `${e.key} · ${e.name ?? ''}`, value: e.key ?? '' })));
const currentEnvBatchSize = computed(() => envStore.byKey(form.environmentKey)?.defaultBatchSize ?? DEFAULT_BATCH_SIZE);
const stageNumbers = computed(() => {
  const set = new Set<number>([1, ...extraStages.value]);
  for (const entry of tasks.value) set.add(Math.max(1, entry.data.executionStage ?? 1));
  return Array.from(set).sort((a, b) => a - b);
});
const tasksInStage = (stage: number) => tasks.value.filter((e) => (e.data.executionStage ?? 1) === stage);

/** 统一构造 UpsertSyncTableTaskRequest，确保字段默认值一致并可控保留/剥离 id 与水位线 */
function normalizeTask(src: Partial<SyncTableTask | UpsertSyncTableTaskRequest>, preserveIdentity: boolean): UpsertSyncTableTaskRequest {
  return {
    id: preserveIdentity ? (src.id ?? null) : null, executionStage: src.executionStage ?? 1, isEnabled: src.isEnabled ?? true,
    sourceDataSourceId: src.sourceDataSourceId ?? '', sourceSchema: src.sourceSchema ?? null, sourceTable: src.sourceTable ?? '',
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

/** 新建态切换环境时自动继承 maxParallelTables，用户手工修改后不再覆盖 */
watch(() => form.environmentKey, (nextKey) => {
  if (!isEditMode.value && !manualParallelOverride.value && nextKey) {
    const env = envStore.byKey(nextKey);
    if (env?.maxParallelTables) form.maxParallelTables = env.maxParallelTables;
  }
});

/** 切换作业或返回新建态前彻底重置表单、表任务与浮层状态，防止复用路由组件实例残留旧作业配置（BUG-FE-05） */
function resetEditorState() {
  Object.assign(form, {
    name: '', description: null, environmentKey: '', cronExpression: null,
    timeZoneId: 'UTC', maxParallelTables: 4, maxRetryAttempts: 2, isEnabled: true, continueOnStageFailure: false,
  });
  tasks.value = [];
  extraStages.value = [1];
  manualParallelOverride.value = false;
  loadError.value = null;
  drawerShow.value = false;
  drawerMounted.value = false;
  editingClientKey.value = null;
  drawerTaskDraft.value = null;
  schemaModalShow.value = false;
  schemaModalMounted.value = false;
  schemaPlanReq.value = null;
}

function hydrateFromDetail(detail: SyncJobDetailResponse) {
  Object.assign(form, {
    name: detail.name ?? '', description: detail.description ?? null, environmentKey: detail.environmentKey ?? '',
    cronExpression: detail.cronExpression ?? null, timeZoneId: detail.timeZoneId ?? 'UTC',
    maxParallelTables: detail.maxParallelTables ?? 4, maxRetryAttempts: detail.maxRetryAttempts ?? 2,
    isEnabled: detail.isEnabled ?? true, continueOnStageFailure: detail.continueOnStageFailure ?? false,
  });
  // 关键水位线保护：preserveIdentity=true 原样保留每个既有任务的 id 与 lastWatermarkValue
  tasks.value = (detail.tasks ?? []).map((t) => ({ clientKey: t.id ?? nextClientKey(), data: normalizeTask(t, true) }));
  extraStages.value = [1];
  manualParallelOverride.value = false;
  loadError.value = null;
  uiStore.setBreadcrumbLabel(detail.name ?? null);
}

async function initPage() {
  const seq = ++loadSeq;
  const targetJobId = jobId.value;
  resetEditorState();
  loading.value = true;
  try {
    await Promise.all([envStore.ensureLoaded(), dsStore.ensureLoaded()]);
    if (disposed || seq !== loadSeq) return;
    if (targetJobId) {
      const detail = unwrapApiResponse(await apiClient.GET('/api/jobs/{id}', { params: { path: { id: targetJobId } } }));
      if (disposed || seq !== loadSeq) return;
      hydrateFromDetail(detail);
    } else {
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
  drawerTaskDraft.value = normalizeTask({ executionStage: stage }, false);
  drawerSessionKey.value += 1;
  drawerMounted.value = true;
  drawerShow.value = true;
}

function openEditTask(entry: EditorTaskEntry) {
  editingClientKey.value = entry.clientKey;
  drawerTaskDraft.value = normalizeTask(entry.data, true);
  drawerSessionKey.value += 1;
  drawerMounted.value = true;
  drawerShow.value = true;
}

function handleTaskDrawerAfterLeave() {
  if (!drawerShow.value) {
    drawerMounted.value = false;
    drawerTaskDraft.value = null;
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
  if (editingClientKey.value) {
    const idx = tasks.value.findIndex((t) => t.clientKey === editingClientKey.value);
    if (idx >= 0) tasks.value[idx] = { clientKey: editingClientKey.value, data: updated };
  } else {
    tasks.value.push({ clientKey: nextClientKey(), data: updated });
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
  tasks.value.push({ clientKey: nextClientKey(), data: normalizeTask(entry.data, false) });
  message.success('已复制表任务');
}

function openSchemaPreviewFromTask(task: UpsertSyncTableTaskRequest) {
  openSchemaModal({
    sourceDataSourceId: task.sourceDataSourceId, sourceSchema: task.sourceSchema ?? null, sourceTable: task.sourceTable ?? '',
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
    cronExpression: form.cronExpression?.trim() || null, timeZoneId: form.timeZoneId || 'UTC',
    isEnabled: form.isEnabled, maxParallelTables: Math.max(1, form.maxParallelTables),
    maxRetryAttempts: Math.min(10, Math.max(0, form.maxRetryAttempts)), continueOnStageFailure: form.continueOnStageFailure,
    // 严禁丢失既有任务 id，且提交时必须置 lastWatermarkValue=null：
    // 否则后端 ApiDtoMapper 会用编辑器打开时的旧快照覆盖并发调度期间已推进的实时 DB 水位线。
    tasks: tasks.value.map((e) => ({
      ...e.data,
      id: e.data.id ?? null,
      lastWatermarkValue: null,
      resetWatermark: Boolean(e.data.resetWatermark),
    })),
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
    <NAlert v-if="!canWrite" type="info" :bordered="false">
      当前为只读角色（Viewer），仅可查看作业编排、表任务详情与预览目标表 DDL，无法保存修改或触发运行。
    </NAlert>

    <div class="page-toolbar">
      <div class="page-toolbar-group">
        <NButton size="small" quaternary @click="router.push('/jobs')"><template #icon><ArrowLeft :size="15" /></template>返回列表</NButton>
        <h2 class="editor-title">{{ isEditMode ? (canWrite ? '编辑作业' : '作业详情') : '新建同步作业' }}</h2>
      </div>
      <div v-if="canWrite" class="page-toolbar-group">
        <NButton size="small" secondary :loading="saving" :disabled="triggering || loading || Boolean(loadError)" @click="saveJob(false)"><template #icon><Save :size="14" /></template>保存</NButton>
        <NButton size="small" type="primary" :loading="triggering" :disabled="saving || loading || Boolean(loadError)" @click="saveJob(true)"><template #icon><Play :size="14" /></template>保存并触发</NButton>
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
            <div class="field"><label>作业名称 *</label><NInput v-model:value="form.name" size="small" :disabled="!canWrite" placeholder="例如：订单中心 SQLServer → Doris" /></div>
            <div class="field"><label>运行环境 *</label><NSelect v-model:value="form.environmentKey" size="small" :disabled="!canWrite" :options="envOptions" placeholder="选择环境" /></div>
            <div class="field config-span-2"><label>作业描述</label><NInput v-model:value="form.description" size="small" :disabled="!canWrite" placeholder="简述同步范围或业务用途（选填）" /></div>
            <div class="field">
              <label>Cron 表达式（留空手动触发）</label>
              <NInput v-model:value="form.cronExpression" size="small" :disabled="!canWrite" class="mono" clearable placeholder="5/6 段 Cron，如 */5 * * * *" />
              <div v-if="canWrite" class="cron-chips">
                <button v-for="p in CRON_PRESETS" :key="p.value" type="button" class="cron-chip mono" @click="form.cronExpression = p.value">{{ p.value }} · {{ p.label }}</button>
              </div>
            </div>
            <div class="field"><label>调度时区</label><NSelect v-model:value="form.timeZoneId" size="small" :disabled="!canWrite" filterable tag :options="timezoneOptions" /></div>
            <div class="field"><label>表级最大并发数</label><NInputNumber v-model:value="form.maxParallelTables" size="small" :disabled="!canWrite" :min="1" :max="64" @update:value="manualParallelOverride = true" /></div>
            <div class="field"><label>单表失败重试次数 (0..10)</label><NInputNumber v-model:value="form.maxRetryAttempts" size="small" :disabled="!canWrite" :min="0" :max="10" /></div>
          </div>
          <div class="config-switches">
            <NSpace :size="18" align="center">
              <label class="switch-label"><NSwitch v-model:value="form.isEnabled" size="small" :disabled="!canWrite" /><span>启用定时调度</span></label>
              <label class="switch-label"><NSwitch v-model:value="form.continueOnStageFailure" size="small" :disabled="!canWrite" /><span>阶段失败后继续执行后续阶段</span></label>
            </NSpace>
          </div>
        </div>

        <div class="stages-wrap">
          <div v-for="stage in stageNumbers" :key="stage" class="surface-card stage-lane">
            <div class="stage-lane__header">
              <div class="stage-lane__title">
                <NTag size="small" type="info" :bordered="false" class="mono">Stage {{ stage }} · 并行</NTag>
                <span class="muted-text tabular-nums">{{ tasksInStage(stage).length }} 张表</span>
              </div>
              <NButton v-if="canWrite" size="tiny" secondary type="primary" @click="openNewTask(stage)"><template #icon><Plus :size="13" /></template>添加表</NButton>
            </div>
            <div class="stage-lane__body">
              <div v-if="tasksInStage(stage).length === 0" class="stage-lane__empty muted-text">
                {{ canWrite ? '当前阶段暂无表任务，点击右上角「+ 添加表」配置源/目标映射。' : '当前阶段暂无表任务。' }}
              </div>
              <StageTaskCard
                v-for="entry in tasksInStage(stage)" :key="entry.clientKey" :task="entry.data" :stage-number="stage"
                :source-ds="dsStore.byId(entry.data.sourceDataSourceId)" :target-ds="dsStore.byId(entry.data.targetDataSourceId)"
                :readonly="!canWrite"
                @edit="openEditTask(entry)" @preview-ddl="openSchemaPreviewFromTask(entry.data)"
                @clone="cloneTask(entry)" @delete="tasks = tasks.filter((t) => t.clientKey !== entry.clientKey)"
                @toggle-enabled="(v) => (entry.data.isEnabled = v)" @move-stage="(d) => moveTaskStage(entry, d)"
              />
            </div>
          </div>
          <NButton v-if="canWrite" size="small" dashed block @click="addNextStage"><template #icon><Plus :size="14" /></template>新增下一阶段 (Stage {{ (stageNumbers[stageNumbers.length - 1] ?? 1) + 1 }})</NButton>
        </div>
      </div>
    </NSpin>

    <TaskConfigDrawer
      v-if="drawerMounted"
      ref="taskDrawerRef"
      :key="drawerSessionKey"
      v-model:show="drawerShow"
      :task="drawerTaskDraft"
      :environment-key="form.environmentKey"
      :default-batch-size="currentEnvBatchSize"
      :readonly="!canWrite"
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
</style>
