<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue';
import {
  NAlert,
  NButton,
  NCheckbox,
  NModal,
  NSpace,
  NSpin,
  NTabPane,
  NTabs,
  NTag,
  useMessage,
} from 'naive-ui';
import { ArrowRight, RefreshCw } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import {
  type SchemaDiffItem,
  type SchemaPlanRequest,
  type SchemaPlanResponse,
  toSchemaDiffItems,
} from '@/api/types';
import { SCHEMA_DIFF_TYPE_LABELS, SCHEMA_SYNC_POLICY_OPTIONS } from '@/constants/syncPolicies';
import { useAuthStore } from '@/stores/auth';
import EngineBadge from '@/components/common/EngineBadge.vue';
import CodeViewer from '@/components/common/CodeViewer.vue';

/**
 * 目标表结构计划与 DDL 确认弹窗（Screen 5，720px 全视口遮罩）：
 * 调用 POST /api/schema/plan 与 POST /api/schema/apply，严格落实 SchemaEndpoints.cs 409 熔断门控：
 * 当 canProceed === false 时禁用执行并提示破坏性/策略阻断差异。
 */
const props = defineProps<{
  show: boolean;
  request: SchemaPlanRequest | null;
}>();

const emit = defineEmits<{
  'update:show': [value: boolean];
  applied: [plan: SchemaPlanResponse];
  'after-leave': [];
}>();

const message = useMessage();
const authStore = useAuthStore();
const canWrite = computed(() => authStore.canWrite);
const loading = ref(false);
const applying = ref(false);
const errorMessage = ref<string | null>(null);
const plan = ref<SchemaPlanResponse | null>(null);
const confirmed = ref(false);
const activeTab = ref<'ddl' | 'columns'>('ddl');
let planSeq = 0;
let disposed = false;

const safeActions = computed<SchemaDiffItem[]>(() => plan.value?.safeActions ?? []);
const blockingDiffs = computed<SchemaDiffItem[]>(() => toSchemaDiffItems(plan.value?.blockingDiffs));
const allDiffs = computed<SchemaDiffItem[]>(() => {
  const merged = toSchemaDiffItems(plan.value?.diffs);
  return merged.length > 0 ? merged : [...safeActions.value, ...blockingDiffs.value];
});
const policyLabel = computed(
  () => SCHEMA_SYNC_POLICY_OPTIONS.find((item) => item.value === plan.value?.policy)?.label ?? plan.value?.policy ?? '—',
);
const targetFullName = computed(() => {
  const schema = plan.value?.targetSchema?.trim();
  const table = plan.value?.effectiveTargetSchema?.tableName ?? plan.value?.targetTable ?? '';
  return schema ? `${schema}.${table}` : table || '—';
});
/** 优先展示完整 CREATE TABLE DDL，否则拼接全部安全增量 ALTER SQL */
const ddlPreviewText = computed(() => {
  if (!plan.value) return '';
  if (plan.value.generatedCreateTableDdl?.trim()) return plan.value.generatedCreateTableDdl;
  return safeActions.value
    .map((item) => item.sqlStatement?.trim())
    .filter((sql): sql is string => Boolean(sql))
    .join('\n\n');
});
const effectiveColumns = computed(() => plan.value?.effectiveTargetSchema?.columns ?? []);
/** 严格双态门控：仅当具备写权限、canProceed === true 且存在可执行安全动作时允许勾选执行 */
const canApply = computed(() =>
  Boolean(canWrite.value && plan.value?.canProceed && safeActions.value.length > 0),
);

async function loadPlan(): Promise<SchemaPlanResponse | null> {
  if (!props.request || disposed) return null;
  const seq = ++planSeq;
  loading.value = true;
  errorMessage.value = null;
  confirmed.value = false;
  try {
    const res = await apiClient.POST('/api/schema/plan', { body: props.request });
    if (disposed || seq !== planSeq) return null;
    const latest = unwrapApiResponse(res);
    plan.value = latest;
    return latest;
  } catch (err) {
    if (disposed || seq !== planSeq) return null;
    plan.value = null;
    errorMessage.value = extractErrorMessage(err, '生成目标表结构计划失败');
    return null;
  } finally {
    if (!disposed && seq === planSeq) loading.value = false;
  }
}

