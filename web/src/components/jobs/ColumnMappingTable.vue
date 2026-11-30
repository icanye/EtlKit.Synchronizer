<script setup lang="ts">
import { computed } from 'vue';
import { NButton, NCheckbox, NInput, NSelect, NSpace, NTag } from 'naive-ui';
import type { CanonicalDataType, ColumnMapping, ColumnSchema } from '@/api/types';
import { CANONICAL_DATA_TYPES } from '@/constants/syncPolicies';

/**
 * 单表字段映射编辑表：
 * 完整编辑 ColumnMapping（isIncluded / sourceColumn / targetColumn / targetTypeOverride / defaultValueWhenNull），
 * 并回显源列 PK 序号、自增及 Oracle GENERATED ALWAYS 标记。
 */
const props = withDefaults(
  defineProps<{
    modelValue: ColumnMapping[];
    sourceColumns?: ColumnSchema[];
    targetColumns?: ColumnSchema[];
    disabled?: boolean;
    /** 无映射列时的空态提示文案（便于区分数据表与自定义 SQL 模式） */
    emptyText?: string;
  }>(),
  {
    sourceColumns: () => [],
    targetColumns: () => [],
    disabled: false,
    emptyText: '请先选择源表以自动加载字段映射；若留空则同步全部源列。',
  },
);

const emit = defineEmits<{ 'update:modelValue': [value: ColumnMapping[]] }>();
const typeOverrideOptions = CANONICAL_DATA_TYPES.map((t) => ({ label: t, value: t }));

/** 源列大小写不敏感索引（兼容 Oracle 大写与 PG/MySQL 小写列名） */
const sourceColMap = computed(() => {
  const map = new Map<string, ColumnSchema>();
  for (const col of props.sourceColumns) {
    if (col.name) map.set(col.name.toLowerCase(), col);
  }
  return map;
});

const includedCount = computed(() => props.modelValue.filter((m) => m.isIncluded !== false).length);
const lookupSourceCol = (name?: string) => (name ? sourceColMap.value.get(name.toLowerCase()) : undefined);

function updateRow(index: number, patch: Partial<ColumnMapping>) {
  emit(
    'update:modelValue',
    props.modelValue.map((item, i) => (i === index ? { ...item, ...patch } : item)),
  );
}

function handleSelectAll() {
  emit('update:modelValue', props.modelValue.map((item) => ({ ...item, isIncluded: true })));
}

function handleLowercaseTargets() {
  emit(
    'update:modelValue',
    props.modelValue.map((item) => ({
      ...item,
      targetColumn: (item.targetColumn ?? item.sourceColumn ?? '').toLowerCase(),
    })),
  );
}

/** 按源列重置默认映射；若目标表已存在忽略大小写同名列则优先匹配目标列名 */
function handleResetDefault() {
  if (props.sourceColumns.length === 0) {
    emit(
      'update:modelValue',
      props.modelValue.map((m) => ({
        sourceColumn: m.sourceColumn ?? '',
        targetColumn: m.sourceColumn ?? '',
        isIncluded: true,
        targetTypeOverride: null,
        defaultValueWhenNull: null,
      })),
    );
    return;
  }
  const targetByLower = new Map<string, string>();
  for (const col of props.targetColumns) {
    if (col.name) targetByLower.set(col.name.toLowerCase(), col.name);
  }
  emit(
    'update:modelValue',
    props.sourceColumns.map((col) => {
      const src = col.name ?? '';
      return {
        sourceColumn: src,
        targetColumn: targetByLower.get(src.toLowerCase()) ?? src,
        isIncluded: true,
        targetTypeOverride: null,
        defaultValueWhenNull: null,
      };
    }),
  );
}

function formatSourceType(col?: ColumnSchema): string {
  if (!col) return '—';
  const native = col.nativeType ?? '';
  const canonical = col.canonicalType ?? '';
  return native && canonical ? `${native} (${canonical})` : native || canonical || '—';
}
</script>

