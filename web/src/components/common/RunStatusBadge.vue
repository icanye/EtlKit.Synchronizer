<script setup lang="ts">
import { computed } from 'vue';
import type { SyncRunStatus } from '@/api/types';
import { RUN_STATUS_META } from '@/constants/syncPolicies';

/**
 * 6 种同步运行状态语义徽章：
 * Running 状态自动附加轻微蓝色呼吸脉冲点，其余状态保持静默清晰。
 */
const props = withDefaults(
  defineProps<{
    /** 运行状态枚举值 */
    status?: SyncRunStatus | null;
    /** 尺寸档位 */
    size?: 'small' | 'medium';
  }>(),
  {
    status: null,
    size: 'small',
  },
);

const meta = computed(() => (props.status ? RUN_STATUS_META[props.status] : null));

const toneClass = computed(() => {
  switch (props.status) {
    case 'Running':
      return 'run-badge--running';
    case 'Succeeded':
      return 'run-badge--succeeded';
    case 'PartiallyFailed':
      return 'run-badge--partial';
    case 'Failed':
      return 'run-badge--failed';
    case 'Queued':
    case 'Cancelled':
    default:
      return 'run-badge--neutral';
  }
});
</script>

<template>
  <span v-if="meta" class="run-badge" :class="[toneClass, `run-badge--${size}`]">
    <span
      class="run-badge__dot"
      :class="{ 'run-badge__dot--pulse': status === 'Running' }"
      aria-hidden="true"
    />
    <span>{{ meta.label }}</span>
  </span>
  <span v-else class="muted-text">—</span>
</template>

<style scoped>
.run-badge {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  border-radius: 999px;
  font-weight: 600;
  line-height: 1;
  white-space: nowrap;
}

.run-badge--small {
  padding: 4px 9px;
  font-size: 11px;
}

.run-badge--medium {
  padding: 5px 11px;
  font-size: 12px;
}

.run-badge__dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background-color: currentColor;
  flex-shrink: 0;
}

.run-badge__dot--pulse {
  animation: run-dot-pulse 1.6s ease-in-out infinite;
}

@keyframes run-dot-pulse {
  0%,
  100% {
    opacity: 1;
    transform: scale(1);
  }
  50% {
    opacity: 0.35;
    transform: scale(0.8);
  }
}

.run-badge--running {
  color: var(--status-info-fg);
  background-color: var(--status-info-bg);
}

.run-badge--succeeded {
  color: var(--status-success-fg);
  background-color: var(--status-success-bg);
}

.run-badge--partial {
  color: var(--status-warning-fg);
  background-color: var(--status-warning-bg);
}

.run-badge--failed {
  color: var(--status-error-fg);
  background-color: var(--status-error-bg);
}

.run-badge--neutral {
  color: var(--status-neutral-fg);
  background-color: var(--status-neutral-bg);
}
</style>
