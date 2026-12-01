<script setup lang="ts">
import { computed, ref } from 'vue';
import {
  NAlert, NButton, NCollapse, NCollapseItem, NDynamicTags, NInput, NInputNumber,
  NSelect, NSpace, NSwitch, NTag, useMessage,
} from 'naive-ui';
import { Play } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  HttpApiPaginationMode, HttpApiPaginationOptions, HttpApiSourceConfig, InspectApiSchemaResponse, TableSchemaResponse,
} from '@/api/types';
import KeyValueTable from '@/components/common/KeyValueTable.vue';

/**
 * HTTP/REST API 同步任务配置面板：
 * 支持 URL 参数化占位符（param=${param} + JS/TS 函数快捷插入）、分页配置、
 * 深度节点路径（一级.二级.三级）、二级数组一维化展平（UnwindArrayPaths）、任务级自定义 Header 及一键探查样本预览。
 */
const props = defineProps<{
  modelValue: HttpApiSourceConfig;
  sourceDataSourceId?: string;
  environmentKey?: string;
  targetTable?: string;
  readonly?: boolean;
}>();

const emit = defineEmits<{
  'update:modelValue': [value: HttpApiSourceConfig];
  'schema-probed': [schema: TableSchemaResponse, sampleRows: Record<string, unknown>[]];
}>();

const message = useMessage();
const probing = ref(false);
const probeResult = ref<InspectApiSchemaResponse | null>(null);

const methodOptions = [
  { label: 'GET', value: 'GET' },
  { label: 'POST', value: 'POST' },
];

const paginationModeOptions: Array<{ label: string; value: HttpApiPaginationMode }> = [
  { label: '不分页 (None)', value: 'None' },
  { label: '页码分页 (PageNumber)', value: 'PageNumber' },
  { label: '偏移量分页 (OffsetLimit)', value: 'OffsetLimit' },
  { label: '游标分页 (Cursor)', value: 'Cursor' },
  { label: '下一页链接 (NextUrl)', value: 'NextUrl' },
];

/** 常用 JS/TS 风格函数占位快捷模板 */
const QUICK_FUNC_PRESETS: ReadonlyArray<{ param: string; expr: string; label: string }> = [
  { param: 'now', expr: "DateNow('yyyy-MM-dd')", label: "DateNow('yyyy-MM-dd')" },
  { param: 'utcNow', expr: "DateUTCNow('yyyy-MM-ddTHH:mm:ssZ')", label: 'DateUTCNow()' },
  { param: 'startDate', expr: "DateAddDays(-1, 'yyyy-MM-dd')", label: '昨天 DateAddDays(-1)' },
  { param: 'ts', expr: 'Timestamp()', label: 'Timestamp()' },
  { param: 'tsMs', expr: 'TimestampMs()', label: 'TimestampMs()' },
  { param: 'reqId', expr: 'Guid()', label: 'Guid()' },
  { param: 'since', expr: "Watermark('1970-01-01')", label: 'Watermark()' },
];

const pagination = computed<HttpApiPaginationOptions>(() => props.modelValue.pagination ?? { mode: 'None', startPage: 1, pageSize: 100, maxPages: 1000 });
const pagingMode = computed<HttpApiPaginationMode>(() => pagination.value.mode ?? 'None');
const previewColumns = computed(() => (probeResult.value?.schema?.columns ?? []).map((c) => c.name ?? '').filter(Boolean));
const previewRows = computed(() => (probeResult.value?.sampleRows ?? []).slice(0, 5));

function patchConfig(patch: Partial<HttpApiSourceConfig>) {
  emit('update:modelValue', {
    ...props.modelValue,
    ...patch,
  });
}

function patchPagination(patch: Partial<NonNullable<HttpApiSourceConfig['pagination']>>) {
  patchConfig({
    pagination: {
      ...pagination.value,
      ...patch,
    },
  });
}

function insertQuickParam(param: string, expr: string) {
  const nextParams = { ...(props.modelValue.parameters ?? {}), [param]: expr };
  patchConfig({ parameters: nextParams });
  message.info(`已添加到命名参数：${param} = ${expr}（URL 中可用 \${${param}} 引用）`);
}

