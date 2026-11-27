<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import {
  NButton, NDrawer, NDrawerContent, NInput, NInputNumber, NSelect, NSpin, useMessage,
} from 'naive-ui';
import { PlugZap, Save, X } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  ConnectionTestResult, DataSourceResponse, DbEngine, DriverProfileOptionsDto, UpsertDataSourceRequest,
} from '@/api/types';
import { DB_ENGINES, ENGINE_META, validateEndpointFieldValue } from '@/constants/engines';
import { useEnvironmentStore } from '@/stores/environments';
import VarInsertInput from '@/components/common/VarInsertInput.vue';
import DriverOptionsForm from './DriverOptionsForm.vue';
import ConnectionTestResultBar from './ConnectionTestResultBar.vue';

/**
 * 结构化数据源配置抽屉（560px 全视口遮罩）：
 * 严格遵循 AGENTS.md §3.1-§3.3：零裸连接串输入、密码只写留空传 null 保留原密文、
 * 切换数据库引擎时清理无关驱动专属参数并同步默认端口与 Schema 占位提示。
 */
const props = defineProps<{ show: boolean; dataSourceId?: string | null }>();
const emit = defineEmits<{ 'update:show': [value: boolean]; saved: [item: DataSourceResponse] }>();

const message = useMessage();
const envStore = useEnvironmentStore();

const loadingDetail = ref(false);
const saving = ref(false);
const testing = ref(false);
const editingHasPassword = ref(false);
const driverOptionsHasErrors = ref(false);
const testResult = ref<ConnectionTestResult | null>(null);

// 统一代理抽屉显隐状态，确保头部 ×、遮罩点击、ESC 与「取消」按钮均稳定触发 update:show。
const drawerShow = computed({
  get: () => props.show,
  set: (visible: boolean) => {
    if (!visible && saving.value) return;
    emit('update:show', visible);
  },
});

function closeDrawer() {
  drawerShow.value = false;
}

const defaultOptions = (engine: DbEngine): DriverProfileOptionsDto => ({
  connectTimeoutSeconds: 15, commandTimeoutSeconds: null, batchSizeOverride: null,
  useSsl: false, trustServerCertificate: true, trustedForLocalInfile: false, extraSafeParameters: {},
  doris: engine === 'Doris'
    ? { feHttpPort: 8030, beHttpPort: 8040, beHostMap: {}, twoPhaseCommit: false, streamLoadTimeoutSeconds: 600, maxFilterRatio: 0, probeConnectTimeoutMilliseconds: 1500 }
    : null,
});

const form = reactive({
  name: '', engine: 'SqlServer' as DbEngine, environmentKey: null as string | null,
  host: '', port: 0, databaseName: '', defaultSchema: '', username: '', password: '',
  options: defaultOptions('SqlServer'),
});

const isEditMode = computed(() => Boolean(props.dataSourceId));
const engineMeta = computed(() => ENGINE_META[form.engine]);
const envOptions = computed(() =>
  envStore.items.map((env) => ({ label: `${env.key ?? ''} — ${env.name ?? ''}`, value: env.key ?? '' })),
);
const hostError = computed(() => validateEndpointFieldValue(form.host, { isHost: true }));
const dbError = computed(() => validateEndpointFieldValue(form.databaseName, { isOracleDatabase: form.engine === 'Oracle' }));
const schemaError = computed(() => validateEndpointFieldValue(form.defaultSchema));
const userError = computed(() => validateEndpointFieldValue(form.username));

function resetForCreate() {
  editingHasPassword.value = false;
  testResult.value = null;
  Object.assign(form, {
    name: '', engine: 'SqlServer' as DbEngine, environmentKey: envStore.currentEnvironmentKey || null,
    host: '', port: 0, databaseName: '', defaultSchema: '', username: '', password: '',
    options: defaultOptions('SqlServer'),
  });
}

function hydrateFromDetail(d: DataSourceResponse) {
  const eng: DbEngine = d.engine ?? 'SqlServer';
  const base = defaultOptions(eng);
  editingHasPassword.value = d.hasPassword === true;
  testResult.value = null;
  Object.assign(form, {
    name: d.name ?? '', engine: eng, environmentKey: d.environmentKey ?? null,
    host: d.host ?? '', port: d.port ?? 0, databaseName: d.databaseName ?? '',
    defaultSchema: d.defaultSchema ?? '', username: d.username ?? '',
    // 安全护栏（AGENTS.md §3.2）：编辑态密码框永远保持空白，绝不回填掩码 "******"。
    password: '',
    options: {
      ...base, ...(d.options ?? {}),
      extraSafeParameters: { ...(d.options?.extraSafeParameters ?? {}) },
      doris: eng === 'Doris'
        ? { ...(base.doris ?? {}), ...(d.options?.doris ?? {}), beHostMap: { ...(d.options?.doris?.beHostMap ?? {}) } }
        : null,
    },
  });
}

