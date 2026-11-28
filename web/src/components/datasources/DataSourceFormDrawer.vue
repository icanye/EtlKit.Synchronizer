<script setup lang="ts">
import { computed, h, onMounted, onUnmounted, ref } from 'vue';
import {
  NButton, NDrawer, NDrawerContent, NRadioButton, NRadioGroup, NSelect, NSpin, useMessage, type SelectOption,
} from 'naive-ui';
import { PlugZap, Save, X } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type { ConnectionTestResult, DataSourceResponse, DataSourceShareScope, DbEngine } from '@/api/types';
import { DATA_SOURCE_SHARE_SCOPE_META, DATA_SOURCE_SHARE_SCOPE_OPTIONS } from '@/constants/auth';
import { ENGINE_META } from '@/constants/engines';
import { useAuthStore } from '@/stores/auth';
import { useEnvironmentStore } from '@/stores/environments';
import ConnectionTestResultBar from './ConnectionTestResultBar.vue';
import {
  ENGINE_SELECT_OPTIONS,
  buildTestAdHocDataSourcePayload,
  buildUpsertDataSourcePayload,
  createEngineFormModel,
  filterEngineOption,
  hydrateEngineFormModel,
  validateEngineFormModel,
  type EngineFormModel,
} from './engineFormModel';
import { ENGINE_FORM_VIEWS } from './engines/registry';

/**
 * 结构化数据源配置抽屉（560px，禁用遮罩误关）：
 * - 数据库类型使用可检索下拉框（AutoComplete 过滤）；编辑模式下严格锁定不可修改数据库类型；
 * - 每次新建、编辑或切换数据库引擎均创建全新独立的 EngineFormModel 实例并挂载对应引擎的专属视图组件，
 *   彻底消除跨引擎或跨打开会话之间的表单状态共享。
 */
const props = defineProps<{ show: boolean; dataSourceId?: string | null }>();
const emit = defineEmits<{
  'update:show': [value: boolean];
  saved: [item: DataSourceResponse];
  'after-leave': [];
}>();

const message = useMessage();
const authStore = useAuthStore();
const envStore = useEnvironmentStore();
const isAdmin = computed(() => authStore.isAdmin);
const shareScopeDescription = computed(() => {
  const scope = activeModel.value?.shareScope ?? 'Private';
  return DATA_SOURCE_SHARE_SCOPE_META[scope]?.description ?? '';
});

const isEditMode = computed(() => Boolean(props.dataSourceId));
const loadingDetail = ref(Boolean(props.dataSourceId));
const saving = ref(false);
const testing = ref(false);
const editingHasPassword = ref(false);
const driverOptionsHasErrors = ref(false);
const testResult = ref<ConnectionTestResult | null>(null);
let disposed = false;

/** 当前选中的数据库引擎、该引擎专属视图模型实例与递增渲染键（保证切换引擎时彻底重建子视图） */
const selectedEngine = ref<DbEngine>('SqlServer');
const engineInstanceSeq = ref(1);
const activeModel = ref<EngineFormModel | null>(
  props.dataSourceId ? null : createEngineFormModel('SqlServer', envStore.currentEnvironmentKey || null),
);

const activeEngineView = computed(() => ENGINE_FORM_VIEWS[selectedEngine.value]);

const drawerShow = computed({
  get: () => props.show,
  set: (visible: boolean) => {
    if (!visible && saving.value) return;
    emit('update:show', visible);
  },
});

function closeDrawer() {
  if (saving.value) return;
  emit('update:show', false);
}

function forceCloseDrawer() {
  emit('update:show', false);
}

/** 自定义下拉项渲染：展示引擎色点、名称与默认端口 */
function renderEngineLabel(option: SelectOption) {
  const eng = option.value as DbEngine;
  const meta = ENGINE_META[eng];
  if (!meta) return String(option.label ?? '');
  return h('div', { class: 'ds-engine-opt' }, [
    h('span', { class: 'ds-engine-opt__left' }, [
      h('span', { class: 'ds-engine-opt__dot', style: { backgroundColor: meta.fgVar } }),
      h('span', meta.displayName),
    ]),
    h('span', { class: 'mono muted-text ds-engine-opt__port' }, `:${meta.defaultPort}`),
  ]);
}

