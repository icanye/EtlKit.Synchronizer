<script setup lang="ts">
import { computed } from 'vue';
import { NDrawer, NDrawerContent, NEmpty } from 'naive-ui';
import { AlertCircle } from 'lucide-vue-next';
import type { SyncRunStatus } from '@/api/types';
import CodeViewer from '@/components/common/CodeViewer.vue';
import RunStatusBadge from '@/components/common/RunStatusBadge.vue';

/**
 * 8 KB 脱敏诊断日志浮层抽屉：
 * 采用 Naive UI 全视口遮罩 NDrawer（480px）浮于页面之上，绝不挤压底层表级明细列宽；
 * 严格仅展示后端真实返回的 errorSummary 与 diagnosticExcerpt（<= 8 KB），不虚构任何附加诊断字段。
 */
const props = withDefaults(
  defineProps<{
    /** 抽屉显隐状态 */
    show: boolean;
    /** 诊断归属对象标题（表映射或运行级标识） */
    title?: string | null;
    /** 对应表或运行的当前状态 */
    status?: SyncRunStatus | null;
    /** 后端脱敏后的错误摘要 */
    errorSummary?: string | null;
    /** 后端截取的 <= 8 KB 诊断日志片段（如 Doris ErrorURL 摘要） */
    diagnosticExcerpt?: string | null;
    /** 导出 .log 文件的基础名称 */
    filePrefix?: string | null;
  }>(),
  {
    title: null,
    status: null,
    errorSummary: null,
    diagnosticExcerpt: null,
    filePrefix: 'diagnostic',
  },
);

const emit = defineEmits<{
  'update:show': [value: boolean];
}>();

const hasSummary = computed(() => Boolean(props.errorSummary?.trim()));
const hasExcerpt = computed(() => Boolean(props.diagnosticExcerpt?.trim()));

/** 生成安全合法的 .log 导出文件名，移除路径分隔符与表名中的特殊字符 */
const downloadFilename = computed(() => {
  const raw = (props.filePrefix || props.title || 'diagnostic').trim();
  const safe = raw.replace(/[^a-zA-Z0-9._-]+/g, '_').replace(/^_+|_+$/g, '') || 'diagnostic';
  return safe.endsWith('.log') ? safe : `${safe}.log`;
});
</script>

<template>
  <NDrawer
    :show="show"
    :width="480"
    placement="right"
    :trap-focus="false"
    @update:show="emit('update:show', $event)"
  >
    <NDrawerContent closable :native-scrollbar="false">
      <template #header>
        <div class="diag-header">
          <span class="diag-header__title mono" :title="title || '诊断日志'">
            {{ title || '诊断日志' }}
          </span>
          <RunStatusBadge v-if="status" :status="status" size="small" />
        </div>
      </template>

      <div v-if="!hasSummary && !hasExcerpt" class="diag-empty">
        <NEmpty description="暂无诊断摘要或日志片段" />
      </div>

      <div v-else class="diag-body">
        <!-- 紧凑深红错误摘要卡片（仅在后端返回 errorSummary 时渲染） -->
        <div v-if="hasSummary" class="diag-alert" role="alert">
          <div class="diag-alert__head">
            <AlertCircle :size="15" class="diag-alert__icon" />
            <span>错误摘要</span>
          </div>
          <p class="diag-alert__text">{{ errorSummary }}</p>
        </div>

        <!-- 复用统一深色终端组件展示 <= 8 KB 脱敏诊断片段，支持换行、复制与导出 .log -->
        <CodeViewer
          :code="diagnosticExcerpt"
          title="诊断日志片段（≤ 8 KB）"
          language="log"
          empty-text="无附加诊断日志片段"
          max-height="calc(100vh - 240px)"
          :default-wrap="true"
          :download-filename="downloadFilename"
        />
      </div>
    </NDrawerContent>
  </NDrawer>
</template>

<style scoped>
.diag-header {
  display: flex;
  align-items: center;
  gap: 10px;
  min-width: 0;
  padding-right: 12px;
}

.diag-header__title {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.diag-empty {
  padding: 48px 0;
}

.diag-body {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.diag-alert {
  padding: 10px 12px;
  border-radius: var(--radius-md);
  background-color: var(--status-error-bg);
  border: 1px solid var(--status-error-fg);
  color: var(--status-error-fg);
}

.diag-alert__head {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  font-weight: 600;
  margin-bottom: 4px;
}

.diag-alert__icon {
  flex-shrink: 0;
}

.diag-alert__text {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  white-space: pre-wrap;
  word-break: break-word;
}
</style>
