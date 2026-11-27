<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { NAlert, NCollapse, NCollapseItem, NInputNumber, NSwitch } from 'naive-ui';
import type { DbEngine, DorisDriverOptions, DriverProfileOptionsDto } from '@/api/types';
import {
  ENGINE_META,
  validateExtraSafeParameterKey,
  validateExtraSafeParameterValue,
} from '@/constants/engines';
import KeyValueTable from '@/components/common/KeyValueTable.vue';

/**
 * 按数据库引擎动态裁剪的安全驱动参数表单：
 * - Doris：3x2 紧凑参数区 + 折叠 beHostMap，彻底隐藏 trustedForLocalInfile；
 * - MySQL：默认折叠且关闭 LOCAL INFILE 门控，开启时弹出宿主机文件读取风险警示；
 * - 全引擎：通过 KeyValueTable + ENGINE_META 白名单与高危黑名单实时拦截非法扩展参数。
 */
const props = defineProps<{
  engine: DbEngine;
  modelValue: DriverProfileOptionsDto;
}>();

const emit = defineEmits<{
  'update:modelValue': [value: DriverProfileOptionsDto];
  'validation-change': [hasErrors: boolean];
}>();

const beHostMapHasErrors = ref(false);
const extraParamsHasErrors = ref(false);

const hasValidationErrors = computed(
  () => (props.engine === 'Doris' && beHostMapHasErrors.value) || extraParamsHasErrors.value,
);
watch(hasValidationErrors, (val) => emit('validation-change', val), { immediate: true });

const defaultDoris = (): DorisDriverOptions => ({
  feHttpPort: 8030,
  beHttpPort: 8040,
  beHostMap: {},
  twoPhaseCommit: false,
  streamLoadTimeoutSeconds: 600,
  maxFilterRatio: 0,
  probeConnectTimeoutMilliseconds: 1500,
});

const dorisOpts = computed<DorisDriverOptions>(() => ({
  ...defaultDoris(),
  ...(props.modelValue.doris ?? {}),
}));

const extraAllowlist = computed(() => ENGINE_META[props.engine].extraParamAllowlist);

function patchOptions(patch: Partial<DriverProfileOptionsDto>) {
  emit('update:modelValue', { ...props.modelValue, ...patch });
}

function patchDoris(patch: Partial<DorisDriverOptions>) {
  patchOptions({ doris: { ...dorisOpts.value, ...patch } });
}

const validateExtraKey = (key: string) => validateExtraSafeParameterKey(props.engine, key);
const validateNoWhitespaceOrCtrl = (label: string) => (val: string) =>
  /[;\0\r\n\s]/.test(val) ? `${label}禁止包含空白、分号或控制字符` : null;
</script>

