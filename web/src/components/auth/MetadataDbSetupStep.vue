<script setup lang="ts">
import { computed, ref } from 'vue';
import { NAlert, NButton, NInput, NInputNumber, NSwitch } from 'naive-ui';
import {
  AlertTriangle,
  ArrowRight,
  CheckCircle2,
  Database,
  HardDrive,
  Lock,
  Plug,
  Server,
  User,
  XCircle,
} from 'lucide-vue-next';
import { ApiProblemError, extractErrorMessage } from '@/api/client';
import type { MetadataDatabaseTestResponse, MetadataDbProvider } from '@/api/types';
import {
  buildMetadataDatabaseRequest,
  DEFAULT_METADATA_PROVIDERS,
  DEFAULT_SQLITE_FILE_PATH,
  METADATA_DB_META,
  type MetadataDbFormState,
  validateMetadataDbForm,
} from '@/constants/metadataDb';
import { useAuthStore } from '@/stores/auth';

/**
 * 首次部署向导 Step 1：平台元数据库配置与连通性检测组件。
 * 严格采用结构化连接字段（严禁裸连接串输入），支持 SQLite / PostgreSQL / MySQL / SQL Server / Oracle
 * 5 种关系型元数据库切换、默认端口自动填充、连通性与空库状态探测及进入下一步前的强校验。
 */
const props = withDefaults(
  defineProps<{
    /** 结构化元数据库配置模型 */
    modelValue: MetadataDbFormState;
    /** 后端支持的平台元数据库引擎清单 */
    supportedProviders?: readonly MetadataDbProvider[];
    /** 最近一次连通性探测结果（由父级保持，返回 Step 1 时不丢失） */
    testResult: MetadataDatabaseTestResponse | null;
    /** 是否禁用交互 */
    disabled?: boolean;
  }>(),
  {
    supportedProviders: () => DEFAULT_METADATA_PROVIDERS,
    disabled: false,
  },
);

const emit = defineEmits<{
  'update:modelValue': [value: MetadataDbFormState];
  'update:testResult': [value: MetadataDatabaseTestResponse | null];
  next: [];
  /** 并发初始化冲突（409）时通知父视图刷新 bootstrap-status */
  conflict: [];
}>();

const authStore = useAuthStore();

const testing = ref(false);
const localError = ref<string | null>(null);
/** 标记端口是否被用户手工修改过；未修改时切换引擎自动带入目标默认端口 */
const portManuallyEdited = ref(false);
/** 递增测通请求序号，切换引擎或编辑字段后自动丢弃过期的在途响应 */
let testSeq = 0;

const providerCards = computed(() => {
  const list =
    props.supportedProviders && props.supportedProviders.length > 0
      ? props.supportedProviders
      : DEFAULT_METADATA_PROVIDERS;
  return list
    .filter((item): item is MetadataDbProvider => Boolean(METADATA_DB_META[item]))
    .map((item) => METADATA_DB_META[item]);
});

const currentMeta = computed(
  () => METADATA_DB_META[props.modelValue.provider] ?? METADATA_DB_META.Sqlite,
);
const isSqlite = computed(() => props.modelValue.provider === 'Sqlite');

function emitPatch(patch: Partial<MetadataDbFormState>) {
  // 任意连接字段变更均作废上次测通结果，防止“先测通 A 库再改填 B 库”绕过校验。
  testSeq += 1;
  localError.value = null;
  if (props.testResult !== null) {
    emit('update:testResult', null);
  }
  emit('update:modelValue', {
    ...props.modelValue,
    ...patch,
  });
}

function handleSelectProvider(provider: MetadataDbProvider) {
  if (props.disabled || testing.value || props.modelValue.provider === provider) {
    return;
  }
  const nextMeta = METADATA_DB_META[provider];
  const nextPort =
    provider === 'Sqlite'
      ? null
      : !portManuallyEdited.value || props.modelValue.port === null
        ? nextMeta.defaultPort
        : props.modelValue.port;

  emitPatch({
    provider,
    port: nextPort,
  });
}

function handlePortChange(value: number | null) {
  portManuallyEdited.value = value !== null;
  emitPatch({ port: value });
}

