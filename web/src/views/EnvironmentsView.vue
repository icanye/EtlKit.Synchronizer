<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue';
import { NAlert, NButton, NEmpty, NInput, NInputNumber, NSpin, useDialog, useMessage } from 'naive-ui';
import { Plus, Save, Trash2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type { EnvironmentResponse, UpsertEnvironmentRequest } from '@/api/types';
import { useAuthStore } from '@/stores/auth';
import { useEnvironmentStore } from '@/stores/environments';
import EnvTag from '@/components/common/EnvTag.vue';
import KeyValueTable from '@/components/common/KeyValueTable.vue';

/**
 * 运行环境配置中心（/environments）：
 * 左主右从布局管理 Dev / Test / Prod 及自定义环境默认参数与 ${VAR} 变量字典，
 * 变更完成后实时刷新 useEnvironmentStore 以联动顶栏切换器与数据源插值气泡。
 */
const ENV_KEY_PATTERN = /^[A-Za-z0-9_-]{1,64}$/;
const VAR_KEY_PATTERN = /^[A-Za-z_][A-Za-z0-9_]*$/;

const message = useMessage();
const dialog = useDialog();
const authStore = useAuthStore();
const envStore = useEnvironmentStore();
/** 仅系统管理员可维护运行环境配置，运维人员只读查看并引用 ${VAR} */
const canManage = computed(() => authStore.isAdmin);

const mode = ref<'edit' | 'create'>('edit');
const selectedKey = ref('');
const loadingDetail = ref(false);
const saving = ref(false);
const deleting = ref(false);
const varsHasErrors = ref(false);
/** 详情拉取递增序号与卸载标记（BUG-FE-07）：防快速切换环境或切至新建态时慢响应串写表单 */
let detailSeq = 0;
let disposed = false;

const form = reactive({
  key: '', name: '', description: '',
  defaultBatchSize: 2000, maxParallelTables: 4, defaultCommandTimeoutSeconds: 120,
  variables: {} as Record<string, string>,
});

const isCreateMode = computed(() => mode.value === 'create');
const keyError = computed(() =>
  isCreateMode.value && form.key && !ENV_KEY_PATTERN.test(form.key.trim())
    ? '仅支持 1~64 位字母、数字、下划线或短横线'
    : null,
);

function applyProfileToForm(env: EnvironmentResponse) {
  Object.assign(form, {
    key: env.key ?? '', name: env.name ?? '', description: env.description ?? '',
    defaultBatchSize: env.defaultBatchSize ?? 2000, maxParallelTables: env.maxParallelTables ?? 4,
    defaultCommandTimeoutSeconds: env.defaultCommandTimeoutSeconds ?? 120, variables: { ...(env.variables ?? {}) },
  });
}

function startCreate() {
  detailSeq += 1;
  loadingDetail.value = false;
  mode.value = 'create';
  selectedKey.value = '';
  Object.assign(form, {
    key: '', name: '', description: '',
    defaultBatchSize: 2000, maxParallelTables: 4, defaultCommandTimeoutSeconds: 120, variables: {},
  });
}

async function selectEnvironment(key: string) {
  if (!key) return;
  const seq = ++detailSeq;
  mode.value = 'edit';
  selectedKey.value = key;
  const cached = envStore.byKey(key);
  if (cached) applyProfileToForm(cached);
  loadingDetail.value = true;
  try {
    const res = await apiClient.GET('/api/environments/{key}', { params: { path: { key } } });
    // 仅当本次响应仍为最新序号且仍停留在同一编辑环境时才回填，杜绝跨环境串写。
    if (disposed || seq !== detailSeq || mode.value !== 'edit' || selectedKey.value !== key) return;
    applyProfileToForm(unwrapApiResponse(res));
  } catch (e) {
    if (disposed || seq !== detailSeq) return;
    message.error(extractErrorMessage(e, '加载环境详情失败'));
  } finally {
    if (!disposed && seq === detailSeq) loadingDetail.value = false;
  }
}

function validateForm(): string | null {
  const trimmedKey = form.key.trim();
  if (!trimmedKey || !ENV_KEY_PATTERN.test(trimmedKey)) {
    return '环境 Key 不能为空且仅允许 1~64 位字母、数字、下划线或短横线';
  }
  if (!form.name.trim()) return '请输入环境名称';
  if (!(form.defaultBatchSize > 0)) return '默认批次大小必须大于 0';
  if (!(form.maxParallelTables > 0)) return '最大并发同步表数必须大于 0';
  if (!(form.defaultCommandTimeoutSeconds > 0)) return '默认命令超时必须大于 0';
  if (varsHasErrors.value) return '环境变量字典中存在非法变量名或重复键，请修正后再保存';
  return null;
}

async function handleSave() {
  const err = validateForm();
  if (err) return message.warning(err);
  const trimmedKey = form.key.trim();
  const payload: UpsertEnvironmentRequest = {
    key: trimmedKey, name: form.name.trim(), description: form.description.trim() || null,
    defaultBatchSize: form.defaultBatchSize, maxParallelTables: form.maxParallelTables,
    defaultCommandTimeoutSeconds: form.defaultCommandTimeoutSeconds, variables: { ...form.variables },
  };
  saving.value = true;
  try {
    // 编辑模式走 /update 且保持 key 只读，避免后端 upsert 意外新建环境。
    const res = isCreateMode.value
      ? await apiClient.POST('/api/environments', { body: payload })
      : await apiClient.POST('/api/environments/{key}/update', { params: { path: { key: selectedKey.value } }, body: payload });
    const saved = unwrapApiResponse(res);
    message.success(isCreateMode.value ? `已创建环境 ${saved.key ?? trimmedKey}` : '环境配置已保存');
    detailSeq += 1;
    await envStore.refresh();
    if (disposed) return;
    mode.value = 'edit';
    selectedKey.value = saved.key ?? trimmedKey;
    applyProfileToForm(saved);
  } catch (e) {
    message.error(extractErrorMessage(e, '保存环境配置失败'));
  } finally {
    saving.value = false;
  }
}

function handleDelete() {
  const targetKey = selectedKey.value;
  if (!targetKey || isCreateMode.value) return;
  dialog.warning({
    title: `删除环境「${targetKey}」`,
    content: '若该环境正被数据源或同步作业引用，后端将返回 409 冲突并拒绝删除。确认继续吗？',
    positiveText: '确认删除', negativeText: '取消',
    onPositiveClick: async () => {
      deleting.value = true;
      try {
        unwrapVoidResponse(await apiClient.POST('/api/environments/{key}/delete', { params: { path: { key: targetKey } } }));
        message.success(`已删除环境 ${targetKey}`);
        await envStore.refresh();
        const nextKey = envStore.items[0]?.key;
        if (nextKey) await selectEnvironment(nextKey);
        else startCreate();
      } catch (e) {
        message.error(extractErrorMessage(e, '删除环境失败'));
      } finally {
        deleting.value = false;
      }
    },
  });
}

onMounted(async () => {
  try {
    await envStore.refresh();
    if (disposed) return;
    const preferred = envStore.byKey(envStore.currentEnvironmentKey)?.key ?? envStore.items[0]?.key;
    if (preferred) await selectEnvironment(preferred);
    else if (canManage.value) startCreate();
  } catch (e) {
    if (!disposed) message.error(extractErrorMessage(e, '加载运行环境列表失败'));
  }
});

onUnmounted(() => {
  disposed = true;
  detailSeq += 1;
});
</script>

<template>
  <div class="page-container">
    <NAlert v-if="!canManage" type="info" :bordered="false">
      环境配置由系统管理员统一维护，运维人员可只读查看并引用 &#36;{VAR}
    </NAlert>

    <div class="env-layout">
      <!-- 左侧 280px 环境列表 -->
      <aside class="surface-card env-sidebar">
        <div class="env-sidebar__header">
          <h2 class="section-title">环境列表</h2>
          <NButton v-if="canManage" size="small" type="primary" @click="startCreate">
            <template #icon><Plus :size="14" /></template>
            新建
          </NButton>
        </div>

        <NSpin :show="envStore.loading">
          <div v-if="envStore.items.length === 0 && !envStore.loading" class="env-sidebar__empty">
            <NEmpty description="暂无运行环境" size="small">
              <template v-if="canManage" #extra><NButton size="small" type="primary" @click="startCreate">新建环境</NButton></template>
            </NEmpty>
          </div>

          <div v-else class="env-sidebar__list">
            <button
              v-for="env in envStore.items" :key="env.key" type="button" class="env-card"
              :class="{ 'is-selected': !isCreateMode && env.key === selectedKey }"
              @click="env.key && selectEnvironment(env.key)"
            >
              <div class="env-card__top">
                <EnvTag :env-key="env.key" />
                <span class="env-card__name">{{ env.name || '未命名' }}</span>
                <span class="env-card__vars mono tabular-nums">{{ Object.keys(env.variables ?? {}).length }} 项</span>
              </div>
              <div class="env-card__meta mono tabular-nums muted-text">
                批次 {{ env.defaultBatchSize ?? 2000 }} · 并发 {{ env.maxParallelTables ?? 4 }} · 超时 {{ env.defaultCommandTimeoutSeconds ?? 120 }}s
              </div>
            </button>
          </div>
        </NSpin>
      </aside>

      <!-- 右侧详情与 ${VAR} 变量字典编辑卡片 -->
      <section class="surface-card env-detail">
        <div class="env-detail__header">
          <div class="env-detail__title-row">
            <h2 class="section-title">{{ isCreateMode ? '新建运行环境' : (canManage ? '编辑环境' : '环境详情') }}</h2>
            <EnvTag v-if="!isCreateMode && selectedKey" :env-key="selectedKey" size="medium" />
          </div>
          <div v-if="canManage" class="page-toolbar-group">
            <NButton v-if="!isCreateMode && selectedKey" size="small" type="error" secondary :loading="deleting" @click="handleDelete">
              <template #icon><Trash2 :size="14" /></template>
              删除
            </NButton>
            <NButton size="small" type="primary" :loading="saving" @click="handleSave">
              <template #icon><Save :size="14" /></template>
              保存
            </NButton>
          </div>
        </div>

        <NSpin :show="loadingDetail">
          <div class="env-form">
            <div class="env-form__grid-2">
              <div class="env-form__field">
                <label class="env-form__label">环境标识 (Key) *</label>
                <NInput v-model:value="form.key" :disabled="!canManage || !isCreateMode" :status="keyError ? 'error' : undefined" class="mono" placeholder="例如：Prod / Staging / UAT" />
                <span v-if="keyError" class="env-form__err">{{ keyError }}</span>
                <span v-else-if="!isCreateMode && canManage" class="muted-text">编辑模式下 Key 锁定只读，防止误创建新环境</span>
              </div>
              <div class="env-form__field">
                <label class="env-form__label">显示名称 *</label>
                <NInput v-model:value="form.name" :disabled="!canManage" placeholder="例如：生产环境" />
              </div>
            </div>

            <div class="env-form__field">
              <label class="env-form__label">描述说明</label>
              <NInput v-model:value="form.description" :disabled="!canManage" placeholder="可选：说明该环境面向的集群或用途" />
            </div>

            <div class="env-form__grid-3">
              <div class="env-form__field">
                <label class="env-form__label">默认批次大小 (行) *</label>
                <NInputNumber v-model:value="form.defaultBatchSize" :disabled="!canManage" :min="1" :step="500" />
              </div>
              <div class="env-form__field">
                <label class="env-form__label">最大并发同步表数 *</label>
                <NInputNumber v-model:value="form.maxParallelTables" :disabled="!canManage" :min="1" :max="64" />
              </div>
              <div class="env-form__field">
                <label class="env-form__label">默认命令超时 (秒) *</label>
                <NInputNumber v-model:value="form.defaultCommandTimeoutSeconds" :disabled="!canManage" :min="1" :step="30" />
              </div>
            </div>

            <div class="env-form__vars">
              <div class="env-form__vars-head">
                <span class="section-title">环境变量字典 (${VAR})</span>
                <span class="muted-text">数据源配置中可通过 <code class="mono">${KEY}</code> 动态引用</span>
              </div>
              <KeyValueTable
                v-model="form.variables"
                :disabled="!canManage"
                key-placeholder="变量名，如 DORIS_FE_HOST"
                value-placeholder="变量值，如 10.20.2.30"
                add-button-text="添加变量"
                empty-text="暂无环境变量"
                show-var-copy-chip
                :key-pattern="VAR_KEY_PATTERN"
                key-pattern-message="变量名须匹配 ^[A-Za-z_][A-Za-z0-9_]*$"
                @validation-change="(v) => (varsHasErrors = v)"
              />
            </div>
          </div>
        </NSpin>
      </section>
    </div>
  </div>
</template>

<style scoped>
.env-layout { display: grid; grid-template-columns: 280px minmax(0, 1fr); gap: 16px; align-items: start; }
.env-sidebar, .env-detail { display: flex; flex-direction: column; }
.env-sidebar { padding: 14px; gap: 12px; }
.env-sidebar__header, .env-detail__header { display: flex; align-items: center; justify-content: space-between; }
.env-sidebar__empty { padding: 24px 0; }
.env-sidebar__list { display: flex; flex-direction: column; gap: 8px; }
.env-card { width: 100%; padding: 10px 12px; border: 1px solid var(--border-color); border-radius: var(--radius-md); background: var(--bg-surface); text-align: left; cursor: pointer; display: flex; flex-direction: column; gap: 6px; }
.env-card:hover { background: var(--bg-hover); }
.env-card.is-selected { background: var(--bg-active); border-color: var(--color-primary); }
.env-card__top { display: flex; align-items: center; gap: 8px; min-width: 0; }
.env-card__name { font-weight: 600; color: var(--text-primary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
.env-card__vars, .env-card__meta { font-size: 11px; color: var(--text-muted); flex-shrink: 0; }
.env-detail { padding: 18px 20px; gap: 16px; }
.env-detail__header { padding-bottom: 12px; border-bottom: 1px solid var(--border-color); }
.env-detail__title-row { display: flex; align-items: center; gap: 10px; }
.env-form { display: flex; flex-direction: column; gap: 16px; }
.env-form__grid-2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 14px; }
.env-form__grid-3 { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 14px; }
.env-form__field { display: flex; flex-direction: column; gap: 5px; }
.env-form__label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.env-form__err { font-size: 11px; color: var(--status-error-fg); }
.env-form__vars { display: flex; flex-direction: column; gap: 10px; padding-top: 8px; border-top: 1px solid var(--border-color); }
.env-form__vars-head { display: flex; align-items: baseline; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
</style>