<template>
  <div class="driver-opts">
    <!-- Apache Doris 专属 Stream Load 参数区（3x2 紧凑网格，隐藏 MySQL LOCAL INFILE） -->
    <section v-if="engine === 'Doris'" class="driver-opts__block">
      <div class="driver-opts__heading">Apache Doris Stream Load 参数</div>
      <div class="driver-opts__grid-3">
        <div class="driver-opts__field">
          <span class="driver-opts__label">FE HTTP 端口</span>
          <NInputNumber
            :value="dorisOpts.feHttpPort ?? 8030" :min="1" :max="65535" size="small" :show-button="false"
            @update:value="(v) => patchDoris({ feHttpPort: v ?? 8030 })"
          />
        </div>
        <div class="driver-opts__field">
          <span class="driver-opts__label">BE HTTP 端口</span>
          <NInputNumber
            :value="dorisOpts.beHttpPort ?? 8040" :min="1" :max="65535" size="small" :show-button="false"
            @update:value="(v) => patchDoris({ beHttpPort: v ?? 8040 })"
          />
        </div>
        <div class="driver-opts__field">
          <span class="driver-opts__label">加载超时 (秒)</span>
          <NInputNumber
            :value="dorisOpts.streamLoadTimeoutSeconds ?? 600" :min="1" size="small" :show-button="false"
            @update:value="(v) => patchDoris({ streamLoadTimeoutSeconds: v ?? 600 })"
          />
        </div>
        <div class="driver-opts__field">
          <span class="driver-opts__label">最大过滤率</span>
          <NInputNumber
            :value="dorisOpts.maxFilterRatio ?? 0" :min="0" :max="1" :step="0.01" size="small" :show-button="false"
            @update:value="(v) => patchDoris({ maxFilterRatio: v ?? 0 })"
          />
        </div>
        <div class="driver-opts__field">
          <span class="driver-opts__label">BE 探活超时 (ms)</span>
          <NInputNumber
            :value="dorisOpts.probeConnectTimeoutMilliseconds ?? 1500" :min="100" size="small" :show-button="false"
            @update:value="(v) => patchDoris({ probeConnectTimeoutMilliseconds: v ?? 1500 })"
          />
        </div>
        <div class="driver-opts__field driver-opts__switch-field">
          <span class="driver-opts__label">两阶段提交 (2PC)</span>
          <NSwitch
            size="small" :value="dorisOpts.twoPhaseCommit === true"
            @update:value="(v) => patchDoris({ twoPhaseCommit: v })"
          />
        </div>
      </div>
    </section>

    <NCollapse arrow-placement="right" class="driver-opts__collapse">
      <!-- Doris BE NAT 主机映射（默认折叠） -->
      <NCollapseItem v-if="engine === 'Doris'" name="beHostMap" title="BE NAT 主机映射 (beHostMap)">
        <div class="muted-text driver-opts__hint">
          BE 内网地址在 1.5s 探活超时后自动回退至 feHost 转发，仅跨网段直连优化时需配置。
        </div>
        <KeyValueTable
          :model-value="dorisOpts.beHostMap ?? {}"
          key-placeholder="BE 内网地址，如 172.18.0.5"
          value-placeholder="可达地址，支持 ${VAR}"
          add-button-text="添加 BE 映射"
          empty-text="未配置映射（默认自动探测并回退 feHost）"
          :validate-key="validateNoWhitespaceOrCtrl('BE 主机名')"
          :validate-value="validateNoWhitespaceOrCtrl('映射地址')"
          @update:model-value="(val) => patchDoris({ beHostMap: val })"
          @validation-change="(hasErr) => (beHostMapHasErrors = hasErr)"
        />
      </NCollapseItem>

      <!-- MySQL LOCAL INFILE 安全门控（默认折叠且关闭，仅 MySQL 可见） -->
      <NCollapseItem v-if="engine === 'MySql'" name="mysqlInfile" title="MySQL 高速导入门控 (LOCAL INFILE)">
        <div class="driver-opts__inline-switch">
          <div>
            <div class="driver-opts__label">授信启用 AllowLoadLocalInfile</div>
            <div class="muted-text">默认关闭，直接走安全的参数化多行 INSERT 通道</div>
          </div>
          <NSwitch
            size="small" :value="modelValue.trustedForLocalInfile === true"
            @update:value="(v) => patchOptions({ trustedForLocalInfile: v })"
          />
        </div>
        <NAlert v-if="modelValue.trustedForLocalInfile === true" type="warning" show-icon class="driver-opts__warn">
          安全警示：恶意 MySQL 服务端可借 0xFB LOCAL INFILE 读取宿主机文件。仅对可信内网自建实例开启；云 RDS 禁用时引擎会自动回退至多行 INSERT。
        </NAlert>
      </NCollapseItem>

      <!-- 通用超时、批次与 SSL 选项（默认折叠） -->
      <NCollapseItem name="general" title="通用超时、批次覆盖与 SSL">
        <div class="driver-opts__grid-3">
          <div class="driver-opts__field">
            <span class="driver-opts__label">连接超时 (秒)</span>
            <NInputNumber
              :value="modelValue.connectTimeoutSeconds ?? 15" :min="1" size="small" :show-button="false"
              @update:value="(v) => patchOptions({ connectTimeoutSeconds: v ?? 15 })"
            />
          </div>
          <div class="driver-opts__field">
            <span class="driver-opts__label">命令超时覆盖 (秒)</span>
            <NInputNumber
              :value="modelValue.commandTimeoutSeconds ?? null" :min="1" placeholder="继承环境" size="small" :show-button="false"
              @update:value="(v) => patchOptions({ commandTimeoutSeconds: v ?? null })"
            />
          </div>
          <div class="driver-opts__field">
            <span class="driver-opts__label">批次大小覆盖</span>
            <NInputNumber
              :value="modelValue.batchSizeOverride ?? null" :min="1" placeholder="继承任务" size="small" :show-button="false"
              @update:value="(v) => patchOptions({ batchSizeOverride: v ?? null })"
            />
          </div>
        </div>

        <div class="driver-opts__ssl-row">
          <div class="driver-opts__toggle-item">
            <NSwitch size="small" :value="modelValue.useSsl === true" @update:value="(v) => patchOptions({ useSsl: v })" />
            <span>启用 SSL / TLS 加密传输</span>
          </div>
          <div class="driver-opts__toggle-item">
            <NSwitch
              size="small" :value="modelValue.trustServerCertificate !== false"
              @update:value="(v) => patchOptions({ trustServerCertificate: v })"
            />
            <span>信任自签名服务端证书</span>
          </div>
        </div>
      </NCollapseItem>

      <!-- 扩展安全参数白名单（默认折叠） -->
      <NCollapseItem name="extraParams" title="扩展安全连接参数 (白名单)">
        <div class="muted-text driver-opts__hint">
          仅放行 {{ ENGINE_META[engine].displayName }} 白名单键，自动拦截 Integrated Security、Passfile、TNS_ADMIN 等高危参数。
        </div>
        <KeyValueTable
          :model-value="modelValue.extraSafeParameters ?? {}"
          key-placeholder="选择白名单参数名"
          value-placeholder="参数值（支持 ${VAR}）"
          add-button-text="添加安全参数"
          empty-text="无额外安全参数"
          :key-suggestions="extraAllowlist"
          :validate-key="validateExtraKey"
          :validate-value="validateExtraSafeParameterValue"
          @update:model-value="(val) => patchOptions({ extraSafeParameters: val })"
          @validation-change="(hasErr) => (extraParamsHasErrors = hasErr)"
        />
      </NCollapseItem>
    </NCollapse>
  </div>
</template>

<style scoped>
.driver-opts { display: flex; flex-direction: column; gap: 12px; }
.driver-opts__block {
  padding: 12px; border: 1px solid var(--border-color); border-radius: var(--radius-md);
  background-color: var(--bg-surface-muted);
}
.driver-opts__heading { font-size: 12px; font-weight: 600; color: var(--text-primary); margin-bottom: 10px; }
.driver-opts__grid-3 { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; }
.driver-opts__field { display: flex; flex-direction: column; gap: 4px; }
.driver-opts__switch-field { justify-content: space-between; align-items: flex-start; padding-bottom: 4px; }
.driver-opts__label { font-size: 12px; color: var(--text-secondary); }
.driver-opts__collapse { border-top: 1px solid var(--border-color); padding-top: 4px; }
.driver-opts__hint { margin-bottom: 8px; }
.driver-opts__inline-switch { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.driver-opts__warn { margin-top: 10px; font-size: 12px; }
.driver-opts__ssl-row { display: flex; flex-wrap: wrap; gap: 18px; margin-top: 12px; }
.driver-opts__toggle-item { display: inline-flex; align-items: center; gap: 8px; font-size: 12px; color: var(--text-primary); cursor: pointer; }
</style>