/**
 * 新建态切换数据库引擎：销毁旧引擎视图与旧 ViewModel，为新引擎构造全新独立实例。
 * 编辑态受下拉禁用保护并额外做卫语句拦截，严禁变更已有数据源的引擎类型。
 */
function handleEngineChange(nextEngine: DbEngine) {
  if (isEditMode.value || !nextEngine || nextEngine === selectedEngine.value) return;
  selectedEngine.value = nextEngine;
  driverOptionsHasErrors.value = false;
  testResult.value = null;
  engineInstanceSeq.value += 1;
  activeModel.value = createEngineFormModel(nextEngine, envStore.currentEnvironmentKey || null);
}

async function handleTestConnection() {
  const model = activeModel.value;
  if (!model) return;
  const err = validateEngineFormModel(model, driverOptionsHasErrors.value);
  if (err) return message.warning(err);
  testing.value = true;
  testResult.value = null;
  try {
    // 编辑态且密码留空时透传 existingDataSourceId，后端按安全门控复用既有加密凭据（严禁回填 "******"）。
    const payload = buildTestAdHocDataSourcePayload(model, isEditMode.value ? props.dataSourceId : null);
    const result = unwrapApiResponse(
      await apiClient.POST('/api/datasources/test', { body: payload }),
    );
    if (!disposed) testResult.value = result;
  } catch (e) {
    if (!disposed) {
      const errMsg = extractErrorMessage(e, '测试连接请求失败');
      // 将后端 400 安全校验（如留空密码但修改主机/端口/用户名或降级 SSL）同步呈现在抽屉内结果条与 Toast 中。
      testResult.value = { isSuccess: false, errorMessage: errMsg };
      message.error(errMsg, { duration: 6000 });
    }
  } finally {
    if (!disposed) testing.value = false;
  }
}

async function handleSave() {
  const model = activeModel.value;
  if (!model) return;
  const err = validateEngineFormModel(model, driverOptionsHasErrors.value);
  if (err) return message.warning(err);
  saving.value = true;
  try {
    const payload = buildUpsertDataSourcePayload(model, isAdmin.value);
    const res = isEditMode.value && props.dataSourceId
      ? await apiClient.POST('/api/datasources/{id}/update', { params: { path: { id: props.dataSourceId } }, body: payload })
      : await apiClient.POST('/api/datasources', { body: payload });
    const saved = unwrapApiResponse(res);
    message.success(isEditMode.value ? '数据源已更新' : '数据源已创建');
    emit('saved', saved);
    saving.value = false;
    forceCloseDrawer();
  } catch (e) {
    message.error(extractErrorMessage(e, '保存数据源失败'));
  } finally {
    saving.value = false;
  }
}

onMounted(async () => {
  // 将环境预加载纳入 try/catch，避免后端暂不可达时产生未捕获拒绝并导致编辑态 loadingDetail 永久卡死。
  try {
    await envStore.ensureLoaded();
  } catch (e) {
    if (!disposed) {
      message.warning(extractErrorMessage(e, '加载运行环境列表失败，环境选择项暂不可用'));
    }
  }
  if (disposed) return;

  if (!props.dataSourceId) {
    if (activeModel.value && !activeModel.value.environmentKey && envStore.currentEnvironmentKey) {
      activeModel.value.environmentKey = envStore.currentEnvironmentKey;
    }
    loadingDetail.value = false;
    return;
  }

  loadingDetail.value = true;
  try {
    const res = await apiClient.GET('/api/datasources/{id}', { params: { path: { id: props.dataSourceId } } });
    if (disposed) return;
    const detail = unwrapApiResponse(res);
    const hydrated = hydrateEngineFormModel(detail);
    editingHasPassword.value = detail.hasPassword === true;
    selectedEngine.value = hydrated.engine;
    engineInstanceSeq.value += 1;
    activeModel.value = hydrated;
  } catch (e) {
    if (!disposed) {
      message.error(extractErrorMessage(e, '加载数据源详情失败'));
      forceCloseDrawer();
    }
  } finally {
    if (!disposed) loadingDetail.value = false;
  }
});

onUnmounted(() => {
  disposed = true;
});
</script>

