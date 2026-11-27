<script setup lang="ts">
import { computed } from 'vue';

/**
 * 环境语义徽章：
 * 依据标准环境 Key（Prod 红 / Test 琥珀 / Dev 蓝 / 其他自定义中性灰）渲染统一胶囊标签。
 */
const props = withDefaults(
  defineProps<{
    /** 环境标识 Key（如 Prod / Test / Dev） */
    envKey?: string | null;
    /** 尺寸档位 */
    size?: 'small' | 'medium';
    /** 是否展示左侧语义圆点 */
    showDot?: boolean;
  }>(),
  {
    envKey: null,
    size: 'small',
    showDot: true,
  },
);

const toneClass = computed(() => {
  const key = props.envKey?.trim().toLowerCase();
  if (!key) return 'env-tag--custom';
  if (key === 'prod' || key === 'production') return 'env-tag--prod';
  if (key === 'test' || key === 'staging' || key === 'uat') return 'env-tag--test';
  if (key === 'dev' || key === 'development') return 'env-tag--dev';
  return 'env-tag--custom';
});

const displayText = computed(() => {
  const trimmed = props.envKey?.trim();
  return trimmed && trimmed.length > 0 ? trimmed : '未绑定';
});
</script>

<template>
  <span class="env-tag mono" :class="[toneClass, `env-tag--${size}`]">
    <span v-if="showDot" class="env-tag__dot" aria-hidden="true" />
    <span>{{ displayText }}</span>
  </span>
</template>

<style scoped>
.env-tag {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  border-radius: 999px;
  font-weight: 600;
  line-height: 1;
  white-space: nowrap;
}

.env-tag--small {
  padding: 3px 8px;
  font-size: 11px;
}

.env-tag--medium {
  padding: 5px 10px;
  font-size: 12px;
}

.env-tag__dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  flex-shrink: 0;
}

.env-tag--prod {
  color: var(--env-prod-fg);
  background-color: var(--env-prod-bg);
}
.env-tag--prod .env-tag__dot {
  background-color: var(--env-prod-dot);
}

.env-tag--test {
  color: var(--env-test-fg);
  background-color: var(--env-test-bg);
}
.env-tag--test .env-tag__dot {
  background-color: var(--env-test-dot);
}

.env-tag--dev {
  color: var(--env-dev-fg);
  background-color: var(--env-dev-bg);
}
.env-tag--dev .env-tag__dot {
  background-color: var(--env-dev-dot);
}

.env-tag--custom {
  color: var(--env-custom-fg);
  background-color: var(--env-custom-bg);
}
.env-tag--custom .env-tag__dot {
  background-color: var(--env-custom-dot);
}
</style>
