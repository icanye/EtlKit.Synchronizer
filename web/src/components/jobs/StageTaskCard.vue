<script setup lang="ts">
import { computed } from 'vue';
import { NButton, NSpace, NSwitch, NTag, NTooltip } from 'naive-ui';
import { ArrowDown, ArrowRight, ArrowUp, Copy, Eye, FileCode2, Settings2, Trash2 } from 'lucide-vue-next';
import type { DataSourceResponse, DbEngine, UpsertSyncTableTaskRequest } from '@/api/types';
import { DEFAULT_BATCH_SIZE, validateCustomQuerySql } from '@/constants/syncPolicies';
import EngineBadge from '@/components/common/EngineBadge.vue';
import SyncModeBadge from '@/components/common/SyncModeBadge.vue';

/**
 * 分阶段编排泳道内的单表任务卡片：
 * 以单行紧凑卡片展示源/目标库引擎与表名、同步模式、批次与水位线信息，
 * 支持优先回退至作业详情内联只读快照（sourceEngine/sourceName），彻底解耦 Viewer 对 dataSourceStore 的依赖。
 */
const props = defineProps<{
  /** 单表任务配置 */
  task: UpsertSyncTableTaskRequest;
  /** 所在阶段序号（从 1 开始） */
  stageNumber: number;
  /** 源数据源摘要（编辑态优先使用） */
  sourceDs?: DataSourceResponse;
  /** 目标数据源摘要（编辑态优先使用） */
  targetDs?: DataSourceResponse;
  /** 源数据源内联快照名称（Viewer / 非 Owner 零 /api/datasources 请求回退） */
  sourceName?: string | null;
  /** 源数据源内联快照引擎 */
  sourceEngine?: DbEngine | null;
  /** 目标数据源内联快照名称 */
  targetName?: string | null;
  /** 目标数据源内联快照引擎 */
  targetEngine?: DbEngine | null;
  /** 只读模式（禁用启停并隐藏阶段调整/复制/删除） */
  readonly?: boolean;
  /** 是否展示 DDL 预览按钮（仅具备编辑权角色可见，避免无数据源权限触发 403） */
  showPreviewDdl?: boolean;
}>();

const emit = defineEmits<{
  edit: [];
  'preview-ddl': [];
  clone: [];
  delete: [];
  'toggle-enabled': [value: boolean];
  'move-stage': [delta: -1 | 1];
}>();

const resolvedSourceEngine = computed(() => props.sourceDs?.engine ?? props.sourceEngine ?? null);
const resolvedSourceName = computed(() => props.sourceDs?.name ?? props.sourceName ?? '数据源');
const resolvedTargetEngine = computed(() => props.targetDs?.engine ?? props.targetEngine ?? null);
const resolvedTargetName = computed(() => props.targetDs?.name ?? props.targetName ?? '数据源');
const allowPreviewDdlButton = computed(() =>
  props.showPreviewDdl !== undefined ? props.showPreviewDdl : !props.readonly,
);

const isCustomSql = computed(() => props.task.sourceKind === 'CustomSql');

const sqlPreviewText = computed(() => {
  const raw = props.task.sourceQuerySql?.trim() ?? '';
  if (!raw) return '未填写自定义 SQL';
  return raw.length > 300 ? `${raw.slice(0, 300)}...` : raw;
});

const sourceLabel = computed(() => {
  if (isCustomSql.value) {
    const alias = props.task.sourceTable?.trim();
    if (alias) return alias;
    const target = props.task.targetTable?.trim();
    return target ? `[SQL] ${target}` : '[SQL] 自定义查询';
  }
  const schema = props.task.sourceSchema?.trim();
  const table = props.task.sourceTable?.trim() || '未选择源表';
  return schema ? `${schema}.${table}` : table;
});

const targetLabel = computed(() => {
  const schema = props.task.targetSchema?.trim();
  const table = props.task.targetTable?.trim() || '未指定目标表';
  return schema ? `${schema}.${table}` : table;
});

const canPreviewDdl = computed(() => {
  if (!props.task.sourceDataSourceId || !props.task.targetDataSourceId || !props.task.targetTable?.trim()) {
    return false;
  }
  return isCustomSql.value
    ? Boolean(props.task.sourceQuerySql?.trim() && !validateCustomQuerySql(props.task.sourceQuerySql))
    : Boolean(props.task.sourceTable?.trim());
});
</script>

<template>
  <div class="task-card" :class="{ 'task-card--disabled': task.isEnabled === false }">
    <!-- 左：任务标题 + 源表 → 目标表流向 -->
    <div class="task-card__flow">
      <NTooltip v-if="task.title?.trim() || task.description?.trim()" trigger="hover">
        <template #trigger>
          <NTag size="tiny" :bordered="false" type="primary" class="task-card__title-tag">
            {{ task.title?.trim() || `Stage ${stageNumber}` }}
          </NTag>
        </template>
        <div>
          <div style="font-weight: 600">{{ task.title?.trim() || `Stage ${stageNumber}` }}</div>
          <div v-if="task.description?.trim()" style="margin-top: 2px; opacity: 0.9">{{ task.description }}</div>
        </div>
      </NTooltip>
      <div class="task-card__endpoint">
        <EngineBadge :engine="resolvedSourceEngine" size="small" compact />
        <NTooltip v-if="isCustomSql" trigger="hover" :style="{ maxWidth: '420px' }">
          <template #trigger>
            <NTag size="tiny" :bordered="false" class="task-card__sql-tag mono">SQL</NTag>
          </template>
          <pre class="task-card__sql-preview mono">{{ sqlPreviewText }}</pre>
        </NTooltip>
        <span class="mono task-card__table" :title="`${resolvedSourceName} · ${sourceLabel}`">
          {{ sourceLabel }}
        </span>
      </div>
      <ArrowRight :size="14" class="task-card__arrow" />
      <div class="task-card__endpoint">
        <EngineBadge :engine="resolvedTargetEngine" size="small" compact />
        <span class="mono task-card__table" :title="`${resolvedTargetName} · ${targetLabel}`">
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
        <NButton v-if="allowPreviewDdlButton" size="tiny" secondary :disabled="!canPreviewDdl" @click="emit('preview-ddl')">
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

.task-card__sql-tag {
  flex-shrink: 0;
  font-weight: 600;
  letter-spacing: 0.02em;
  color: var(--engine-mysql-fg);
  background-color: var(--engine-mysql-bg);
  border: 1px solid var(--engine-mysql-border);
  cursor: help;
}

.task-card__sql-preview {
  margin: 0;
  font-size: 11.5px;
  line-height: 1.5;
  white-space: pre-wrap;
  word-break: break-word;
}
</style>