<template>
  <NDrawer
    v-model:show="drawerShow"
    :width="560"
    placement="right"
    :mask-closable="false"
    :close-on-esc="false"
    :auto-focus="false"
    @after-leave="emit('after-leave')"
  >
    <NDrawerContent :native-scrollbar="true">
      <template #header>
        <div class="ds-drawer-header">
          <span>{{ isEditMode ? '编辑数据源' : '新建数据源' }}</span>
          <NButton quaternary circle size="small" aria-label="关闭抽屉" :disabled="saving" @click.stop="closeDrawer">
            <template #icon><X :size="16" /></template>
          </NButton>
        </div>
      </template>

      <NSpin :show="loadingDetail">
        <div class="ds-form">
          <div class="ds-form__field">
            <div class="ds-form__label-row">
              <span class="ds-form__label">数据库类型 *</span>
              <span v-if="isEditMode" class="muted-text ds-form__lock-hint">编辑模式不可修改类型</span>
            </div>
            <NSelect
              :value="selectedEngine"
              :options="ENGINE_SELECT_OPTIONS"
              :filterable="!isEditMode"
              :filter="filterEngineOption"
              :disabled="isEditMode || saving"
              :render-label="renderEngineLabel"
              placeholder="输入关键词检索数据库类型，如 SQL Server / MySQL / Doris / Oracle / PG"
              @update:value="handleEngineChange"
            />
          </div>

          <!-- 共享范围（仅 Admin 可配置：决定公共资产的源/目可用边界） -->
          <div v-if="isAdmin && activeModel" class="ds-form__field">
            <div class="ds-form__label-row">
              <span class="ds-form__label">共享范围 (shareScope)</span>
            </div>
            <NRadioGroup
              :value="activeModel.shareScope"
              size="small"
              :disabled="saving"
              @update:value="(v: DataSourceShareScope) => { if (activeModel) activeModel.shareScope = v; }"
            >
              <NRadioButton
                v-for="opt in DATA_SOURCE_SHARE_SCOPE_OPTIONS"
                :key="opt.value"
                :value="opt.value"
              >
                {{ opt.label }}
              </NRadioButton>
            </NRadioGroup>
            <span class="muted-text ds-form__lock-hint">{{ shareScopeDescription }}</span>
          </div>

          <!-- 按当前数据库类型挂载独立专属视图与独立 ViewModel 实例，切换类型时销毁重建 -->
          <component
            :is="activeEngineView"
            v-if="activeModel"
            :key="`${selectedEngine}-${engineInstanceSeq}`"
            :model="activeModel"
            :is-edit-mode="isEditMode"
            :editing-has-password="editingHasPassword"
            :existing-data-source-id="dataSourceId"
            @validation-change="(v: boolean) => (driverOptionsHasErrors = v)"
          />

          <ConnectionTestResultBar :result="testResult" />
        </div>
      </NSpin>

      <template #footer>
        <div class="drawer-footer">
          <NButton :loading="testing" :disabled="loadingDetail || saving || !activeModel" @click="handleTestConnection">
            <template #icon><PlugZap :size="15" /></template>测试连接
          </NButton>
          <div class="drawer-footer-actions">
            <NButton :disabled="saving" @click="closeDrawer">取消</NButton>
            <NButton type="primary" :loading="saving" :disabled="loadingDetail || !activeModel" @click="handleSave">
              <template #icon><Save :size="15" /></template>保存
            </NButton>
          </div>
        </div>
      </template>
    </NDrawerContent>
  </NDrawer>
</template>

<style scoped>
.ds-drawer-header { display: flex; align-items: center; justify-content: space-between; width: 100%; }
.ds-form { display: flex; flex-direction: column; gap: 14px; }
.ds-form__field { display: flex; flex-direction: column; gap: 5px; }
.ds-form__label-row { display: flex; align-items: center; justify-content: space-between; }
.ds-form__label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.ds-form__lock-hint { font-size: 11px; }
.ds-engine-opt { display: flex; align-items: center; justify-content: space-between; width: 100%; gap: 12px; }
.ds-engine-opt__left { display: inline-flex; align-items: center; gap: 8px; }
.ds-engine-opt__dot { width: 8px; height: 8px; border-radius: 50%; flex-shrink: 0; }
.ds-engine-opt__port { font-size: 11px; }
</style>
