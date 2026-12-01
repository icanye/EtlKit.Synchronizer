<script setup lang="ts">
import { computed } from 'vue';
import { NButton, NSpace, NSwitch, NTag, NTooltip } from 'naive-ui';
import { ArrowDown, ArrowRight, ArrowUp, Copy, Eye, FileCode2, Settings2, Trash2 } from 'lucide-vue-next';
import type { DataSourceResponse, DbEngine, UpsertSyncTableTaskRequest } from '@/api/types';
import { DEFAULT_BATCH_SIZE, validateCustomQuerySql } from '@/constants/syncPolicies';
import EngineBadge from '@/components/common/EngineBadge.vue';
import SyncModeBadge from '@/components/common/SyncModeBadge.vue';

/**
 * 分阶段编排泳道内的单表任务卡片（独立 Header + 流向 Body 两段式结构）：
 * - 独立 Header：醒目展示 Job 标题（Title，默认 State N）、任务描述（Description）、源类型与操作栏；
 * - 流向 Body：展示源/目标引擎与表名（或 SQL/API 端点）、同步模式、批次大小与水位线参数。
 */
const props = defineProps<{
  /** 单表任务配置 */
  task: UpsertSyncTableTaskRequest;
  /** 所在阶段序号（从 1 开始） */
  stageNumber: number;
  /** 任务在当前作业中的 1-based 序号（用于标题为空时的默认展示 State N） */
  taskOrder?: number;
  /** 是否处于定位闪烁高亮态（由顶部概览栏或 /jobs 展开行跳转触发） */
  highlighted?: boolean;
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
const isHttpApi = computed(() => props.task.sourceKind === 'HttpApi');

const displayTitle = computed(() => {
  const trimmed = props.task.title?.trim();
  if (trimmed) return trimmed;
  return `State ${props.taskOrder ?? props.stageNumber}`;
});

const displayDescription = computed(() => props.task.description?.trim() ?? '');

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
  if (isHttpApi.value) {
    const endpoint = props.task.sourceApiConfig?.endpointPath?.trim();
    if (endpoint) return endpoint;
    return props.task.sourceTable?.trim() || '[API] 接口数据源';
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
  if (isCustomSql.value) {
    return Boolean(props.task.sourceQuerySql?.trim() && !validateCustomQuerySql(props.task.sourceQuerySql));
  }
  if (isHttpApi.value) {
    return Boolean(props.task.sourceApiConfig?.endpointPath?.trim());
  }
  return Boolean(props.task.sourceTable?.trim());
});
</script>

<template>
  <div
    class="task-card"
    :class="{
      'task-card--disabled': task.isEnabled === false,
      'task-card--highlighted': highlighted,
    }"
  >
    <!-- 独立 Header：醒目承载 Job 标题、描述、源类型标签及卡片操作区 -->
    <div class="task-card__header">
      <div class="task-card__heading">
        <span class="task-card__title">{{ displayTitle }}</span>
        <NTag v-if="isCustomSql" size="tiny" :bordered="false" class="task-card__kind-tag mono">SQL</NTag>
        <NTag v-else-if="isHttpApi" size="tiny" :bordered="false" type="info" class="task-card__kind-tag mono">HTTP API</NTag>
        <span
          v-if="displayDescription"
          class="task-card__desc muted-text"
          :title="displayDescription"
        >
          {{ displayDescription }}
        </span>
      </div>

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
            移至上一阶段 (Stage {{ Math.max(1, stageNumber - 1) }})
          </NTooltip>
          <NTooltip v-if="!readonly" trigger="hover">
            <template #trigger>
              <NButton size="tiny" quaternary @click="emit('move-stage', 1)">
                <template #icon><ArrowDown :size="13" /></template>
              </NButton>
            </template>
            移至下一阶段 (Stage {{ stageNumber + 1 }})
          </NTooltip>
          <NButton
            v-if="allowPreviewDdlButton"
            size="tiny"
            secondary
            :disabled="!canPreviewDdl"
            @click="emit('preview-ddl')"
          >
            <template #icon><FileCode2 :size="13" /></template>
            DDL 预览
          </NButton>
          <NButton size="tiny" type="primary" secondary @click="emit('edit')">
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
            复制此表任务（不继承水位线）
          </NTooltip>
          <NButton v-if="!readonly" size="tiny" quaternary type="error" @click="emit('delete')">
            <template #icon><Trash2 :size="13" /></template>
          </NButton>
        </NSpace>
      </div>
    </div>

    <!-- 独立 Body：源端 → 目标端数据流向 + 同步策略参数标签 -->
    <div class="task-card__body">
      <div class="task-card__flow">
        <div class="task-card__endpoint">
          <EngineBadge :engine="resolvedSourceEngine" size="small" compact />
          <NTooltip v-if="isCustomSql" trigger="hover" :style="{ maxWidth: '420px' }">
            <template #trigger>
              <span class="mono task-card__table" :title="`${resolvedSourceName} · ${sourceLabel}`">
                {{ sourceLabel }}
              </span>
            </template>
            <pre class="task-card__sql-preview mono">{{ sqlPreviewText }}</pre>
          </NTooltip>
          <span v-else class="mono task-card__table" :title="`${resolvedSourceName} · ${sourceLabel}`">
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
    </div>
  </div>
</template>

<style scoped>
.task-card {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  background: var(--bg-surface);
  overflow: hidden;
  transition: border-color 0.2s ease, box-shadow 0.2s ease;
}

.task-card:hover {
  border-color: var(--border-strong);
}

.task-card--disabled {
  opacity: 0.6;
}

.task-card--highlighted {
  border-color: var(--color-primary);
  box-shadow: 0 0 0 2px var(--color-primary-soft);
}

.task-card__header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 7px 12px;
  background: var(--bg-surface-muted);
  border-bottom: 1px solid var(--border-color);
}

.task-card__heading {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1 1 auto;
}

.task-card__title {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
  white-space: nowrap;
}

.task-card__kind-tag {
  flex-shrink: 0;
}

.task-card__desc {
  font-size: 12px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.task-card__body {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 10px 12px;
  flex-wrap: wrap;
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
  font-size: 12px;
  font-weight: 500;
  color: var(--text-primary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 240px;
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
  padding: 1px 6px;
  border-radius: var(--radius-sm);
  background: var(--bg-surface-muted);
  color: var(--text-secondary);
  font-size: 11px;
}

.task-card__actions {
  flex-shrink: 0;
}

.task-card__sql-preview {
  margin: 0;
  white-space: pre-wrap;
  word-break: break-all;
  font-size: 11px;
  max-height: 220px;
  overflow: auto;
}
</style>