function selectEngine(next: DbEngine) {
  if (form.engine === next) return;
  form.engine = next;
  testResult.value = null;
  // 切换引擎时仅保留新引擎白名单内的扩展参数，并清理无关的 Doris / MySQL 专属字段。
  const allowSet = new Set(ENGINE_META[next].extraParamAllowlist.map((k) => k.toLowerCase()));
  const keptExtra: Record<string, string> = {};
  for (const [k, v] of Object.entries(form.options.extraSafeParameters ?? {})) {
    if (allowSet.has(k.trim().toLowerCase())) keptExtra[k] = v;
  }
  form.options = {
    ...form.options,
    trustedForLocalInfile: next === 'MySql' ? Boolean(form.options.trustedForLocalInfile) : false,
    extraSafeParameters: keptExtra,
    doris: next === 'Doris' ? form.options.doris ?? defaultOptions('Doris').doris : null,
  };
}

function validateForm(): string | null {
  if (!form.name.trim()) return '请输入数据源名称';
  if (!form.host.trim()) return '请输入主机地址';
  if (hostError.value) return `主机地址无效：${hostError.value}`;
  if (form.port < 0 || form.port > 65535) return '端口必须为 0（引擎默认）或 1~65535';
  if (!form.databaseName.trim()) return `请输入${engineMeta.value.databaseLabel}`;
  if (dbError.value) return `${engineMeta.value.databaseLabel}无效：${dbError.value}`;
  if (schemaError.value) return `默认 Schema 无效：${schemaError.value}`;
  if (!form.username.trim()) return '请输入用户名';
  if (userError.value) return `用户名无效：${userError.value}`;
  if (driverOptionsHasErrors.value) return '驱动高级参数存在不合规或被安全策略拦截的配置项';
  return null;
}

function buildPayload(): UpsertDataSourceRequest {
  return {
    name: form.name.trim(), engine: form.engine, environmentKey: form.environmentKey?.trim() || null,
    host: form.host.trim(), port: form.port ?? 0, databaseName: form.databaseName.trim(),
    defaultSchema: form.defaultSchema.trim() || null, username: form.username.trim(),
    // 密码留空时显式传 null，通知后端保留原有 EncryptedPassword 不变。
    password: form.password.length > 0 ? form.password : null,
    options: {
      ...form.options,
      trustedForLocalInfile: form.engine === 'MySql' ? form.options.trustedForLocalInfile === true : false,
      doris: form.engine === 'Doris' ? form.options.doris : null,
    },
  };
}

async function handleTestConnection() {
  const err = validateForm();
  if (err) return message.warning(err);
  testing.value = true;
  testResult.value = null;
  try {
    testResult.value = unwrapApiResponse(await apiClient.POST('/api/datasources/test', { body: buildPayload() }));
  } catch (e) {
    message.error(extractErrorMessage(e, '测试连接请求失败'));
  } finally {
    testing.value = false;
  }
}

async function handleSave() {
  const err = validateForm();
  if (err) return message.warning(err);
  saving.value = true;
  try {
    const payload = buildPayload();
    const res = isEditMode.value && props.dataSourceId
      ? await apiClient.POST('/api/datasources/{id}/update', { params: { path: { id: props.dataSourceId } }, body: payload })
      : await apiClient.POST('/api/datasources', { body: payload });
    const saved = unwrapApiResponse(res);
    message.success(isEditMode.value ? '数据源已更新' : '数据源已创建');
    emit('saved', saved);
    closeDrawer();
  } catch (e) {
    message.error(extractErrorMessage(e, '保存数据源失败'));
  } finally {
    saving.value = false;
  }
}

watch(
  () => [props.show, props.dataSourceId] as const,
  async ([visible, id]) => {
    if (!visible) return;
    await envStore.ensureLoaded();
    if (!id) return resetForCreate();
    loadingDetail.value = true;
    try {
      const res = await apiClient.GET('/api/datasources/{id}', { params: { path: { id } } });
      hydrateFromDetail(unwrapApiResponse(res));
    } catch (e) {
      message.error(extractErrorMessage(e, '加载数据源详情失败'));
      closeDrawer();
    } finally {
      loadingDetail.value = false;
    }
  },
);
</script>