async function handleTestConnection() {
  localError.value = null;
  const validationError = validateMetadataDbForm(props.modelValue);
  if (validationError) {
    localError.value = validationError;
    return;
  }

  const reqSeq = ++testSeq;
  testing.value = true;
  try {
    const payload = buildMetadataDatabaseRequest(props.modelValue);
    const result = await authStore.testMetadataDatabase(payload);
    if (reqSeq !== testSeq) {
      return;
    }
    emit('update:testResult', result);
  } catch (err) {
    if (reqSeq !== testSeq) {
      return;
    }
    if (err instanceof ApiProblemError && err.status === 409) {
      emit('conflict');
      return;
    }
    emit('update:testResult', {
      isSuccess: false,
      provider: props.modelValue.provider,
      errorMessage: extractErrorMessage(err, '测试元数据库连通性失败，请检查配置与网络'),
    });
  } finally {
    if (reqSeq === testSeq) {
      testing.value = false;
    }
  }
}

function handleNext() {
  localError.value = null;
  const validationError = validateMetadataDbForm(props.modelValue);
  if (validationError) {
    localError.value = validationError;
    return;
  }

  if (props.testResult?.hasExistingUsers) {
    localError.value = '目标库已存在系统管理员记录，请更换空数据库并重新测试连通';
    return;
  }

  if (props.testResult && props.testResult.isSuccess === false) {
    localError.value = '当前元数据库连通性检测未通过，请修正连接参数并重新测试';
    return;
  }

  if (!isSqlite.value && props.testResult?.isSuccess !== true) {
    localError.value = '外部元数据库请先点击「测试连通」确认数据库可达且为空库后再进入下一步';
    return;
  }

  emit('next');
}
</script>

