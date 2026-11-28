<script setup lang="ts">
import { computed, nextTick, ref } from 'vue';
import { NButton, NInput, NInputNumber, NSelect, NTooltip, useMessage } from 'naive-ui';
import { Keyboard, Search } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import { ENGINE_META, validateEndpointFieldValue } from '@/constants/engines';
import { useEnvironmentStore } from '@/stores/environments';
import VarInsertInput from '@/components/common/VarInsertInput.vue';
import { buildDiscoverDatabasesPayload, type EngineFormModel } from './engineFormModel';

/**
 * 通用结构化基础连接字段区块（无全局单例状态，严格绑定父级引擎专属 ViewModel 实例）：
 * - 遵循自然填写动线：名称/环境 -> 主机/端口 -> 用户名/密码 -> 数据库名（支持「查找」下拉选择或手动输入/${VAR}）-> 默认 Schema；
 * - 每次切换引擎或重新打开抽屉时，已检索库列表随组件卸载自动清空。
 */
const props = defineProps<{
  model: EngineFormModel;
  isEditMode: boolean;
  editingHasPassword: boolean;
  existingDataSourceId?: string | null;
}>();

const message = useMessage();
const envStore = useEnvironmentStore();

const discovering = ref(false);
const discoveredDatabases = ref<string[]>([]);
const useDropdownMode = ref(false);
const dropdownOpen = ref(false);

const engineMeta = computed(() => ENGINE_META[props.model.engine]);
const envOptions = computed(() =>
  envStore.items.map((env) => ({ label: `${env.key ?? ''} — ${env.name ?? ''}`, value: env.key ?? '' })),
);
const dbSelectOptions = computed(() =>
  discoveredDatabases.value.map((name) => ({ label: name, value: name })),
);

const hostError = computed(() => validateEndpointFieldValue(props.model.host, { isHost: true }));
const dbError = computed(() =>
  validateEndpointFieldValue(props.model.databaseName, { isOracleDatabase: props.model.engine === 'Oracle' }),
);
const schemaError = computed(() => validateEndpointFieldValue(props.model.defaultSchema));
const userError = computed(() => validateEndpointFieldValue(props.model.username));

/** 点击「查找」连接服务端检索可见数据库列表；成功后自动展开可搜索可自由输入的下拉框 */
async function handleDiscoverDatabases() {
  if (!props.model.host.trim()) {
    message.warning('请先填写主机地址后再查找数据库');
    return;
  }
  if (hostError.value) {
    message.warning(`主机地址无效：${hostError.value}`);
    return;
  }
  if (!props.model.username.trim()) {
    message.warning('请先填写用户名后再查找数据库');
    return;
  }
  if (userError.value) {
    message.warning(`用户名无效：${userError.value}`);
    return;
  }
  if (props.model.engine === 'Oracle' && !props.model.databaseName.trim()) {
    message.warning('Oracle 需先手动填写服务名 (Service Name) 后才能建连检索');
    return;
  }

  discovering.value = true;
  try {
    const res = await apiClient.POST('/api/datasources/databases', {
      body: buildDiscoverDatabasesPayload(props.model, props.existingDataSourceId),
    });
    const data = unwrapApiResponse(res);
    const list = data.databases ?? [];
    discoveredDatabases.value = list;

    if (list.length === 0) {
      message.info('连接成功，但未检索到可见数据库，请直接手动输入');
      return;
    }

    useDropdownMode.value = true;
    await nextTick();
    dropdownOpen.value = true;
    message.success(`已检索到 ${list.length} 个可用${engineMeta.value.databaseLabel}`);
  } catch (e) {
    message.error(extractErrorMessage(e, '检索数据库列表失败，可直接手动输入'));
  } finally {
    discovering.value = false;
  }
}

function switchToManualInput() {
  dropdownOpen.value = false;
  useDropdownMode.value = false;
}
</script>

