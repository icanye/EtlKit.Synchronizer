<script setup lang="ts">
import { computed, ref } from 'vue';
import { NButton, NSpace } from 'naive-ui';
import { Copy, Download, WrapText } from 'lucide-vue-next';
import { useClipboard } from '@/composables/useClipboard';

/**
 * 统一深色等宽代码 / 诊断日志查看器（#0F172A）：
 * 供 SchemaPlanModal（SQL DDL 预览）与 DiagnosticDrawer（8 KB 诊断片段）共同复用，
 * 提供行号、自动换行切换、一键复制及可选 .log/.sql 文件导出。
 */
const props = withDefaults(
  defineProps<{
    /** 要展示的文本内容 */
    code?: string | null;
    /** 顶部栏标题（如“SQL DDL 预览”或“诊断日志片段”） */
    title?: string;
    /** 可选语言标签（如 sql / log） */
    language?: string;
    /** 内容为空时的占位文案 */
    emptyText?: string;
    /** 滚动区域最大高度 */
    maxHeight?: string;
    /** 是否显示左侧行号 */
    showLineNumbers?: boolean;
    /** 初始是否开启自动换行 */
    defaultWrap?: boolean;
    /** 传入文件名时显示“导出”按钮并触发前端 Blob 下载 */
    downloadFilename?: string;
  }>(),
  {
    code: '',
    title: '',
    language: '',
    emptyText: '暂无内容',
    maxHeight: '420px',
    showLineNumbers: true,
    defaultWrap: false,
    downloadFilename: '',
  },
);

const { copyText } = useClipboard();
const wrapLines = ref(props.defaultWrap);

const normalizedCode = computed(() => props.code ?? '');
const hasContent = computed(() => normalizedCode.value.length > 0);
const lines = computed(() => (hasContent.value ? normalizedCode.value.split(/\r?\n/) : []));

async function handleCopy() {
  await copyText(normalizedCode.value, '内容已复制到剪贴板');
}

function handleDownload() {
  if (!hasContent.value || !props.downloadFilename) {
    return;
  }
  const blob = new Blob([normalizedCode.value], { type: 'text/plain;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement('a');
  anchor.href = url;
  anchor.download = props.downloadFilename;
  document.body.appendChild(anchor);
  anchor.click();
  document.body.removeChild(anchor);
  URL.revokeObjectURL(url);
}
</script>

<template>
  <div class="code-viewer">
    <div class="code-viewer__header">
      <div class="code-viewer__meta">
        <span v-if="title" class="code-viewer__title">{{ title }}</span>
        <span v-if="language" class="code-viewer__lang mono">{{ language }}</span>
        <span v-if="hasContent" class="code-viewer__lines tabular-nums">{{ lines.length }} 行</span>
      </div>
      <NSpace :size="6" align="center">
        <NButton
          size="tiny"
          quaternary
          class="code-viewer__btn"
          :class="{ 'code-viewer__btn--active': wrapLines }"
          @click="wrapLines = !wrapLines"
        >
          <template #icon><WrapText :size="13" /></template>
          换行
        </NButton>
        <NButton
          size="tiny"
          quaternary
          class="code-viewer__btn"
          :disabled="!hasContent"
          @click="handleCopy"
        >
          <template #icon><Copy :size="13" /></template>
          复制
        </NButton>
        <NButton
          v-if="downloadFilename"
          size="tiny"
          quaternary
          class="code-viewer__btn"
          :disabled="!hasContent"
          @click="handleDownload"
        >
          <template #icon><Download :size="13" /></template>
          导出
        </NButton>
      </NSpace>
    </div>

    <div class="code-viewer__body mono" :style="{ maxHeight }">
      <div v-if="!hasContent" class="code-viewer__empty">{{ emptyText }}</div>
      <div
        v-else
        class="code-viewer__content"
        :class="{ 'code-viewer__content--wrap': wrapLines }"
      >
        <div v-for="(line, index) in lines" :key="index" class="code-viewer__row">
          <span v-if="showLineNumbers" class="code-viewer__gutter tabular-nums">
            {{ index + 1 }}
          </span>
          <span class="code-viewer__line">{{ line || ' ' }}</span>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.code-viewer {
  border: 1px solid var(--code-border);
  border-radius: var(--radius-md);
  background-color: var(--code-bg);
  color: var(--code-text);
  overflow: hidden;
}

.code-viewer__header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 12px;
  background-color: var(--code-header-bg);
  border-bottom: 1px solid var(--code-border);
}

.code-viewer__meta {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.code-viewer__title {
  font-size: 12px;
  font-weight: 600;
  color: #f1f5f9;
}

.code-viewer__lang {
  font-size: 11px;
  padding: 1px 6px;
  border-radius: 4px;
  background-color: rgba(148, 163, 184, 0.16);
  color: #94a3b8;
  text-transform: uppercase;
}

.code-viewer__lines {
  font-size: 11px;
  color: #94a3b8;
}

.code-viewer__btn {
  color: #cbd5e1 !important;
}

.code-viewer__btn--active {
  color: #60a5fa !important;
  background-color: rgba(59, 130, 246, 0.18) !important;
}

.code-viewer__body {
  overflow: auto;
  padding: 10px 0;
  font-size: 12px;
  line-height: 1.6;
}

.code-viewer__empty {
  padding: 20px 14px;
  color: #94a3b8;
  text-align: center;
}

.code-viewer__content {
  display: table;
  width: 100%;
}

.code-viewer__row {
  display: table-row;
}

.code-viewer__gutter {
  display: table-cell;
  width: 44px;
  padding: 0 12px 0 10px;
  text-align: right;
  user-select: none;
  color: var(--code-line-num);
  vertical-align: top;
}

.code-viewer__line {
  display: table-cell;
  padding: 0 14px 0 4px;
  white-space: pre;
}

.code-viewer__content--wrap .code-viewer__line {
  white-space: pre-wrap;
  word-break: break-all;
}
</style>