<template>
  <div class="meta-step">
    <!-- 5 种关系型元数据库切换卡片 -->
    <div class="meta-section">
      <div class="meta-section__label">选择平台元数据库引擎</div>
      <div class="provider-grid" role="radiogroup" aria-label="平台元数据库引擎">
        <button
          v-for="item in providerCards"
          :key="item.provider"
          type="button"
          role="radio"
          :aria-checked="modelValue.provider === item.provider"
          class="provider-card"
          :class="{ 'provider-card--active': modelValue.provider === item.provider }"
          :disabled="disabled || testing"
          @click="handleSelectProvider(item.provider)"
        >
          <span
            class="provider-card__dot"
            :style="{ backgroundColor: item.fgVar }"
            aria-hidden="true"
          />
          <span class="provider-card__name">{{ item.displayName }}</span>
          <span class="provider-card__sub tabular-nums">
            {{ item.defaultPort ? `端口 ${item.defaultPort}` : '默认内置' }}
          </span>
        </button>
      </div>
    </div>

    <!-- SQLite 零依赖配置区 -->
    <template v-if="isSqlite">
      <NAlert type="info" :bordered="false" class="meta-tip">
        内置嵌入式 SQLite（自动启用 WAL 并发模式），零外部数据库依赖、开箱即用；默认持久化于服务端
        <code class="mono">{{ DEFAULT_SQLITE_FILE_PATH }}</code>。
      </NAlert>

      <div class="meta-field">
        <label for="meta-sqlite-path">SQLite 数据文件路径 *</label>
        <NInput
          id="meta-sqlite-path"
          :value="modelValue.sqliteFilePath"
          :placeholder="DEFAULT_SQLITE_FILE_PATH"
          :disabled="disabled || testing"
          @update:value="(v) => emitPatch({ sqliteFilePath: v })"
        >
          <template #prefix><HardDrive :size="14" class="muted-text" /></template>
        </NInput>
      </div>
    </template>

    <!-- 外部关系型元数据库结构化字段（严禁裸连接串） -->
    <template v-else>
      <NAlert type="info" :bordered="false" class="meta-tip">
        请确认目标数据库已提前创建且账号具备建表（DDL）权限；建议先点击「测试连通」验证可达性与空库状态。
      </NAlert>

      <div class="meta-grid meta-grid--host-port">
        <div class="meta-field">
          <label for="meta-db-host">主机地址 *</label>
          <NInput
            id="meta-db-host"
            :value="modelValue.host"
            :placeholder="currentMeta.hostPlaceholder"
            :disabled="disabled || testing"
            @update:value="(v) => emitPatch({ host: v })"
          >
            <template #prefix><Server :size="14" class="muted-text" /></template>
          </NInput>
        </div>

        <div class="meta-field">
          <label for="meta-db-port">端口 *</label>
          <NInputNumber
            id="meta-db-port"
            :value="modelValue.port"
            :min="1"
            :max="65535"
            :show-button="false"
            :placeholder="String(currentMeta.defaultPort ?? '')"
            :disabled="disabled || testing"
            style="width: 100%"
            @update:value="handlePortChange"
          />
        </div>
      </div>

      <div class="meta-grid meta-grid--two-col">
        <div class="meta-field">
          <label for="meta-db-name">{{ currentMeta.databaseLabel }} *</label>
          <NInput
            id="meta-db-name"
            :value="modelValue.databaseName"
            :placeholder="currentMeta.databasePlaceholder"
            :disabled="disabled || testing"
            @update:value="(v) => emitPatch({ databaseName: v })"
          >
            <template #prefix><Database :size="14" class="muted-text" /></template>
          </NInput>
        </div>

        <div class="meta-field">
          <label for="meta-db-user">用户名 *</label>
          <NInput
            id="meta-db-user"
            :value="modelValue.username"
            :placeholder="currentMeta.usernamePlaceholder"
            autocomplete="off"
            :disabled="disabled || testing"
            @update:value="(v) => emitPatch({ username: v })"
          >
            <template #prefix><User :size="14" class="muted-text" /></template>
          </NInput>
        </div>
      </div>

      <div class="meta-field">
        <label for="meta-db-password">密码</label>
        <NInput
          id="meta-db-password"
          :value="modelValue.password"
          type="password"
          show-password-on="click"
          autocomplete="new-password"
          placeholder="请输入数据库登录密码（无密码本地库可留空）"
          :disabled="disabled || testing"
          @update:value="(v) => emitPatch({ password: v })"
        >
          <template #prefix><Lock :size="14" class="muted-text" /></template>
        </NInput>
      </div>

      <div class="meta-switches">
        <label class="meta-switch-item">
          <NSwitch
            size="small"
            :value="modelValue.useSsl"
            :disabled="disabled || testing"
            @update:value="(v) => emitPatch({ useSsl: v })"
          />
          <span>启用 SSL</span>
        </label>

        <label class="meta-switch-item">
          <NSwitch
            size="small"
            :value="modelValue.trustServerCertificate"
            :disabled="disabled || testing"
            @update:value="(v) => emitPatch({ trustServerCertificate: v })"
          />
          <span>信任自签证书</span>
        </label>
      </div>
    </template>

    <!-- 连通性测试结果条 -->
    <div
      v-if="testResult"
      class="meta-test-bar"
      :class="
        testResult.isSuccess
          ? testResult.hasExistingUsers
            ? 'meta-test-bar--warn'
            : 'meta-test-bar--ok'
          : 'meta-test-bar--fail'
      "
      role="status"
    >
      <CheckCircle2
        v-if="testResult.isSuccess && !testResult.hasExistingUsers"
        :size="15"
        class="meta-test-bar__icon"
      />
      <AlertTriangle
        v-else-if="testResult.isSuccess && testResult.hasExistingUsers"
        :size="15"
        class="meta-test-bar__icon"
      />
      <XCircle v-else :size="15" class="meta-test-bar__icon" />

      <div class="meta-test-bar__body">
        <template v-if="testResult.isSuccess && !testResult.hasExistingUsers">
          <span class="meta-test-bar__title">连接成功</span>
          <span v-if="testResult.serverVersion" class="meta-test-bar__sep">·</span>
          <span v-if="testResult.serverVersion" class="mono meta-test-bar__version">
            {{ testResult.serverVersion }}
          </span>
          <span v-if="testResult.latencyMs !== undefined" class="meta-test-bar__sep">·</span>
          <span v-if="testResult.latencyMs !== undefined" class="mono tabular-nums">
            {{ testResult.latencyMs }} ms
          </span>
        </template>

        <template v-else-if="testResult.isSuccess && testResult.hasExistingUsers">
          <div class="meta-test-bar__title">目标库已存在系统管理员记录，请更换空数据库</div>
          <div
            v-if="testResult.serverVersion || testResult.latencyMs !== undefined"
            class="meta-test-bar__sub mono tabular-nums"
          >
            {{ [testResult.serverVersion, testResult.latencyMs !== undefined ? `${testResult.latencyMs} ms` : ''].filter(Boolean).join(' · ') }}
          </div>
        </template>

        <template v-else>
          <div class="meta-test-bar__title">连接失败</div>
          <div class="meta-test-bar__err">
            {{ testResult.errorMessage || '无法连接目标元数据库，请检查主机、端口、库名与账号凭据' }}
          </div>
        </template>
      </div>
    </div>

    <NAlert v-if="localError" type="warning" :bordered="false">
      {{ localError }}
    </NAlert>

    <!-- Step 1 操作栏 -->
    <div class="meta-actions">
      <NButton
        secondary
        :loading="testing"
        :disabled="disabled"
        @click="handleTestConnection"
      >
        <template #icon><Plug :size="14" /></template>
        测试连通
      </NButton>

      <NButton
        type="primary"
        :disabled="disabled || testing"
        @click="handleNext"
      >
        下一步：创建管理员
        <template #icon><ArrowRight :size="14" /></template>
      </NButton>
    </div>
  </div>