<template>
  <NDrawer v-model:show="drawerShow" :width="560" placement="right" :mask-closable="!saving" :close-on-esc="!saving" :auto-focus="false">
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
          <!-- 使用 span + role="radiogroup" 而非 label，防止浏览器将按钮组点击错误转发到首个控件 -->
          <div class="ds-form__field">
            <span class="ds-form__label">数据库引擎 *</span>
            <div class="ds-form__engines" role="radiogroup" aria-label="数据库引擎">
              <button
                v-for="eng in DB_ENGINES" :key="eng" type="button" role="radio"
                :aria-checked="form.engine === eng" :data-engine="eng"
                class="ds-form__engine-pill" :class="{ 'is-active': form.engine === eng }"
                :style="form.engine === eng ? { color: ENGINE_META[eng].fgVar, backgroundColor: ENGINE_META[eng].bgVar, borderColor: ENGINE_META[eng].borderVar } : undefined"
                @click.prevent.stop="selectEngine(eng)"
              >
                {{ ENGINE_META[eng].shortName }}
              </button>
            </div>
          </div>

          <div class="ds-form__grid-2">
            <div class="ds-form__field">
              <span class="ds-form__label">数据源名称 *</span>
              <NInput v-model:value="form.name" placeholder="例如：生产订单库 SQL Server" />
            </div>
            <div class="ds-form__field">
              <span class="ds-form__label">默认绑定环境</span>
              <NSelect v-model:value="form.environmentKey" :options="envOptions" clearable placeholder="可选（支持运行时覆盖）" />
            </div>
          </div>

          <div class="ds-form__grid-host">
            <div class="ds-form__field">
              <span class="ds-form__label">主机地址 *</span>
              <VarInsertInput v-model="form.host" :environment-key="form.environmentKey" :status="hostError ? 'error' : undefined" placeholder="例如：10.20.1.15 或 ${DB_HOST}" />
              <span v-if="hostError" class="ds-form__err">{{ hostError }}</span>
            </div>
            <div class="ds-form__field">
              <span class="ds-form__label">端口 (0 = {{ engineMeta.defaultPort }})</span>
              <NInputNumber v-model:value="form.port" :min="0" :max="65535" :show-button="false" :placeholder="`默认 ${engineMeta.defaultPort}`" />
            </div>
          </div>

          <div class="ds-form__grid-2">
            <div class="ds-form__field">
              <span class="ds-form__label">{{ engineMeta.databaseLabel }} *</span>
              <VarInsertInput v-model="form.databaseName" :environment-key="form.environmentKey" :status="dbError ? 'error' : undefined" :placeholder="engineMeta.databasePlaceholder" />
              <span v-if="dbError" class="ds-form__err">{{ dbError }}</span>
            </div>
            <div class="ds-form__field">
              <span class="ds-form__label">默认 Schema</span>
              <VarInsertInput v-model="form.defaultSchema" :environment-key="form.environmentKey" :status="schemaError ? 'error' : undefined" :placeholder="engineMeta.defaultSchemaHint" />
              <span v-if="schemaError" class="ds-form__err">{{ schemaError }}</span>
            </div>
          </div>

          <div class="ds-form__grid-2">
            <div class="ds-form__field">
              <span class="ds-form__label">用户名 *</span>
              <VarInsertInput v-model="form.username" :environment-key="form.environmentKey" :status="userError ? 'error' : undefined" placeholder="例如：sync_user 或 ${DB_USER}" />
              <span v-if="userError" class="ds-form__err">{{ userError }}</span>
            </div>
            <div class="ds-form__field">
              <span class="ds-form__label">密码（只写加密）</span>
              <NInput
                v-model:value="form.password" type="password" show-password-on="click" autocomplete="new-password"
                :placeholder="isEditMode && editingHasPassword ? '已加密，留空不修改' : '输入密码（无密开发库可留空）'"
              />
            </div>
          </div>

          <DriverOptionsForm v-model="form.options" :engine="form.engine" @validation-change="(v) => (driverOptionsHasErrors = v)" />
          <ConnectionTestResultBar :result="testResult" />
        </div>
      </NSpin>

      <template #footer>
        <div class="drawer-footer">
          <NButton :loading="testing" :disabled="loadingDetail || saving" @click="handleTestConnection">
            <template #icon><PlugZap :size="15" /></template>测试连接
          </NButton>
          <div class="drawer-footer-actions">
            <NButton :disabled="saving" @click="closeDrawer">取消</NButton>
            <NButton type="primary" :loading="saving" :disabled="loadingDetail" @click="handleSave">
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
.ds-form__label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.ds-form__err { font-size: 11px; color: var(--status-error-fg); }
.ds-form__engines { position: relative; z-index: 1; display: grid; grid-template-columns: repeat(5, minmax(0, 1fr)); gap: 6px; }
.ds-form__engine-pill { padding: 6px 4px; border: 1px solid var(--border-color); border-radius: var(--radius-sm); background: var(--bg-surface); color: var(--text-secondary); font-size: 12px; font-weight: 600; cursor: pointer; }
.ds-form__engine-pill:hover { background: var(--bg-hover); }
.ds-form__engine-pill.is-active { box-shadow: inset 0 0 0 1px currentColor; }
.ds-form__grid-2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
.ds-form__grid-host { display: grid; grid-template-columns: minmax(0, 1fr) 136px; gap: 12px; }
</style>
