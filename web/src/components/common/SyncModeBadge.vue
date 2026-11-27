<script setup lang="ts">
import { computed } from 'vue';
import { NTag } from 'naive-ui';
import type { SyncMode } from '@/api/types';
import { SYNC_MODE_META } from '@/constants/syncPolicies';

/**
 * 同步模式统一中文标签：
 * 全站强制统一为“全量覆盖 / 增量追加 / 增量合并”，杜绝中英混杂。
 */
const props = withDefaults(
  defineProps<{
    /** 同步模式枚举值 */
    mode?: SyncMode | null;
    /** 标签尺寸 */
    size?: 'small' | 'medium';
  }>(),
  {
    mode: null,
    size: 'small',
  },
);

const meta = computed(() => (props.mode ? SYNC_MODE_META[props.mode] : null));
</script>

<template>
  <NTag v-if="meta" :type="meta.tagType" :size="size" :bordered="false" round>
    {{ meta.label }}
  </NTag>
  <span v-else class="muted-text">—</span>
</template>