<template>
  <div class="base-conn">
    <div class="base-conn__grid-2">
      <div class="base-conn__field">
        <span class="base-conn__label">数据源名称 *</span>
        <NInput v-model:value="model.name" :placeholder="`例如：生产 ${engineMeta.shortName} 实例`" />
      </div>
      <div class="base-conn__field">
        <span class="base-conn__label">默认绑定环境</span>
        <NSelect v-model:value="model.environmentKey" :options="envOptions" clearable placeholder="可选（支持运行时覆盖）" />
      </div>
    </div>

    <div class="base-conn__grid-host">
      <div class="base-conn__field">
        <span class="base-conn__label">主机地址 *</span>
        <VarInsertInput
          v-model="model.host"
          :environment-key="model.environmentKey"
          :status="hostError ? 'error' : undefined"
          placeholder="例如：10.20.1.15 或 ${DB_HOST}"
        />
        <span v-if="hostError" class="base-conn__err">{{ hostError }}</span>
      </div>
      <div class="base-conn__field">
        <span class="base-conn__label">端口 (0 = {{ engineMeta.defaultPort }})</span>
        <NInputNumber
          :value="model.port"
          :min="0"
          :max="65535"
          :show-button="false"
          :placeholder="`默认 ${engineMeta.defaultPort}`"
          @update:value="(v) => (model.port = v ?? 0)"
        />
      </div>
    </div>

    <div class="base-conn__grid-2">
      <div class="base-conn__field">
        <span class="base-conn__label">用户名 *</span>
        <VarInsertInput
          v-model="model.username"
          :environment-key="model.environmentKey"
          :status="userError ? 'error' : undefined"
          placeholder="例如：sync_user 或 ${DB_USER}"
        />
        <span v-if="userError" class="base-conn__err">{{ userError }}</span>
      </div>
      <div class="base-conn__field">
        <span class="base-conn__label">密码（只写加密）</span>
        <NInput
          v-model:value="model.password"
          type="password"
          show-password-on="click"
          autocomplete="new-password"
          :placeholder="isEditMode && editingHasPassword ? '已加密，留空不修改' : '输入密码（无密开发库可留空）'"
        />
      </div>
    </div>

    <!-- 数据库名：默认直接手动输入或插入 ${VAR}；点击「查找」自动检索并切换为可搜索下拉（仍支持直接键入新值） -->
    <div class="base-conn__field">
      <div class="base-conn__label-row">
        <span class="base-conn__label">{{ engineMeta.databaseLabel }} *</span>
        <span v-if="useDropdownMode" class="base-conn__meta mono">
          已检索 {{ discoveredDatabases.length }} 项（可搜索或直接输入）
        </span>
      </div>
      <div class="base-conn__db-row">
        <div class="base-conn__db-input">
          <NSelect
            v-if="useDropdownMode"
            v-model:show="dropdownOpen"
            :value="model.databaseName || null"
            :options="dbSelectOptions"
            filterable
            tag
            clearable
            :status="dbError ? 'error' : undefined"
            class="mono"
            placeholder="从下拉选择，或直接输入库名"
            @update:value="(v) => (model.databaseName = v ?? '')"
          />
          <VarInsertInput
            v-else
            v-model="model.databaseName"
            :environment-key="model.environmentKey"
            :status="dbError ? 'error' : undefined"
            :placeholder="engineMeta.databasePlaceholder"
          />
        </div>

        <NTooltip v-if="useDropdownMode" trigger="hover">
          <template #trigger>
            <NButton secondary aria-label="切换手动输入与变量模式" @click="switchToManualInput">
              <template #icon><Keyboard :size="14" /></template>
              手输
            </NButton>
          </template>
          切回手动输入与 ${VAR} 变量模式
        </NTooltip>

        <NTooltip trigger="hover">
          <template #trigger>
            <NButton secondary type="primary" :loading="discovering" @click="handleDiscoverDatabases">
              <template #icon><Search :size="14" /></template>
              查找
            </NButton>
          </template>
          使用当前主机与账号检索服务端可选数据库
        </NTooltip>
      </div>
      <span v-if="dbError" class="base-conn__err">{{ dbError }}</span>
    </div>

    <div class="base-conn__field">
      <span class="base-conn__label">默认 Schema</span>
      <VarInsertInput
        v-model="model.defaultSchema"
        :environment-key="model.environmentKey"
        :status="schemaError ? 'error' : undefined"
        :placeholder="engineMeta.defaultSchemaHint"
      />
      <span v-if="schemaError" class="base-conn__err">{{ schemaError }}</span>
    </div>
  </div>
</template>

<style scoped>
.base-conn { display: flex; flex-direction: column; gap: 14px; }
.base-conn__field { display: flex; flex-direction: column; gap: 5px; }
.base-conn__label-row { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.base-conn__label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.base-conn__meta { font-size: 11px; color: var(--color-primary); }
.base-conn__err { font-size: 11px; color: var(--status-error-fg); }
.base-conn__grid-2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
.base-conn__grid-host { display: grid; grid-template-columns: minmax(0, 1fr) 136px; gap: 12px; }
.base-conn__db-row { display: flex; align-items: center; gap: 6px; }
.base-conn__db-input { flex: 1; min-width: 0; }
</style>
