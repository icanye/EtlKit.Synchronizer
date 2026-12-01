<script setup lang="ts">
import { computed } from 'vue';
import { NButton, NTag } from 'naive-ui';
import { ArrowRight, ExternalLink } from 'lucide-vue-next';
import type { JobTaskSummaryResponse } from '@/api/types';
import EngineBadge from '@/components/common/EngineBadge.vue';
import SyncModeBadge from '@/components/common/SyncModeBadge.vue';

/**
 * 同步作业列表（/jobs）展开行明细面板：
 * 按执行阶段升序呈现该作业内的全部子任务（Job 标题、描述、源/目标流向、同步模式、批次与水位线），
 * 并支持一键跳转至 /jobs/{jobId}/edit?taskId={taskId} 精准定位对应任务卡片。
 */
const props = defineProps<{
  jobId: string;
  tasks: readonly JobTaskSummaryResponse[];
  canEdit: boolean;
}>();

const emit = defineEmits<{
  'locate-task': [taskId: string];
}>();

const orderedTasks = computed(() =>
  [...props.tasks].sort(
    (a, b) => (a.executionStage ?? 1) - (b.executionStage ?? 1),
  ),
);

function formatSourceText(task: JobTaskSummaryResponse): string {
  if (task.sourceKind === 'CustomSql') {
    return task.sourceTable?.trim() || `[SQL] ${task.targetTable ?? ''}`;
  }
  if (task.sourceKind === 'HttpApi') {
    return task.sourceTable?.trim() || `[API] ${task.targetTable ?? ''}`;
  }
  const schema = task.sourceSchema?.trim();
  const table = task.sourceTable?.trim() || '—';
  return schema ? `${schema}.${table}` : table;
}

function formatTargetText(task: JobTaskSummaryResponse): string {
  const schema = task.targetSchema?.trim();
  const table = task.targetTable?.trim() || '—';
  return schema ? `${schema}.${table}` : table;
}
</script>

<template>
  <div class="expand-panel">
    <div v-if="orderedTasks.length === 0" class="expand-panel__empty muted-text">
      该作业暂无同步子任务。
    </div>
    <div v-else class="expand-list">
      <div
        v-for="(task, idx) in orderedTasks"
        :key="task.id ?? idx"
        class="expand-row"
        :class="{ 'expand-row--disabled': task.isEnabled === false }"
      >
        <div class="expand-row__identity">
          <NTag size="tiny" type="info" :bordered="false" class="mono">
            Stage {{ task.executionStage ?? 1 }}
          </NTag>
          <span class="expand-row__title" :title="task.title || `State ${idx + 1}`">
            {{ task.title?.trim() || `State ${idx + 1}` }}
          </span>
          <NTag v-if="task.sourceKind === 'CustomSql'" size="tiny" :bordered="false" class="mono">SQL</NTag>
          <NTag v-else-if="task.sourceKind === 'HttpApi'" size="tiny" :bordered="false" class="mono">API</NTag>
          <span
            v-if="task.description?.trim()"
            class="expand-row__desc muted-text"
            :title="task.description"
          >
            {{ task.description }}
          </span>
        </div>

        <div class="expand-row__flow">
          <span class="expand-row__ep">
            <EngineBadge :engine="task.sourceEngine ?? null" size="small" compact />
            <span class="mono expand-row__table" :title="`${task.sourceDataSourceName ?? ''} · ${formatSourceText(task)}`">
              {{ formatSourceText(task) }}
            </span>
          </span>
          <ArrowRight :size="13" class="expand-row__arrow" />
          <span class="expand-row__ep">
            <EngineBadge :engine="task.targetEngine ?? null" size="small" compact />
            <span class="mono expand-row__table" :title="`${task.targetDataSourceName ?? ''} · ${formatTargetText(task)}`">
              {{ formatTargetText(task) }}
            </span>
          </span>
        </div>

        <div class="expand-row__meta">
          <SyncModeBadge :mode="task.syncMode ?? 'FullOverwrite'" size="small" />
          <span class="expand-row__pill mono tabular-nums">Batch {{ task.batchSize ?? 2000 }}</span>
          <NTag v-if="task.watermarkColumn" size="tiny" :bordered="false" class="mono">
            水位线: {{ task.watermarkColumn }}
          </NTag>
          <NTag v-if="task.isEnabled === false" size="tiny" :bordered="false" type="warning">
            已停用
          </NTag>
          <NButton
            v-if="task.id"
            size="tiny"
            quaternary
            type="primary"
            @click="emit('locate-task', task.id)"
          >
            <template #icon><ExternalLink :size="12" /></template>
            {{ canEdit ? '定位编辑' : '查看' }}
          </NButton>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.expand-panel {
  padding: 6px 10px 6px 28px;
  background: var(--bg-surface-muted);
  border-radius: var(--radius-sm);
}
.expand-panel__empty {
  padding: 8px 4px;
  font-size: 12px;
}
.expand-list {
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.expand-row {
  display: grid;
  grid-template-columns: minmax(180px, 1.15fr) minmax(240px, 1.35fr) auto;
  align-items: center;
  gap: 12px;
  padding: 7px 10px;
  background: var(--bg-surface);
  border: 1px solid var(--border-color);
  border-radius: var(--radius-sm);
  font-size: 12px;
}
.expand-row--disabled {
  opacity: 0.6;
}
.expand-row__identity {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.expand-row__title {
  font-weight: 600;
  color: var(--text-primary);
  white-space: nowrap;
}
.expand-row__desc {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 11px;
}
.expand-row__flow {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.expand-row__ep {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-width: 0;
}
.expand-row__table {
  font-size: 12px;
  color: var(--text-primary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 170px;
}
.expand-row__arrow {
  color: var(--text-muted);
  flex-shrink: 0;
}
.expand-row__meta {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 6px;
  flex-wrap: nowrap;
}
.expand-row__pill {
  padding: 1px 6px;
  border-radius: var(--radius-sm);
  background: var(--bg-surface-muted);
  color: var(--text-secondary);
  font-size: 11px;
}
</style>