<template>
  <div class="col-map">
    <div class="col-map__toolbar">
      <span class="muted-text tabular-nums">
        已纳入同步 <strong class="col-map__count">{{ includedCount }}</strong> / {{ modelValue.length }} 列
      </span>
      <NSpace :size="6">
        <NButton size="tiny" secondary :disabled="disabled || !modelValue.length" @click="handleSelectAll">全选</NButton>
        <NButton size="tiny" secondary :disabled="disabled || !modelValue.length" @click="handleLowercaseTargets">目标列转小写</NButton>
        <NButton size="tiny" secondary :disabled="disabled || (!modelValue.length && !sourceColumns.length)" @click="handleResetDefault">重置默认</NButton>
      </NSpace>
    </div>

    <div v-if="modelValue.length === 0" class="col-map__empty muted-text">
      {{ emptyText }}
    </div>

    <div v-else class="col-map__scroll">
      <table class="col-map__table">
        <thead>
          <tr>
            <th class="col-map__check">同步</th>
            <th>源列</th>
            <th>源类型</th>
            <th>目标列</th>
            <th style="width: 134px">类型覆盖</th>
            <th style="width: 108px">空值默认</th>
          </tr>
        </thead>
        <tbody>
          <tr
            v-for="(row, idx) in modelValue"
            :key="`${row.sourceColumn ?? idx}-${idx}`"
            :class="{ 'col-map__row--excluded': row.isIncluded === false }"
          >
            <td class="col-map__check">
              <NCheckbox :checked="row.isIncluded !== false" :disabled="disabled" @update:checked="(v) => updateRow(idx, { isIncluded: v })" />
            </td>
            <td>
              <div class="col-map__src-cell">
                <span class="mono col-map__col-name">{{ row.sourceColumn || '—' }}</span>
                <template v-if="lookupSourceCol(row.sourceColumn)">
                  <NTag v-if="lookupSourceCol(row.sourceColumn)?.isPrimaryKey" size="tiny" type="info" :bordered="false">
                    PK{{ lookupSourceCol(row.sourceColumn)?.primaryKeyOrdinal ? ` #${lookupSourceCol(row.sourceColumn)?.primaryKeyOrdinal}` : '' }}
                  </NTag>
                  <NTag v-if="lookupSourceCol(row.sourceColumn)?.isAutoIncrement" size="tiny" type="success" :bordered="false">AutoInc</NTag>
                  <NTag v-if="lookupSourceCol(row.sourceColumn)?.isIdentityAlways" size="tiny" type="warning" :bordered="false">ALWAYS</NTag>
                </template>
              </div>
            </td>
            <td class="mono col-map__type-cell" :title="formatSourceType(lookupSourceCol(row.sourceColumn))">
              {{ formatSourceType(lookupSourceCol(row.sourceColumn)) }}
            </td>
            <td>
              <NInput
                size="tiny"
                class="mono"
                :value="row.targetColumn ?? ''"
                :status="row.isIncluded !== false && !row.targetColumn?.trim() ? 'error' : undefined"
                :disabled="disabled || row.isIncluded === false"
                placeholder="目标列名"
                @update:value="(v) => updateRow(idx, { targetColumn: v })"
              />
            </td>
            <td>
              <NSelect size="tiny" clearable placeholder="自动映射" :value="row.targetTypeOverride ?? null" :options="typeOverrideOptions" :disabled="disabled || row.isIncluded === false" @update:value="(v: CanonicalDataType | null) => updateRow(idx, { targetTypeOverride: v })" />
            </td>
            <td>
              <NInput size="tiny" class="mono" :value="row.defaultValueWhenNull ?? ''" :disabled="disabled || row.isIncluded === false" placeholder="留空" @update:value="(v) => updateRow(idx, { defaultValueWhenNull: v || null })" />
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </div>
</template>

<style scoped>
.col-map { display: flex; flex-direction: column; gap: 8px; }
.col-map__toolbar { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.col-map__count { color: var(--text-primary); }
.col-map__empty { padding: 16px 12px; text-align: center; border: 1px dashed var(--border-color); border-radius: var(--radius-md); background-color: var(--bg-surface-muted); }
.col-map__scroll { border: 1px solid var(--border-color); border-radius: var(--radius-md); overflow: auto; max-height: 290px; }
.col-map__table { width: 100%; border-collapse: collapse; font-size: 12px; }
.col-map__table thead th {
  position: sticky; top: 0; z-index: 1; background-color: var(--bg-table-header); color: var(--text-secondary);
  font-weight: 600; text-align: left; padding: 6px 8px; border-bottom: 1px solid var(--border-color); white-space: nowrap;
}
.col-map__table tbody td { padding: 5px 8px; border-bottom: 1px solid var(--border-color); vertical-align: middle; }
.col-map__table tbody tr:last-child td { border-bottom: none; }
.col-map__row--excluded { opacity: 0.5; }
.col-map__check { width: 44px; text-align: center !important; }
.col-map__src-cell { display: flex; align-items: center; gap: 4px; flex-wrap: wrap; }
.col-map__col-name { font-weight: 500; color: var(--text-primary); }
.col-map__type-cell { color: var(--text-secondary); font-size: 11px; max-width: 140px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
</style>
