<script setup lang="ts">
import { computed } from 'vue';
import { NCollapse, NCollapseItem, NInputNumber, NSwitch } from 'naive-ui';
import {
  ENGINE_META,
  validateExtraSafeParameterKey,
  validateExtraSafeParameterValue,
} from '@/constants/engines';
import KeyValueTable from '@/components/common/KeyValueTable.vue';
import type { EngineFormModel } from './engineFormModel';

/**
 * 通用驱动折叠配置面板（超时、批次覆盖、SSL 与引擎白名单扩展参数）：
 * 各引擎专属表单视图可通过 #extra-panels 插槽插入各自特有折叠项（如 Doris beHostMap / MySQL LOCAL INFILE）。
 */
const props = defineProps<{
  model: EngineFormModel;
}>();

const emit = defineEmits<{
  'extra-params-validation': [hasErrors: boolean];
}>();

const engineMeta = computed(() => ENGINE_META[props.model.engine]);
const validateExtraKey = (key: string) => validateExtraSafeParameterKey(props.model.engine, key);
</script>

<template>
  <NCollapse arrow-placement="right" class="driver-collapse">
    <slot name="extra-panels" />

    <NCollapseItem name="general" title="通用超时、批次覆盖与 SSL">
      <div class="driver-collapse__grid-3">
        <div class="driver-collapse__field">
          <span class="driver-collapse__label">连接超时 (秒)</span>
          <NInputNumber
            :value="model.connectTimeoutSeconds"
            :min="1"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.connectTimeoutSeconds = v ?? 15)"
          />
        </div>
        <div class="driver-collapse__field">
          <span class="driver-collapse__label">命令超时覆盖 (秒)</span>
          <NInputNumber
            :value="model.commandTimeoutSeconds"
            :min="1"
            placeholder="继承环境"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.commandTimeoutSeconds = v ?? null)"
          />
        </div>
        <div class="driver-collapse__field">
          <span class="driver-collapse__label">批次大小覆盖</span>
          <NInputNumber
            :value="model.batchSizeOverride"
            :min="1"
            placeholder="继承任务"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.batchSizeOverride = v ?? null)"
          />
        </div>
      </div>

      <div class="driver-collapse__ssl-row">
        <div class="driver-collapse__toggle">
          <NSwitch v-model:value="model.useSsl" size="small" />
          <span>启用 SSL / TLS 加密传输</span>
        </div>
        <div class="driver-collapse__toggle">
          <NSwitch v-model:value="model.trustServerCertificate" size="small" />
          <span>信任自签名服务端证书</span>
        </div>
      </div>
    </NCollapseItem>

    <NCollapseItem name="extraParams" title="扩展安全连接参数 (白名单)">
      <div class="muted-text driver-collapse__hint">
        仅放行 {{ engineMeta.displayName }} 白名单键，自动拦截 Integrated Security、Passfile、TNS_ADMIN 等高危参数。
      </div>
      <KeyValueTable
        :model-value="model.extraSafeParameters"
        key-placeholder="选择白名单参数名"
        value-placeholder="参数值（支持 ${VAR}）"
        add-button-text="添加安全参数"
        empty-text="无额外安全参数"
        :key-suggestions="engineMeta.extraParamAllowlist"
        :validate-key="validateExtraKey"
        :validate-value="validateExtraSafeParameterValue"
        @update:model-value="(val) => (model.extraSafeParameters = val)"
        @validation-change="(hasErr) => emit('extra-params-validation', hasErr)"
      />
    </NCollapseItem>
  </NCollapse>
</template>

<style scoped>
.driver-collapse { border-top: 1px solid var(--border-color); padding-top: 4px; }
.driver-collapse__grid-3 { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; }
.driver-collapse__field { display: flex; flex-direction: column; gap: 4px; }
.driver-collapse__label { font-size: 12px; color: var(--text-secondary); }
.driver-collapse__hint { margin-bottom: 8px; }
.driver-collapse__ssl-row { display: flex; flex-wrap: wrap; gap: 18px; margin-top: 12px; }
.driver-collapse__toggle { display: inline-flex; align-items: center; gap: 8px; font-size: 12px; color: var(--text-primary); }
</style>