async function handleApply() {
  if (!props.request || !canApply.value || !confirmed.value) return;
  applying.value = true;
  try {
    // 严禁传递 allowDestructive=true 绕过破坏性熔断（对齐后端 SchemaEndpoints 409 契约）
    const res = await apiClient.POST('/api/schema/apply', {
      body: { ...props.request, allowDestructive: false },
    });
    const applied = unwrapApiResponse(res);
    if (disposed) return;
    confirmed.value = false;
    message.success(`目标表 ${targetFullName.value} 结构变更已成功执行`);
    // BUG-FE-06：后端 /api/schema/apply 返回执行前计划快照，需立即重拉 /api/schema/plan 刷新最新对比态，
    // 确保弹窗更新为“已存在目标表 / 结构已兼容，无需变更”，杜绝用户重复触发建表。
    const refreshed = await loadPlan();
    if (!disposed) emit('applied', refreshed ?? applied);
  } catch (err) {
    if (!disposed) message.error(extractErrorMessage(err, '执行目标表 DDL 变更失败'));
  } finally {
    if (!disposed) applying.value = false;
  }
}

/** DDL 执行期间拦截一切关闭操作（右上角 ×、ESC 及外部状态更新），防止误关丢失执行反馈（BUG-FE-11） */
function handleUpdateShow(visible: boolean) {
  if (!visible && applying.value) return;
  emit('update:show', visible);
}

const diffTypeLabel = (diff: SchemaDiffItem) =>
  diff.diffType ? (SCHEMA_DIFF_TYPE_LABELS[diff.diffType] ?? diff.diffType) : '结构差异';

watch(
  () => [props.show, props.request] as const,
  ([visible, req]) => {
    if (visible && req) {
      activeTab.value = 'ddl';
      void loadPlan();
    } else if (!visible) {
      planSeq += 1;
      confirmed.value = false;
      errorMessage.value = null;
    }
  },
  { immediate: true },
);

onUnmounted(() => {
  disposed = true;
  planSeq += 1;
});
</script>