async function handleProbeApiSchema() {
  if (!props.sourceDataSourceId) {
    return message.warning('请先选择 HTTP API 源数据源');
  }
  if (!props.modelValue.endpointPath?.trim()) {
    return message.warning('请先填写 API 端点路径');
  }
  probing.value = true;
  try {
    const res = unwrapApiResponse(
      await apiClient.POST('/api/datasources/{id}/api/schema', {
        params: { path: { id: props.sourceDataSourceId } },
        body: {
          apiConfig: props.modelValue,
          environmentKey: props.environmentKey || null,
          virtualTableName: props.targetTable?.trim() || 'api_source',
        },
      }),
    );
    probeResult.value = res;
    if (res.schema) {
      emit('schema-probed', res.schema, res.sampleRows ?? []);
      message.success(`探查成功：识别 ${res.schema.columns?.length ?? 0} 列，第一页原始 ${res.rawItemCount ?? 0} 条，展平 ${res.sampleRows?.length ?? 0} 行`);
    }
  } catch (err) {
    message.error(extractErrorMessage(err));
  } finally {
    probing.value = false;
  }
}
</script>

<template>
  <div class="api-task-panel">
    <div class="api-task-panel__header">
      <span class="api-task-panel__title">HTTP API 请求与深度解析配置</span>
      <NButton
        v-if="!readonly"
        size="tiny"
        type="primary"
        secondary
        :loading="probing"
        :disabled="!sourceDataSourceId || !modelValue.endpointPath?.trim()"
        @click="handleProbeApiSchema"
      >
        <template #icon><Play :size="12" /></template>
        探查字段与一维样本预览
      </NButton>
    </div>

    <div class="api-grid">
      <div class="api-field">
        <label>请求方法</label>
        <NSelect
          size="small"
          :disabled="readonly"
          :value="modelValue.httpMethod || 'GET'"
          :options="methodOptions"
          @update:value="(v) => patchConfig({ httpMethod: v })"
        />
      </div>
      <div class="api-field api-span-2">
        <label>接口端点路径（支持 param=${param}、${DateNow()}、${page}）*</label>
        <NInput
          size="small"
          class="mono"
          :disabled="readonly"
          :value="modelValue.endpointPath ?? ''"
          placeholder="例如：/v1/orders?start=${startDate}&end=${now}&page=${page}"
          @update:value="(v) => patchConfig({ endpointPath: v })"
        />
      </div>
    </div>

    <div v-if="(modelValue.httpMethod || 'GET').toUpperCase() === 'POST'" class="api-field">
      <label>POST 请求体模板（支持 ${param}、${page}、${auth.*} 与函数占位）</label>
      <NInput
        type="textarea"
        size="small"
        class="mono"
        :disabled="readonly"
        :autosize="{ minRows: 2, maxRows: 5 }"
        :value="modelValue.bodyTemplate ?? ''"
        placeholder='例如：{"page": ${page}, "pageSize": ${pageSize}, "updatedAfter": "${startDate}"}'
        @update:value="(v) => patchConfig({ bodyTemplate: v })"
      />
    </div>

    <div class="api-grid-2">
      <div class="api-field">
        <label>深度数据节点路径（如 一级属性.二级属性.三级属性）</label>
        <NInput
          size="small"
          class="mono"
          :disabled="readonly"
          :value="modelValue.dataPath ?? ''"
          placeholder="留空表示根节点；例：data.result.items"
          @update:value="(v) => patchConfig({ dataPath: v })"
        />
      </div>
      <div class="api-field">
        <label>嵌套展平列名分隔符</label>
        <NInput
          size="small"
          class="mono"
          :disabled="readonly"
          :value="modelValue.columnNameSeparator ?? '_'"
          placeholder="默认 _"
          @update:value="(v) => patchConfig({ columnNameSeparator: v })"
        />
      </div>
      <div class="api-field api-span-2">
        <label>二级/多级数组一维化展开路径（UnwindArrayPaths，按顺序级联展开并继承父级字段）</label>
        <NDynamicTags
          size="small"
          :disabled="readonly"
          :value="modelValue.unwindArrayPaths ?? []"
          @update:value="(v: string[]) => patchConfig({ unwindArrayPaths: v })"
        />
      </div>
      <div class="api-switch-row">
        <span>自动递归展平嵌套对象</span>
        <NSwitch
          size="small"
          :disabled="readonly"
          :value="modelValue.flattenNestedObjects !== false"
          @update:value="(v) => patchConfig({ flattenNestedObjects: v })"
        />
      </div>
      <div class="api-switch-row">
        <span>子数组为空时保留父行 (LEFT JOIN)</span>
        <NSwitch
          size="small"
          :disabled="readonly"
          :value="modelValue.preserveEmptyUnwindParent === true"
          @update:value="(v) => patchConfig({ preserveEmptyUnwindParent: v })"
        />
      </div>
    </div>

    <NCollapse>
      <NCollapseItem name="params" title="URL 参数化占位符与 JS/TS 函数参数 (Parameters)">
        <div v-if="!readonly" class="quick-chips">
          <span class="muted-text">快捷插入函数参数：</span>
          <NSpace :size="6" wrap>
            <NTag
              v-for="preset in QUICK_FUNC_PRESETS"
              :key="preset.param"
              size="small"
              checkable
              @click="insertQuickParam(preset.param, preset.expr)"
            >
              {{ preset.label }}
            </NTag>
          </NSpace>
        </div>
        <KeyValueTable
          :model-value="modelValue.parameters ?? {}"
          :disabled="readonly"
          key-placeholder="参数名，如 startDate"
          value-placeholder="文本或函数，如 DateNow('yyyy-MM-dd') / DateUTCNow()"
          add-button-text="添加命名参数"
          empty-text="暂无命名参数（URL 中也可直接写 ${DateNow()}）"
          @update:model-value="(val) => patchConfig({ parameters: val })"
        />
      </NCollapseItem>

      <NCollapseItem name="pagination" title="分页导入配置 (Pagination)">
        <div class="api-grid-2">
          <div class="api-field api-span-2">
            <label>分页模式</label>
            <NSelect
              size="small"
              :disabled="readonly"
              :value="pagingMode"
              :options="paginationModeOptions"
              @update:value="(v) => patchPagination({ mode: v })"
            />
          </div>
          <template v-if="pagingMode !== 'None'">
            <div class="api-field">
              <label>每页条数 (PageSize)</label>
              <NInputNumber size="small" :disabled="readonly" :min="1" :max="100000" :value="pagination.pageSize ?? 100" @update:value="(v) => patchPagination({ pageSize: v ?? 100 })" />
            </div>
            <div class="api-field">
              <label>最大翻页上限 (MaxPages)</label>
              <NInputNumber size="small" :disabled="readonly" :min="1" :max="100000" :value="pagination.maxPages ?? 1000" @update:value="(v) => patchPagination({ maxPages: v ?? 1000 })" />
            </div>
            <div v-if="pagingMode === 'PageNumber'" class="api-field">
              <label>起始页码 / 页码参数名</label>
              <div class="inline-pair">
                <NInputNumber size="small" :disabled="readonly" :min="0" :value="pagination.startPage ?? 1" style="width: 80px" @update:value="(v) => patchPagination({ startPage: v ?? 1 })" />
                <NInput size="small" :disabled="readonly" :value="pagination.pageParamName ?? 'page'" placeholder="page" @update:value="(v) => patchPagination({ pageParamName: v })" />
              </div>
            </div>
            <div v-if="pagingMode === 'Cursor'" class="api-field api-span-2">
              <label>下一页游标 JSON 路径 (NextCursorJsonPath) *</label>
              <NInput size="small" class="mono" :disabled="readonly" :value="pagination.nextCursorJsonPath ?? ''" placeholder="例如：data.nextCursor" @update:value="(v) => patchPagination({ nextCursorJsonPath: v })" />
            </div>
            <div v-if="pagingMode === 'NextUrl'" class="api-field api-span-2">
              <label>下一页链接 JSON 路径 (NextUrlJsonPath) *</label>
              <NInput size="small" class="mono" :disabled="readonly" :value="pagination.nextUrlJsonPath ?? ''" placeholder="例如：links.next 或 @odata.nextLink" @update:value="(v) => patchPagination({ nextUrlJsonPath: v })" />
            </div>
            <div class="api-field">
              <label>是否有下一页布尔路径（可选）</label>
              <NInput size="small" class="mono" :disabled="readonly" :value="pagination.hasMoreJsonPath ?? ''" placeholder="如 data.hasMore" @update:value="(v) => patchPagination({ hasMoreJsonPath: v })" />
            </div>
            <div class="api-field">
              <label>总页数 / 总数路径（可选）</label>
              <div class="inline-pair">
                <NInput size="small" class="mono" :disabled="readonly" :value="pagination.totalPagesJsonPath ?? ''" placeholder="totalPages" @update:value="(v) => patchPagination({ totalPagesJsonPath: v })" />
                <NInput size="small" class="mono" :disabled="readonly" :value="pagination.totalCountJsonPath ?? ''" placeholder="total" @update:value="(v) => patchPagination({ totalCountJsonPath: v })" />
              </div>
            </div>
            <div class="api-field">
              <label>翻页限流间隔 (ms)</label>
              <NInputNumber size="small" :disabled="readonly" :min="0" :max="60000" :value="pagination.requestIntervalMs ?? 0" @update:value="(v) => patchPagination({ requestIntervalMs: v ?? 0 })" />
            </div>
          </template>
        </div>
      </NCollapseItem>

      <NCollapseItem name="headers" title="任务级自定义 Header 与查询参数">
        <div class="sub-kv">
          <label>任务自定义 Header（覆盖数据源默认 Header）</label>
          <KeyValueTable
            :model-value="modelValue.headers ?? {}"
            :disabled="readonly"
            key-placeholder="Header 名，如 X-Trace-Id"
            value-placeholder="值，支持 ${param} / ${Guid()}"
            add-button-text="添加任务 Header"
            empty-text="默认继承数据源认证头与默认 Header"
            @update:model-value="(val) => patchConfig({ headers: val })"
          />
        </div>
        <div class="sub-kv">
          <label>附加 URL 查询参数</label>
          <KeyValueTable
            :model-value="modelValue.queryParameters ?? {}"
            :disabled="readonly"
            key-placeholder="查询参数名"
            value-placeholder="值，支持文本或函数"
            add-button-text="添加查询参数"
            empty-text="暂无额外查询参数"
            @update:model-value="(val) => patchConfig({ queryParameters: val })"
          />
        </div>
      </NCollapseItem>
    </NCollapse>

    <div v-if="probeResult && previewColumns.length > 0" class="probe-preview">
      <NAlert type="success" :bordered="false">
        探查路径：<code>{{ probeResult.resolvedUrl }}</code>（原始 {{ probeResult.rawItemCount }} 条，展平预览 {{ previewRows.length }} 行）
      </NAlert>
      <div class="probe-table-wrap">
        <table class="probe-table">
          <thead>
            <tr>
              <th v-for="col in previewColumns" :key="col">{{ col }}</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="(row, idx) in previewRows" :key="idx">
              <td v-for="col in previewColumns" :key="col">{{ row[col] ?? 'NULL' }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>
  </div>
</template>

<style scoped>
.api-task-panel {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 10px 12px;
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  background: var(--bg-surface-muted);
}
.api-task-panel__header { display: flex; align-items: center; justify-content: space-between; }
.api-task-panel__title { font-size: 12px; font-weight: 600; color: var(--text-primary); }
.api-grid { display: grid; grid-template-columns: 110px 1fr 1fr; gap: 8px; }
.api-grid-2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
.api-span-2 { grid-column: span 2; }
.api-field { display: flex; flex-direction: column; gap: 4px; }
.api-field label { font-size: 12px; color: var(--text-secondary); }
.api-switch-row { display: flex; align-items: center; justify-content: space-between; font-size: 12px; color: var(--text-secondary); }
.quick-chips { display: flex; flex-direction: column; gap: 6px; margin-bottom: 8px; }
.inline-pair { display: flex; gap: 6px; }
.sub-kv { display: flex; flex-direction: column; gap: 4px; margin-bottom: 10px; }
.sub-kv label { font-size: 12px; color: var(--text-secondary); }
.probe-preview { display: flex; flex-direction: column; gap: 6px; }
.probe-table-wrap { overflow-x: auto; border: 1px solid var(--border-color); border-radius: var(--radius-sm); }
.probe-table { width: 100%; border-collapse: collapse; font-size: 11px; font-family: var(--font-mono); }
.probe-table th, .probe-table td { padding: 4px 8px; border-bottom: 1px solid var(--border-color); text-align: left; white-space: nowrap; }
.probe-table th { background: var(--bg-table-header); color: var(--text-secondary); }
</style>
