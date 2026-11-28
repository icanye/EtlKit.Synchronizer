<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { NAutoComplete, NButton, NInput, NTooltip } from 'naive-ui';
import { Copy, Plus, Trash2 } from 'lucide-vue-next';
import { useClipboard } from '@/composables/useClipboard';

interface EditableRow {
  uid: number;
  key: string;
  value: string;
}

interface RowValidationError {
  keyError: string | null;
  valueError: string | null;
  combined: string | null;
}

/**
 * 通用键值字典编辑表格：
 * 供环境 ${VAR} 字典、Doris beHostMap 及数据源 extraSafeParameters 复用。
 * 内部维护带稳定 uid 的行数组，防止直接修改 Record 键时导致输入框失焦或行顺序抖动。
 */
const props = withDefaults(
  defineProps<{
    modelValue: Record<string, string>;
    keyPlaceholder?: string;
    valuePlaceholder?: string;
    addButtonText?: string;
    emptyText?: string;
    /** 是否展示复制 ${KEY} 快捷芯片（环境配置页开启） */
    showVarCopyChip?: boolean;
    keyPattern?: RegExp;
    keyPatternMessage?: string;
    /** 键名自动补全候选列表（引擎参数白名单联想） */
    keySuggestions?: readonly string[];
    /** 自定义键校验器（拦截黑名单键/非法格式，返回中文错误或 null） */
    validateKey?: (key: string) => string | null;
    /** 自定义值校验器（返回中文错误或 null） */
    validateValue?: (value: string, key: string) => string | null;
    disabled?: boolean;
  }>(),
  {
    keyPlaceholder: '键名',
    valuePlaceholder: '值',
    addButtonText: '添加项',
    emptyText: '暂无配置项',
    showVarCopyChip: false,
    keyPattern: undefined,
    keyPatternMessage: '键名格式不符合要求',
    keySuggestions: undefined,
    validateKey: undefined,
    validateValue: undefined,
    disabled: false,
  },
);

const emit = defineEmits<{
  'update:modelValue': [value: Record<string, string>];
  'validation-change': [hasErrors: boolean];
}>();

const { copyText } = useClipboard();
let nextUid = 1;
const rows = ref<EditableRow[]>([]);
let internalSyncGuard = false;

const serializeRecord = (obj: Record<string, string>) =>
  JSON.stringify(Object.entries(obj).sort(([a], [b]) => a.localeCompare(b)));

function buildRecord(list: EditableRow[]): Record<string, string> {
  const result: Record<string, string> = {};
  for (const row of list) {
    const trimmedKey = row.key.trim();
    if (trimmedKey && !(trimmedKey in result)) {
      result[trimmedKey] = row.value;
    }
  }
  return result;
}

watch(
  () => props.modelValue,
  (val) => {
    const incoming = val ?? {};
    if (internalSyncGuard) {
      internalSyncGuard = false;
      return;
    }
    if (
      serializeRecord(buildRecord(rows.value)) === serializeRecord(incoming) &&
      rows.value.every((r) => r.key.trim().length > 0)
    ) {
      return;
    }
    rows.value = Object.entries(incoming).map(([key, value]) => ({
      uid: nextUid++,
      key,
      value,
    }));
  },
  { immediate: true, deep: true },
);

/**
 * 逐行计算实时校验错误（BUG-FE-02 修复）：
 * 将键校验与值校验完全解耦，避免传入 validateKey 时因 else if 短路导致 validateValue 永久失效；
 * 同时分别输出 keyError 与 valueError，以便键输入框与值输入框各自精确标红并阻断提交。
 */
const rowErrors = computed<Record<number, RowValidationError>>(() => {
  const counts = new Map<string, number>();
  for (const row of rows.value) {
    const k = row.key.trim().toLowerCase();
    if (k) counts.set(k, (counts.get(k) ?? 0) + 1);
  }

  const errors: Record<number, RowValidationError> = {};
  for (const row of rows.value) {
    const k = row.key.trim();
    let keyError: string | null = null;
    if (!k && row.value.trim()) {
      keyError = '键名不能为空';
    } else if (k && (counts.get(k.toLowerCase()) ?? 0) > 1) {
      keyError = `存在重复键名 "${k}"`;
    } else if (k && props.keyPattern && !props.keyPattern.test(k)) {
      keyError = props.keyPatternMessage;
    } else if (k && props.validateKey) {
      keyError = props.validateKey(k);
    }

    // 独立执行值校验：只要行内有键或值且配置了 validateValue，始终校验值合法性（防分号/控制字符注入）。
    const valueError =
      props.validateValue && (k.length > 0 || row.value.length > 0)
        ? props.validateValue(row.value, k)
        : null;

    const combined = [keyError, valueError].filter(Boolean).join('；') || null;
    errors[row.uid] = { keyError, valueError, combined };
  }
  return errors;
});

