<script setup lang="ts">
import { computed } from 'vue';
import type { DbEngine } from '@/api/types';
import { ENGINE_META } from '@/constants/engines';

/**
 * 五库统一引擎徽章：
 * 严格遵循 docs/frontend-design.md §3.2 的五库语义配色（SQL Server / MySQL / Apache Doris / Oracle / PostgreSQL）。
 */
const props = withDefaults(
  defineProps<{
    /** 数据库引擎枚举值 */
    engine?: DbEngine | null;
    /** 尺寸档位 */
    size?: 'small' | 'medium';
    /** 是否展示紧凑短名（如 Doris 而非 Apache Doris） */
    compact?: boolean;
  }>(),
  {
    engine: null,
    size: 'small',
    compact: false,
  },
);

const meta = computed(() => (props.engine ? ENGINE_META[props.engine] : null));
</script>

<template>
  <span
    v-if="meta"
    class="engine-badge"
    :class="`engine-badge--${size}`"
    :style="{
      color: meta.fgVar,
      backgroundColor: meta.bgVar,
      borderColor: meta.borderVar,
    }"
  >
    {{ compact ? meta.shortName : meta.displayName }}
  </span>
  <span v-else class="engine-badge engine-badge--unknown">—</span>
</template>

<style scoped>
.engine-badge {
  display: inline-flex;
  align-items: center;
  border: 1px solid transparent;
  border-radius: 999px;
  font-weight: 600;
  line-height: 1;
  white-space: nowrap;
}

.engine-badge--small {
  padding: 3px 8px;
  font-size: 11px;
}

.engine-badge--medium {
  padding: 5px 10px;
  font-size: 12px;
}

.engine-badge--unknown {
  color: var(--text-muted);
  background-color: var(--status-neutral-bg);
  padding: 3px 8px;
  font-size: 11px;
}
</style>
