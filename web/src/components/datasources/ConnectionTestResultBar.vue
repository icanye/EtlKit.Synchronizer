<script setup lang="ts">
import { computed } from 'vue';
import { NButton } from 'naive-ui';
import { CheckCircle2, X, XCircle } from 'lucide-vue-next';
import type { ConnectionTestResult } from '@/api/types';

/**
 * 数据源连通性测试结果条：
 * 严格渲染后端 POST /api/datasources/test 与 POST /api/datasources/{id}/test 返回的
 * ConnectionTestResult（200 OK 下通过 isSuccess 区分连通成功或失败），并直观展示引擎能力标签。
 */
const props = withDefaults(
  defineProps<{
    /** 后端返回的连通性探测结果；为空时不渲染 */
    result: ConnectionTestResult | null;
    /** 可选上下文标题（例如列表页测通时展示的数据源与环境名） */
    title?: string;
    /** 是否展示右上角关闭按钮 */
    closable?: boolean;
  }>(),
  {
    title: '',
    closable: false,
  },
);

const emit = defineEmits<{
  close: [];
}>();

/** 后端能力键到简明中文标签的映射（覆盖 Doris 与 MySQL 探测项） */
const CAPABILITY_LABELS: Record<string, string> = {
  alive_be_count: '存活 BE',
  recommended_replication_num: '推荐副本',
  fe_http_port: 'FE HTTP',
  be_http_port: 'BE HTTP',
  local_infile: 'LOCAL INFILE',
  max_allowed_packet: '最大包大小',
  trusted_for_local_infile: '已授信 LOCAL INFILE',
};

const capabilityEntries = computed(() => {
  const caps = props.result?.capabilities;
  if (!caps) {
    return [];
  }
  return Object.entries(caps).map(([key, value]) => ({
    key,
    label: CAPABILITY_LABELS[key] ?? key,
    value,
  }));
});

const isSuccess = computed(() => props.result?.isSuccess === true);
</script>

<template>
  <div
    v-if="result"
    class="test-result-bar"
    :class="isSuccess ? 'test-result-bar--ok' : 'test-result-bar--fail'"
    role="status"
  >
    <div class="test-result-bar__main">
      <div class="test-result-bar__line">
        <CheckCircle2 v-if="isSuccess" :size="15" class="test-result-bar__icon" />
        <XCircle v-else :size="15" class="test-result-bar__icon" />

        <span class="test-result-bar__status">
          {{ title ? `${title} · ` : '' }}{{ isSuccess ? '连接成功' : '连接失败' }}
        </span>

        <span
          v-if="result.latencyMs !== undefined"
          class="test-result-bar__pill mono tabular-nums"
        >
          {{ result.latencyMs }} ms
        </span>

        <span
          v-if="isSuccess && result.serverVersion"
          class="test-result-bar__version mono"
          :title="result.serverVersion"
        >
          {{ result.serverVersion }}
        </span>
      </div>

      <div v-if="isSuccess && capabilityEntries.length > 0" class="test-result-bar__caps">
        <span
          v-for="cap in capabilityEntries"
          :key="cap.key"
          class="test-result-bar__cap mono"
        >
          <span class="test-result-bar__cap-label">{{ cap.label }}</span>
          <span class="test-result-bar__cap-val">{{ cap.value }}</span>
        </span>
      </div>

      <div v-if="!isSuccess" class="test-result-bar__error">
        {{ result.errorMessage || '无法建立数据库连接，请检查主机地址、端口、账号凭据与网络策略。' }}
      </div>
    </div>

    <NButton
      v-if="closable"
      size="tiny"
      quaternary
      aria-label="关闭测通结果"
      @click="emit('close')"
    >
      <template #icon><X :size="14" /></template>
    </NButton>
  </div>
</template>

<style scoped>
.test-result-bar {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 10px;
  padding: 10px 12px;
  border-radius: var(--radius-md);
  border: 1px solid var(--border-color);
  font-size: 12px;
}

.test-result-bar--ok {
  background-color: var(--status-success-bg);
  color: var(--status-success-fg);
  border-color: var(--status-success-fg);
}

.test-result-bar--fail {
  background-color: var(--status-error-bg);
  color: var(--status-error-fg);
  border-color: var(--status-error-fg);
}

.test-result-bar__main {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
  flex: 1;
}

.test-result-bar__line {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.test-result-bar__icon {
  flex-shrink: 0;
}

.test-result-bar__status {
  font-weight: 600;
  white-space: nowrap;
}

.test-result-bar__pill {
  padding: 1px 6px;
  border-radius: var(--radius-sm);
  background-color: var(--bg-surface);
  color: var(--text-primary);
  font-size: 11px;
  font-weight: 600;
}

.test-result-bar__version {
  color: var(--text-secondary);
  font-size: 11px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 320px;
}

.test-result-bar__caps {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.test-result-bar__cap {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 7px;
  border-radius: 999px;
  background-color: var(--bg-surface);
  border: 1px solid var(--border-color);
  font-size: 11px;
  color: var(--text-primary);
}

.test-result-bar__cap-label {
  color: var(--text-muted);
}

.test-result-bar__cap-val {
  font-weight: 600;
}

.test-result-bar__error {
  line-height: 1.45;
  word-break: break-word;
}
</style>