</template>

<style scoped>
.meta-step {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
}

.meta-section {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.meta-section__label {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
}

.provider-grid {
  display: grid;
  grid-template-columns: repeat(5, minmax(0, 1fr));
  gap: 8px;
}

.provider-card {
  appearance: none;
  border: 1px solid var(--border-color);
  background-color: var(--bg-surface-muted);
  border-radius: var(--radius-md);
  padding: 10px 6px;
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 4px;
  cursor: pointer;
  color: var(--text-primary);
  font-family: var(--font-sans);
  transition:
    border-color 0.15s ease,
    background-color 0.15s ease,
    box-shadow 0.15s ease;
  min-width: 0;
}

.provider-card:hover:not(:disabled) {
  border-color: var(--border-strong);
  background-color: var(--bg-hover);
}

.provider-card--active {
  border-color: var(--color-primary);
  background-color: var(--color-primary-soft);
  box-shadow: 0 0 0 1px var(--color-primary);
}

.provider-card:disabled {
  opacity: 0.6;
  cursor: not-allowed;
}

.provider-card__dot {
  width: 8px;
  height: 8px;
  border-radius: 999px;
  flex-shrink: 0;
}

.provider-card__name {
  font-size: 12px;
  font-weight: 600;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  max-width: 100%;
}

.provider-card__sub {
  font-size: 11px;
  color: var(--text-muted);
  white-space: nowrap;
}

.meta-tip {
  font-size: 12px;
}

.meta-grid {
  display: grid;
  gap: 12px;
  min-width: 0;
}

.meta-grid--host-port {
  grid-template-columns: minmax(0, 2.2fr) minmax(0, 1fr);
}

.meta-grid--two-col {
  grid-template-columns: repeat(2, minmax(0, 1fr));
}

.meta-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.meta-field label {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
}

.meta-switches {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 20px;
  padding: 9px 12px;
  border-radius: var(--radius-md);
  border: 1px solid var(--border-color);
  background-color: var(--bg-surface-muted);
}

.meta-switch-item {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  font-size: 12px;
  color: var(--text-primary);
  cursor: pointer;
  user-select: none;
}

.meta-test-bar {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: var(--radius-md);
  border: 1px solid var(--border-color);
  font-size: 12px;
  line-height: 1.45;
}

.meta-test-bar--ok {
  background-color: var(--status-success-bg);
  color: var(--status-success-fg);
  border-color: var(--status-success-fg);
}

.meta-test-bar--warn {
  background-color: var(--status-warning-bg);
  color: var(--status-warning-fg);
  border-color: var(--status-warning-fg);
}

.meta-test-bar--fail {
  background-color: var(--status-error-bg);
  color: var(--status-error-fg);
  border-color: var(--status-error-fg);
}

.meta-test-bar__icon {
  flex-shrink: 0;
  margin-top: 2px;
}

.meta-test-bar__body {
  min-width: 0;
  flex: 1;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 4px 6px;
  overflow-wrap: anywhere;
}

.meta-test-bar__title {
  font-weight: 600;
}

.meta-test-bar__sep {
  opacity: 0.7;
}

.meta-test-bar__version {
  font-size: 11px;
  word-break: break-word;
}

.meta-test-bar__sub,
.meta-test-bar__err {
  width: 100%;
  font-size: 11px;
  word-break: break-word;
}

.meta-actions {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding-top: 4px;
}

@media (max-width: 520px) {
  .provider-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }

  .meta-grid--host-port,
  .meta-grid--two-col {
    grid-template-columns: minmax(0, 1fr);
  }

  .meta-actions {
    flex-direction: column-reverse;
    align-items: stretch;
  }
}
</style>
