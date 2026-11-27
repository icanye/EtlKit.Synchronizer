<script setup lang="ts">
import { computed, ref } from 'vue';
import { NButton, NInput, NPopover, NTooltip } from 'naive-ui';
import { Braces } from 'lucide-vue-next';
import { useEnvironmentStore } from '@/stores/environments';

/**
 * 支持 ${VAR} 变量快捷插入的受控输入框：
 * 挂载于数据源的 host、databaseName、defaultSchema、username 等支持后端 IEnvironmentInterpolator 插值的字段，
 * 弹出层实时展示目标环境下的变量键与解析值预览，点击即追加/插入 ${KEY} 占位符。
 */
const props = withDefaults(
  defineProps<{
    /** 输入框双向绑定值 */
    modelValue?: string | null;
    /** 优先使用的环境 Key（为空时自动回退至全局当前环境） */
    environmentKey?: string | null;
    /** 占位提示文案 */
    placeholder?: string;
    /** 是否禁用 */
    disabled?: boolean;
    /** 校验状态 */
    status?: 'success' | 'warning' | 'error';
    /** 是否允许清空 */
    clearable?: boolean;
    /** 尺寸 */
    size?: 'small' | 'medium' | 'large';
    /** 是否使用等宽字体 */
    mono?: boolean;
  }>(),
  {
    modelValue: '',
    environmentKey: null,
    placeholder: '',
    disabled: false,
    status: undefined,
    clearable: false,
    size: 'medium',
    mono: true,
  },
);

const emit = defineEmits<{
  'update:modelValue': [value: string];
  blur: [];
}>();

const envStore = useEnvironmentStore();
const popoverVisible = ref(false);

const effectiveEnvKey = computed(
  () => props.environmentKey?.trim() || envStore.currentEnvironmentKey || '',
);

const variableEntries = computed(() =>
  Object.entries(envStore.getVariablesByEnv(props.environmentKey)),
);

function insertVariable(varKey: string) {
  const token = `\${${varKey}}`;
  const current = props.modelValue ?? '';
  emit('update:modelValue', `${current}${token}`);
  popoverVisible.value = false;
}
</script>

<template>
  <NInput
    :value="modelValue ?? ''"
    :placeholder="placeholder"
    :disabled="disabled"
    :status="status"
    :clearable="clearable"
    :size="size"
    :class="{ mono }"
    @update:value="(v) => emit('update:modelValue', v)"
    @blur="emit('blur')"
  >
    <template #suffix>
      <NPopover
        v-model:show="popoverVisible"
        trigger="click"
        placement="bottom-end"
        :disabled="disabled"
        :style="{ maxWidth: '340px', padding: '8px' }"
      >
        <template #trigger>
          <NTooltip trigger="hover">
            <template #trigger>
              <NButton
                size="tiny"
                quaternary
                :disabled="disabled"
                aria-label="插入环境变量"
                @click.stop
              >
                <template #icon><Braces :size="14" /></template>
              </NButton>
            </template>
            插入当前环境 ${VAR} 变量
          </NTooltip>
        </template>

        <div class="var-popover">
          <div class="var-popover__header">
            <span>环境变量</span>
            <span v-if="effectiveEnvKey" class="var-popover__env mono">{{ effectiveEnvKey }}</span>
          </div>

          <div v-if="variableEntries.length === 0" class="var-popover__empty muted-text">
            当前环境暂无自定义变量，可前往“环境配置”维护
          </div>

          <div v-else class="var-popover__list">
            <button
              v-for="[key, val] in variableEntries"
              :key="key"
              type="button"
              class="var-popover__item"
              @click="insertVariable(key)"
            >
              <span class="var-popover__key mono">${ {{ key }} }</span>
              <span class="var-popover__val mono" :title="val">{{ val || '(空)' }}</span>
            </button>
          </div>
        </div>
      </NPopover>
    </template>
  </NInput>
</template>

<style scoped>
.var-popover {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 240px;
}

.var-popover__header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-secondary);
  padding: 2px 4px;
  border-bottom: 1px solid var(--border-color);
}

.var-popover__env {
  font-size: 11px;
  color: var(--color-primary);
}

.var-popover__empty {
  padding: 8px 4px;
  text-align: center;
}

.var-popover__list {
  display: flex;
  flex-direction: column;
  gap: 2px;
  max-height: 220px;
  overflow-y: auto;
}

.var-popover__item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  width: 100%;
  padding: 6px 8px;
  border: none;
  border-radius: var(--radius-sm);
  background: transparent;
  cursor: pointer;
  text-align: left;
  color: var(--text-primary);
}

.var-popover__item:hover {
  background-color: var(--bg-hover);
}

.var-popover__key {
  font-size: 12px;
  font-weight: 600;
  color: var(--color-primary);
  white-space: nowrap;
}

.var-popover__val {
  font-size: 11px;
  color: var(--text-muted);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 140px;
}
</style>