<template>
  <NModal
    :show="show"
    preset="card"
    :closable="!applying"
    :mask-closable="false"
    :close-on-esc="!applying"
    style="width: 720px; max-width: 94vw"
    @update:show="handleUpdateShow"
    @after-leave="emit('after-leave')"
  >
    <template #header>
      <div class="plan-header">
        <span class="plan-header__title">目标表 DDL 预览</span>
        <template v-if="plan">
          <div class="plan-header__engines">
            <EngineBadge :engine="plan.sourceEngine" size="small" compact />
            <NTag v-if="request?.sourceKind === 'CustomSql'" size="tiny" :bordered="false" type="info" class="mono">SQL</NTag>
            <ArrowRight :size="13" class="muted-text" />
            <EngineBadge :engine="plan.targetEngine" size="small" compact />
          </div>
          <NTag size="small" :bordered="false" :type="plan.isHomogeneous ? 'info' : 'warning'">
            {{ plan.isHomogeneous ? '同构克隆' : '异构映射' }}
          </NTag>
          <NTag size="small" :bordered="false" :type="plan.canProceed ? 'success' : 'error'">
            {{ plan.canProceed ? '可安全执行' : '存在阻断差异' }}
          </NTag>
        </template>
      </div>
    </template>

    <NSpin :show="loading">
      <div class="plan-body">
        <NAlert v-if="errorMessage" type="error" :bordered="false">
          <div class="plan-err-row">
            <span>{{ errorMessage }}</span>
            <NButton size="tiny" secondary @click="loadPlan">
              <template #icon><RefreshCw :size="12" /></template>
              重试
            </NButton>
          </div>
        </NAlert>

        <template v-else-if="plan">
          <div class="plan-summary">
            <span class="mono plan-summary__table">{{ targetFullName }}</span>
            <NTag size="tiny" :bordered="false" :type="plan.targetTableExists ? 'default' : 'info'">
              {{ plan.targetTableExists ? '已存在目标表' : '将新建表' }}
            </NTag>
            <span class="muted-text">策略：{{ policyLabel }}</span>
          </div>

          <NAlert v-if="!plan.canProceed" type="error" title="检测到阻断性或破坏性结构差异，禁止自动执行">
            包含删列、类型缩窄、主键/键列不匹配或策略受限差异（后端将返回 409 熔断）。请人工在目标库调整表结构或修改策略后重新预览。
          </NAlert>
          <NAlert v-else-if="safeActions.length === 0" type="success" :bordered="false">
            目标表结构已与源表兼容，无需执行建表或 ALTER 变更。
          </NAlert>
          <NAlert v-if="plan.warnings && plan.warnings.length > 0" type="warning" title="方言适配提示">
            <ul class="plan-warnings">
              <li v-for="(warn, idx) in plan.warnings" :key="idx">{{ warn }}</li>
            </ul>
          </NAlert>

          <div v-if="allDiffs.length > 0" class="plan-diffs">
            <table class="plan-table">
              <thead>
                <tr>
                  <th style="width: 150px">差异类型</th>
                  <th style="width: 118px">列名</th>
                  <th style="width: 68px">风险</th>
                  <th>说明</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="(diff, idx) in allDiffs" :key="idx">
                  <td>{{ diffTypeLabel(diff) }}</td>
                  <td class="mono">{{ diff.columnName || '—' }}</td>
                  <td>
                    <NTag size="tiny" :bordered="false" :type="diff.isDestructive ? 'error' : 'success'">
                      {{ diff.isDestructive ? '破坏性' : '安全' }}
                    </NTag>
                  </td>
                  <td>{{ diff.description || '—' }}</td>
                </tr>
              </tbody>
            </table>
          </div>

          <NTabs v-model:value="activeTab" size="small" type="line">
            <NTabPane name="ddl" tab="SQL DDL 预览">
              <CodeViewer
                :code="ddlPreviewText"
                title="目标库执行语句"
                language="sql"
                max-height="240px"
                empty-text="无待执行 DDL 语句"
                :download-filename="`${plan.targetTable || 'schema'}.sql`"
              />
            </NTabPane>
            <NTabPane name="columns" :tab="`预期目标列 (${effectiveColumns.length})`">
              <div class="plan-diffs">
                <table class="plan-table">
                  <thead>
                    <tr><th>列名</th><th>目标原生类型</th><th>规范类型</th><th style="width: 70px">可空</th><th style="width: 100px">属性</th></tr>
                  </thead>
                  <tbody>
                    <tr v-for="col in effectiveColumns" :key="col.name">
                      <td class="mono">{{ col.name }}</td>
                      <td class="mono">{{ col.nativeType || '—' }}</td>
                      <td class="mono muted-text">{{ col.canonicalType || '—' }}</td>
                      <td>{{ col.isNullable ? 'NULL' : 'NOT NULL' }}</td>
                      <td>
                        <NSpace :size="4">
                          <NTag v-if="col.isPrimaryKey" size="tiny" type="info" :bordered="false">PK</NTag>
                          <NTag v-if="col.isAutoIncrement" size="tiny" type="success" :bordered="false">AutoInc</NTag>
                        </NSpace>
                      </td>
                    </tr>
                  </tbody>
                </table>
              </div>
            </NTabPane>
          </NTabs>
        </template>
      </div>
    </NSpin>

    <template #footer>
      <div class="drawer-footer">
        <div>
          <span v-if="!canWrite" class="muted-text">只读角色仅支持预览目标表 DDL，无法执行变更</span>
          <NCheckbox v-else-if="canApply" v-model:checked="confirmed" :disabled="applying">确认执行上述 DDL</NCheckbox>
          <span v-else-if="plan && !plan.canProceed" class="plan-blocked-hint">存在阻断差异，已禁用自动执行</span>
        </div>
        <div class="drawer-footer-actions">
          <NButton size="small" :disabled="applying" @click="emit('update:show', false)">关闭</NButton>
          <NButton v-if="canWrite" size="small" type="primary" :loading="applying" :disabled="!canApply || !confirmed || loading" @click="handleApply">执行变更</NButton>
        </div>
      </div>
    </template>
  </NModal>
</template>

<style scoped>
.plan-header { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.plan-header__title { font-size: 15px; font-weight: 600; color: var(--text-primary); }
.plan-header__engines { display: inline-flex; align-items: center; gap: 5px; }
.plan-body { display: flex; flex-direction: column; gap: 11px; min-height: 150px; }
.plan-err-row { display: flex; align-items: center; justify-content: space-between; gap: 10px; }
.plan-summary { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; padding: 7px 11px; background-color: var(--bg-surface-muted); border: 1px solid var(--border-color); border-radius: var(--radius-md); }
.plan-summary__table { font-weight: 600; color: var(--text-primary); }
.plan-warnings { margin: 0; padding-left: 16px; font-size: 12px; }
.plan-diffs { border: 1px solid var(--border-color); border-radius: var(--radius-md); max-height: 180px; overflow: auto; }
.plan-table { width: 100%; border-collapse: collapse; font-size: 12px; }
.plan-table th { position: sticky; top: 0; background-color: var(--bg-table-header); color: var(--text-secondary); text-align: left; padding: 5px 8px; border-bottom: 1px solid var(--border-color); font-weight: 600; }
.plan-table td { padding: 5px 8px; border-bottom: 1px solid var(--border-color); }
.plan-table tbody tr:last-child td { border-bottom: none; }
.plan-blocked-hint { font-size: 12px; color: var(--status-error-fg); font-weight: 500; }
</style>
