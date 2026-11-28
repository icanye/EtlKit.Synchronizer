<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { NCollapseItem, NInputNumber, NSwitch } from 'naive-ui';
import KeyValueTable from '@/components/common/KeyValueTable.vue';
import BaseConnectionFields from '../BaseConnectionFields.vue';
import CommonDriverCollapse from '../CommonDriverCollapse.vue';
import type { DorisFormModel } from '../engineFormModel';

/**
 * Apache Doris 专属数据源参数视图（绑定独立的 DorisFormModel 实例）：
 * 呈现 Stream Load 3x2 参数区与折叠 beHostMap NAT 映射，彻底不渲染 MySQL LOCAL INFILE。
 */
defineProps<{
  model: DorisFormModel;
  isEditMode: boolean;
  editingHasPassword: boolean;
  existingDataSourceId?: string | null;
}>();

const emit = defineEmits<{ 'validation-change': [hasErrors: boolean] }>();

const beHostMapHasErrors = ref(false);
const extraParamsHasErrors = ref(false);
const hasAnyErrors = computed(() => beHostMapHasErrors.value || extraParamsHasErrors.value);
watch(hasAnyErrors, (v) => emit('validation-change', v), { immediate: true });

const validateNoWhitespaceOrCtrl = (label: string) => (val: string) =>
  /[;\0\r\n\s]/.test(val) ? `${label}禁止包含空白、分号或控制字符` : null;
</script>

<template>
  <div class="engine-form-view">
    <BaseConnectionFields
      :model="model"
      :is-edit-mode="isEditMode"
      :editing-has-password="editingHasPassword"
      :existing-data-source-id="existingDataSourceId"
    />

    <section class="doris-block">
      <div class="doris-block__heading">Apache Doris Stream Load 参数</div>
      <div class="doris-block__grid-3">
        <div class="doris-block__field">
          <span class="doris-block__label">FE HTTP 端口</span>
          <NInputNumber
            :value="model.doris.feHttpPort"
            :min="1"
            :max="65535"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.doris.feHttpPort = v ?? 8030)"
          />
        </div>
        <div class="doris-block__field">
          <span class="doris-block__label">BE HTTP 端口</span>
          <NInputNumber
            :value="model.doris.beHttpPort"
            :min="1"
            :max="65535"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.doris.beHttpPort = v ?? 8040)"
          />
        </div>
        <div class="doris-block__field">
          <span class="doris-block__label">加载超时 (秒)</span>
          <NInputNumber
            :value="model.doris.streamLoadTimeoutSeconds"
            :min="1"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.doris.streamLoadTimeoutSeconds = v ?? 600)"
          />
        </div>
        <div class="doris-block__field">
          <span class="doris-block__label">最大过滤率</span>
          <NInputNumber
            :value="model.doris.maxFilterRatio"
            :min="0"
            :max="1"
            :step="0.01"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.doris.maxFilterRatio = v ?? 0)"
          />
        </div>
        <div class="doris-block__field">
          <span class="doris-block__label">BE 探活超时 (ms)</span>
          <NInputNumber
            :value="model.doris.probeConnectTimeoutMilliseconds"
            :min="100"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.doris.probeConnectTimeoutMilliseconds = v ?? 1500)"
          />
        </div>
        <div class="doris-block__field doris-block__switch">
          <span class="doris-block__label">两阶段提交 (2PC)</span>
          <NSwitch v-model:value="model.doris.twoPhaseCommit" size="small" />
        </div>
      </div>
    </section>

    <CommonDriverCollapse :model="model" @extra-params-validation="(v) => (extraParamsHasErrors = v)">
      <template #extra-panels>
        <NCollapseItem name="beHostMap" title="BE NAT 主机映射 (beHostMap)">
          <div class="muted-text doris-block__hint">
            BE 内网地址在 1.5s 探活超时后自动回退至 feHost 转发，仅跨网段直连优化时需配置。
          </div>
          <KeyValueTable
            :model-value="model.doris.beHostMap"
            key-placeholder="BE 内网地址，如 172.18.0.5"
            value-placeholder="可达地址，支持 ${VAR}"
            add-button-text="添加 BE 映射"
            empty-text="未配置映射（默认自动探测并回退 feHost）"
            :validate-key="validateNoWhitespaceOrCtrl('BE 主机名')"
            :validate-value="validateNoWhitespaceOrCtrl('映射地址')"
            @update:model-value="(val) => (model.doris.beHostMap = val)"
            @validation-change="(hasErr) => (beHostMapHasErrors = hasErr)"
          />
        </NCollapseItem>
      </template>
    </CommonDriverCollapse>
  </div>
</template>

<style scoped>
.engine-form-view { display: flex; flex-direction: column; gap: 14px; }
.doris-block {
  padding: 12px;
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  background-color: var(--bg-surface-muted);
}
.doris-block__heading { font-size: 12px; font-weight: 600; color: var(--text-primary); margin-bottom: 10px; }
.doris-block__grid-3 { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; }
.doris-block__field { display: flex; flex-direction: column; gap: 4px; }
.doris-block__switch { justify-content: space-between; align-items: flex-start; padding-bottom: 4px; }
.doris-block__label { font-size: 12px; color: var(--text-secondary); }
.doris-block__hint { margin-bottom: 8px; }
</style>
