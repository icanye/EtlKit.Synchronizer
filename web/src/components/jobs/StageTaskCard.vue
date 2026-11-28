<script setup lang="ts">
import { computed } from 'vue';
import { NButton, NSpace, NSwitch, NTag, NTooltip } from 'naive-ui';
import { ArrowDown, ArrowRight, ArrowUp, Copy, Eye, FileCode2, Settings2, Trash2 } from 'lucide-vue-next';
import type { DataSourceResponse, UpsertSyncTableTaskRequest } from '@/api/types';
import { DEFAULT_BATCH_SIZE } from '@/constants/syncPolicies';
import EngineBadge from '@/components/common/EngineBadge.vue';
import SyncModeBadge from '@/components/common/SyncModeBadge.vue';

/**
 * 分阶段编排泳道内的单表任务卡片：
 * 以单行紧凑卡片展示源/目标库引擎与表名、同步模式、批次与水位线信息，
 * 并提供跨阶段上下调整、DDL 预览、抽屉配置、复制与删除操作。
 */
const props = defineProps<{
  /** 单表任务配置 */
  task: UpsertSyncTableTaskRequest;
  /** 所在阶段序号（从 1 开始） */
  stageNumber: number;
  /** 源数据源摘要（用于渲染引擎徽章） */
  sourceDs?: DataSourceResponse;
  /** 目标数据源摘要（用于渲染引擎徽章） */
  targetDs?: DataSourceResponse;
  /** 只读角色模式（禁用启停并隐藏阶段调整/复制/删除） */
  readonly?: boolean;
}>();

const emit = defineEmits<{
  edit: [];
  'preview-ddl': [];
  clone: [];
  delete: [];
  'toggle-enabled': [value: boolean];
  'move-stage': [delta: -1 | 1];
}>();

const sourceLabel = computed(() => {
  const schema = props.task.sourceSchema?.trim();
  const table = props.task.sourceTable?.trim() || '未选择源表';
  return schema ? `${schema}.${table}` : table;
});

const targetLabel = computed(() => {
  const schema = props.task.targetSchema?.trim();
  const table = props.task.targetTable?.trim() || '未指定目标表';
  return schema ? `${schema}.${table}` : table;
});

const canPreviewDdl = computed(
  () =>
    Boolean(
      props.task.sourceDataSourceId &&
        props.task.sourceTable?.trim() &&
        props.task.targetDataSourceId &&
        props.task.targetTable?.trim(),
    ),
);
</script>

<template>
  <div class="task-card" :class="{ 'task-card--disabled': task.isEnabled === false }">
    <!-- 左：源表 → 目标表流向 -->
    <div class="task-card__flow">
      <div class="task-card__endpoint">
        <EngineBadge :engine="sourceDs?.engine" size="small" compact />
        <span class="mono task-card__table" :title="`${sourceDs?.name ?? '未知数据源'} · ${sourceLabel}`">
          {{ sourceLabel }}
        </span>
      </div>
      <ArrowRight :size="14" class="task-card__arrow" />
      <div class="task-card__endpoint">
        <EngineBadge :engine="targetDs?.engine" size="small" compact />
        <span class="mono task-card__table" :title="`${targetDs?.name ?? '未知数据源'} · ${targetLabel}`">
          {{ targetLabel }}
        </span>
      </div>
    </div>

    <!-- 中：模式、批次、水位线与过滤状态标签 -->
    <div class="task-card__meta">
      <SyncModeBadge :mode="task.syncMode ?? 'FullOverwrite'" size="small" />
      <span class="task-card__pill mono tabular-nums">
        Batch {{ task.batchSize ?? DEFAULT_BATCH_SIZE }}
      </span>
      <NTag v-if="task.watermarkColumn" size="tiny" :bordered="false" type="default" class="mono">
        水位线: {{ task.watermarkColumn }}
      </NTag>
      <NTag
        v-if="task.logicalKeyColumns && task.logicalKeyColumns.length > 0"
        size="tiny"
        :bordered="false"
        type="warning"
      >
        逻辑键 ×{{ task.logicalKeyColumns.length }}
      </NTag>
      <NTag v-if="task.parameterizedFilterSql?.trim()" size="tiny" :bordered="false" type="info">
        含过滤条件
      </NTag>
      <NTag v-if="task.resetWatermark" size="tiny" :bordered="false" type="error">
        将重置水位线
      </NTag>
    </div>

    <!-- 右：启停开关、阶段调整与操作 -->
    <div class="task-card__actions">
      <NSpace :size="6" align="center" :wrap="false">
        <NSwitch
          size="small"
          :value="task.isEnabled !== false"
          :disabled="readonly"
          @update:value="(v) => emit('toggle-enabled', v)"
        />
        <NTooltip v-if="!readonly" trigger="hover">
          <template #trigger>
            <NButton
              size="tiny"
              quaternary
              :disabled="stageNumber <= 1"
              @click="emit('move-stage', -1)"
            >
              <template #icon><ArrowUp :size="13" /></template>
            </NButton>
          </template>
          移至 Stage {{ Math.max(1, stageNumber - 1) }}
        </NTooltip>
        <NTooltip v-if="!readonly" trigger="hover">
          <template #trigger>
            <NButton size="tiny" quaternary @click="emit('move-stage', 1)">
              <template #icon><ArrowDown :size="13" /></template>
            </NButton>
          </template>
          移至 Stage {{ stageNumber + 1 }}
        </NTooltip>
        <NButton size="tiny" secondary :disabled="!canPreviewDdl" @click="emit('preview-ddl')">
          <template #icon><FileCode2 :size="13" /></template>
          DDL 预览
        </NButton>
        <NButton size="tiny" secondary type="primary" @click="emit('edit')">
          <template #icon>
            <Eye v-if="readonly" :size="13" />
            <Settings2 v-else :size="13" />
          </template>
          {{ readonly ? '查看' : '配置' }}
        </NButton>
        <NTooltip v-if="!readonly" trigger="hover">
          <template #trigger>
            <NButton size="tiny" quaternary @click="emit('clone')">
              <template #icon><Copy :size="13" /></template>
            </NButton>
          </template>
          复制任务
        </NTooltip>
        <NButton v-if="!readonly" size="tiny" quaternary type="error" @click="emit('delete')">
          <template #icon><Trash2 :size="13" /></template>
        </NButton>
      </NSpace>
    </div>
  </div>
</template>

<style scoped>
.task-card {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 10px 12px;
  background-color: var(--bg-surface);
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  transition: border-color 0.15s ease, background-color 0.15s ease;
  flex-wrap: wrap;
}

.task-card:hover {
  border-color: var(--border-strong);
  background-color: var(--bg-surface-muted);
}

.task-card--disabled {
  opacity: 0.6;
}

.task-card__flow {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1 1 280px;
}

.task-card__endpoint {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}

.task-card__table {
  font-size: 12.5px;
  font-weight: 600;
  color: var(--text-primary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 200px;
}

.task-card__arrow {
  color: var(--text-muted);
  flex-shrink: 0;
}

.task-card__meta {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}

.task-card__pill {
  font-size: 11px;
  padding: 2px 7px;
  border-radius: var(--radius-sm);
  background-color: var(--bg-table-header);
  color: var(--text-secondary);
  white-space: nowrap;
}

.task-card__actions {
  white-space: nowrap;
  margin-left: auto;
}
</style>