const hasErrors = computed(() => Object.values(rowErrors.value).some((e) => Boolean(e.combined)));
watch(hasErrors, (val) => emit('validation-change', val), { immediate: true });

function emitCurrent() {
  internalSyncGuard = true;
  emit('update:modelValue', buildRecord(rows.value));
}

function updateRow(row: EditableRow, patch: Partial<Pick<EditableRow, 'key' | 'value'>>) {
  Object.assign(row, patch);
  emitCurrent();
}

function addRow() {
  rows.value.push({ uid: nextUid++, key: '', value: '' });
}

function removeRow(uid: number) {
  rows.value = rows.value.filter((row) => row.uid !== uid);
  emitCurrent();
}

function filterSuggestions(input: string) {
  if (!props.keySuggestions?.length) return [];
  const keyword = input.trim().toLowerCase();
  return props.keySuggestions
    .filter((item) => !keyword || item.toLowerCase().includes(keyword))
    .map((item) => ({ label: item, value: item }));
}

async function copyVarSyntax(key: string) {
  const trimmed = key.trim();
  if (trimmed) await copyText(`\${${trimmed}}`, `已复制 \${${trimmed}}`);
}

defineExpose({ hasErrors, addRow });
</script>

<template>
  <div class="kv-table">
    <div v-if="rows.length === 0" class="kv-table__empty muted-text">{{ emptyText }}</div>

    <div v-for="row in rows" :key="row.uid" class="kv-table__item">
      <div class="kv-table__row">
        <NAutoComplete
          v-if="keySuggestions && keySuggestions.length > 0"
          :value="row.key"
          :options="filterSuggestions(row.key)"
          :placeholder="keyPlaceholder"
          :status="rowErrors[row.uid]?.keyError ? 'error' : undefined"
          :disabled="disabled"
          size="small"
          :get-show="() => true"
          @update:value="(v) => updateRow(row, { key: v })"
        />
        <NInput
          v-else
          :value="row.key"
          :placeholder="keyPlaceholder"
          :status="rowErrors[row.uid]?.keyError ? 'error' : undefined"
          :disabled="disabled"
          size="small"
          class="mono"
          @update:value="(v) => updateRow(row, { key: v })"
        />

        <NInput
          :value="row.value"
          :placeholder="valuePlaceholder"
          :status="rowErrors[row.uid]?.valueError ? 'error' : undefined"
          :disabled="disabled"
          size="small"
          class="mono"
          @update:value="(v) => updateRow(row, { value: v })"
        />

        <div class="kv-table__actions">
          <NTooltip v-if="showVarCopyChip" trigger="hover">
            <template #trigger>
              <NButton size="tiny" quaternary :disabled="!row.key.trim()" @click="copyVarSyntax(row.key)">
                <template #icon><Copy :size="13" /></template>
                <span class="mono">${}</span>
              </NButton>
            </template>
            复制变量占位符
          </NTooltip>
          <NButton
            size="tiny"
            quaternary
            type="error"
            :disabled="disabled"
            aria-label="删除行"
            @click="removeRow(row.uid)"
          >
            <template #icon><Trash2 :size="14" /></template>
          </NButton>
        </div>
      </div>

      <div v-if="rowErrors[row.uid]?.combined" class="kv-table__error">{{ rowErrors[row.uid]?.combined }}</div>
    </div>

    <div>
      <NButton size="small" dashed :disabled="disabled" @click="addRow">
        <template #icon><Plus :size="14" /></template>
        {{ addButtonText }}
      </NButton>
    </div>
  </div>
</template>

<style scoped>
.kv-table { display: flex; flex-direction: column; gap: 8px; }
.kv-table__empty { padding: 10px 12px; border: 1px dashed var(--border-color); border-radius: var(--radius-sm); text-align: center; }
.kv-table__item { display: flex; flex-direction: column; gap: 4px; }
.kv-table__row { display: grid; grid-template-columns: minmax(140px, 1fr) minmax(160px, 1.35fr) auto; gap: 8px; align-items: center; }
.kv-table__actions { display: flex; align-items: center; gap: 2px; }
.kv-table__error { font-size: 12px; color: var(--status-error-fg); padding-left: 2px; }
</style>
