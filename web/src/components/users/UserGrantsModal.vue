<script setup lang="ts">
import { computed, h, onMounted, onUnmounted, ref, type VNodeChild } from 'vue';
import {
  NAlert,
  NButton,
  NCheckbox,
  NDataTable,
  NEmpty,
  NInput,
  NModal,
  NSelect,
  NSpace,
  NSpin,
  NTag,
  NTooltip,
  type DataTableColumns,
  type SelectGroupOption,
  type SelectOption,
  useMessage,
} from 'naive-ui';
import { ArrowRight, CheckSquare, RotateCcw, Save, Search, Square } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  AuthUserResponse,
  JobDataSourceRefResponse,
  SyncJobGrantPermission,
  SyncJobSummaryResponse,
} from '@/api/types';
import {
  SYNC_JOB_GRANT_PERMISSION_OPTIONS,
  formatOwnerDisplay,
  getRoleLabel,
  getRoleTagType,
} from '@/constants/auth';
import { useAuthStore } from '@/stores/auth';
import EngineBadge from '@/components/common/EngineBadge.vue';
import EnvTag from '@/components/common/EnvTag.vue';
import {
  UNASSIGNED_OWNER_KEY,
  buildGroupedDataSourceOptions,
  collectEnvironmentFilterOptions,
  collectOwnerFilterOptions,
  isPublicDataSourceScope,
  matchesDataSourceOwnership,
  type DataSourceOwnershipFilter,
  type GrantStatusFilter,
  type GroupedDataSourceOption,
} from './userGrantsHelpers';

/**
 * 宽屏专业版「授权同步作业」弹窗（960px，仅 Admin 在 /users 打开）：
 * - 支持关键词、负责人、源数据源（按自有/公共/他人分组）、目标数据源（按自有/公共/他人分组）、
 *   数据源归属快捷切换、运行环境与授权状态 6 维组合筛选；
 * - 使用固定表头 NDataTable 呈现作业名称、源→目标数据流向、负责人与授权档位；
 * - 支持对当前筛选结果一键全选/取消选中与 Operator 批量设档，最终调用 POST /api/users/{id}/grants/sync 原子提交。
 */
const props = defineProps<{
  show: boolean;
  user: AuthUserResponse | null;
}>();

const emit = defineEmits<{
  'update:show': [value: boolean];
  saved: [];
  'after-leave': [];
}>();

const message = useMessage();
const authStore = useAuthStore();

const loading = ref(true);
const saving = ref(false);
const errorMessage = ref<string | null>(null);
const allJobs = ref<SyncJobSummaryResponse[]>([]);
/** 选中的作业 ID -> 授权档位映射（不含目标用户本人作为 Owner 拥有的作业） */
const selectedGrants = ref<Record<string, SyncJobGrantPermission>>({});

// 6 维组合筛选状态
const keyword = ref('');
const ownerFilter = ref<string | null>(null);
const sourceDsFilter = ref<string | null>(null);
const targetDsFilter = ref<string | null>(null);
const dsOwnershipFilter = ref<DataSourceOwnershipFilter>('ALL');
const envFilter = ref<string>('ALL');
const grantStatusFilter = ref<GrantStatusFilter>('ALL');

let disposed = false;

const currentAdminId = computed(() => authStore.user?.id ?? null);
const isTargetViewer = computed(() => props.user?.role === 'Viewer');
const permissionOptions = [...SYNC_JOB_GRANT_PERMISSION_OPTIONS];

const dsOwnershipChips: ReadonlyArray<{ label: string; value: DataSourceOwnershipFilter }> = [
  { label: '全部数据源', value: 'ALL' },
  { label: '仅我拥有的数据源', value: 'MINE' },
  { label: '仅公共数据源', value: 'PUBLIC' },
];

const grantStatusChips: ReadonlyArray<{ label: string; value: GrantStatusFilter }> = [
  { label: '全部', value: 'ALL' },
  { label: '已授权', value: 'GRANTED' },
  { label: '未授权', value: 'UNGRANTED' },
  { label: '本人负责', value: 'OWNED' },
];

const isOwnedByTargetUser = (job: SyncJobSummaryResponse) =>
  Boolean(props.user?.id && job.ownerUserId && job.ownerUserId === props.user.id);

const ownerOptions = computed(() => collectOwnerFilterOptions(allJobs.value));
const envOptions = computed(() => collectEnvironmentFilterOptions(allJobs.value));

const sourceDsOptions = computed<SelectGroupOption[]>(() => {
  const refs = allJobs.value.flatMap((job) => job.sourceDataSources ?? []);
  return buildGroupedDataSourceOptions(refs, currentAdminId.value);
});

const targetDsOptions = computed<SelectGroupOption[]>(() => {
  const refs = allJobs.value.flatMap((job) => job.targetDataSources ?? []);
  return buildGroupedDataSourceOptions(refs, currentAdminId.value);
});

const hasActiveFilters = computed(
  () =>
    keyword.value.trim().length > 0 ||
    ownerFilter.value !== null ||
    sourceDsFilter.value !== null ||
    targetDsFilter.value !== null ||
    dsOwnershipFilter.value !== 'ALL' ||
    envFilter.value !== 'ALL' ||
    grantStatusFilter.value !== 'ALL',
);

const filteredJobs = computed(() => {
  const q = keyword.value.trim().toLowerCase();
  return allJobs.value.filter((job) => {
    if (q) {
      const nameMatch = (job.name ?? '').toLowerCase().includes(q);
      const descMatch = (job.description ?? '').toLowerCase().includes(q);
      if (!nameMatch && !descMatch) return false;
    }
    if (ownerFilter.value !== null) {
      const jobOwnerKey = job.ownerUserId || UNASSIGNED_OWNER_KEY;
      if (jobOwnerKey !== ownerFilter.value) return false;
    }
    if (sourceDsFilter.value !== null) {
      const hitSource = (job.sourceDataSources ?? []).some((ds) => ds.id === sourceDsFilter.value);
      if (!hitSource) return false;
    }
    if (targetDsFilter.value !== null) {
      const hitTarget = (job.targetDataSources ?? []).some((ds) => ds.id === targetDsFilter.value);
      if (!hitTarget) return false;
    }
    if (!matchesDataSourceOwnership(job, dsOwnershipFilter.value, currentAdminId.value)) {
      return false;
    }
    if (envFilter.value !== 'ALL') {
      if ((job.environmentKey ?? '').toLowerCase() !== envFilter.value.toLowerCase()) return false;
    }
    if (grantStatusFilter.value !== 'ALL') {
      const owned = isOwnedByTargetUser(job);
      const granted = Boolean(job.id && job.id in selectedGrants.value);
      if (grantStatusFilter.value === 'OWNED' && !owned) return false;
      if (grantStatusFilter.value === 'GRANTED' && (owned || !granted)) return false;
      if (grantStatusFilter.value === 'UNGRANTED' && (owned || granted)) return false;
    }
    return true;
  });
});

/** 当前筛选结果中可供额外授权的作业 ID（排除目标用户本人负责的作业） */
const filteredGrantableIds = computed<string[]>(() =>
  filteredJobs.value
    .filter((job) => Boolean(job.id) && !isOwnedByTargetUser(job))
    .map((job) => job.id as string),
);

const filteredSelectedGrantableIds = computed<string[]>(() =>
  filteredGrantableIds.value.filter((id) => id in selectedGrants.value),
);

const totalSelectedCount = computed(() => Object.keys(selectedGrants.value).length);

const isAllFilteredSelected = computed(
  () =>
    filteredGrantableIds.value.length > 0 &&
    filteredSelectedGrantableIds.value.length === filteredGrantableIds.value.length,
);

const isSomeFilteredSelected = computed(
  () =>
    filteredSelectedGrantableIds.value.length > 0 &&
    filteredSelectedGrantableIds.value.length < filteredGrantableIds.value.length,
);

function resetFilters() {
  keyword.value = '';
  ownerFilter.value = null;
  sourceDsFilter.value = null;
  targetDsFilter.value = null;
  dsOwnershipFilter.value = 'ALL';
  envFilter.value = 'ALL';
  grantStatusFilter.value = 'ALL';
}

function toggleJob(jobId: string, checked: boolean) {
  const next = { ...selectedGrants.value };
  if (checked) {
    next[jobId] = next[jobId] ?? 'ReadOnly';
  } else {
    delete next[jobId];
  }
  selectedGrants.value = next;
}

function updatePermission(jobId: string, permission: SyncJobGrantPermission) {
  if (!(jobId in selectedGrants.value)) return;
  selectedGrants.value = {
    ...selectedGrants.value,
    [jobId]: isTargetViewer.value ? 'ReadOnly' : permission,
  };
}

function selectAllFiltered() {
  if (filteredGrantableIds.value.length === 0) return;
  const next = { ...selectedGrants.value };
  for (const id of filteredGrantableIds.value) {
    if (!(id in next)) {
      next[id] = 'ReadOnly';
    }
  }
  selectedGrants.value = next;
}

function clearFilteredSelection() {
  if (filteredSelectedGrantableIds.value.length === 0) return;
  const next = { ...selectedGrants.value };
  for (const id of filteredSelectedGrantableIds.value) {
    delete next[id];
  }
  selectedGrants.value = next;
}

function handleHeaderToggleAll(checked: boolean) {
  if (checked) selectAllFiltered();
  else clearFilteredSelection();
}

function batchSetFilteredPermission(permission: SyncJobGrantPermission) {
  if (isTargetViewer.value || filteredSelectedGrantableIds.value.length === 0) return;
  const next = { ...selectedGrants.value };
  for (const id of filteredSelectedGrantableIds.value) {
    next[id] = permission;
  }
  selectedGrants.value = next;
  const label = permission === 'Operate' ? '协作运维' : '只读查看';
  message.success(`已将当前筛选中 ${filteredSelectedGrantableIds.value.length} 个已选作业设为「${label}」`);
}

/** 渲染源/目标数据源下拉自定义标签：附带紧凑引擎徽章与公共标记 */
function renderDataSourceOptionLabel(option: SelectOption | SelectGroupOption): VNodeChild {
  if (option.type === 'group') {
    return h('span', { class: 'ds-select-group-label' }, String(option.label ?? ''));
  }
  const typed = option as GroupedDataSourceOption;
  return h('div', { class: 'ds-select-option' }, [
    h(EngineBadge, { engine: typed.engine, compact: true, size: 'small' }),
    h('span', { class: 'ds-select-option__name', title: typed.rawName }, typed.rawName),
    typed.isOwnedByMe && isPublicDataSourceScope(typed.shareScope)
      ? h(NTag, { size: 'tiny', type: 'info', bordered: false }, () => '公共')
      : null,
  ]);
}

/** 渲染表格内单侧数据源列表（首项紧凑呈现，超 1 项折叠为 +N 并提供完整明细 Tooltip） */
function renderDataSourceSide(refs?: readonly JobDataSourceRefResponse[] | null): VNodeChild {
  if (!refs || refs.length === 0) {
    return h('span', { class: 'muted-text' }, '—');
  }
  const first = refs[0];
  const restCount = refs.length - 1;
  const primaryNode = h('span', { class: 'flow-chip' }, [
    h(EngineBadge, { engine: first?.engine, compact: true, size: 'small' }),
    h('span', { class: 'flow-chip__name', title: first?.name || '未命名数据源' }, first?.name || '未命名'),
  ]);

  if (restCount <= 0) {
    return primaryNode;
  }

  return h('span', { class: 'flow-side' }, [
    primaryNode,
    h(
      NTooltip,
      { placement: 'top' },
      {
        trigger: () => h(NTag, { size: 'tiny', bordered: false, class: 'flow-more-tag tabular-nums' }, () => `+${restCount}`),
        default: () =>
          h(
            'div',
            { class: 'flow-tooltip-list' },
            refs.map((item) =>
              h('div', { key: item.id ?? item.name, class: 'flow-tooltip-item' }, [
                h(EngineBadge, { engine: item.engine, compact: true, size: 'small' }),
                h('span', item.name || '未命名数据源'),
                isPublicDataSourceScope(item.shareScope)
                  ? h(NTag, { size: 'tiny', type: 'info', bordered: false }, () => '公共')
                  : null,
              ]),
            ),
          ),
      },
    ),
  ]);
}

const columns = computed<DataTableColumns<SyncJobSummaryResponse>>(() => [
  {
    key: 'select',
    width: 44,
    align: 'center',
    title: () =>
      h(NCheckbox, {
        checked: isAllFilteredSelected.value,
        indeterminate: isSomeFilteredSelected.value,
        disabled: saving.value || filteredGrantableIds.value.length === 0,
        onUpdateChecked: handleHeaderToggleAll,
      }),
    render: (row) => {
      const owned = isOwnedByTargetUser(row);
      const checked = owned || Boolean(row.id && row.id in selectedGrants.value);
      return h(NCheckbox, {
        checked,
        disabled: saving.value || owned,
        onUpdateChecked: (v: boolean) => {
          if (row.id) toggleJob(row.id, v);
        },
      });
    },
  },
  {
    title: '作业名称 & 环境',
    key: 'name',
    minWidth: 220,
    render: (row) => {
      const titleLine = h('div', { class: 'job-cell__title-line' }, [
        h('span', { class: 'job-cell__name', title: row.name || '' }, row.name || '未命名作业'),
        h(EnvTag, { envKey: row.environmentKey }),
      ]);
      const desc = row.description?.trim();
      if (!desc) {
        return titleLine;
      }
      return h(
        NTooltip,
        { placement: 'top-start', style: { maxWidth: '360px' } },
        {
          trigger: () =>
            h('div', { class: 'job-cell' }, [
              titleLine,
              h('div', { class: 'job-cell__desc muted-text' }, desc),
            ]),
          default: () => desc,
        },
      );
    },
  },
  {
    title: '源数据源 → 目标数据源',
    key: 'dataFlow',
    minWidth: 290,
    render: (row) =>
      h('div', { class: 'flow-cell' }, [
        renderDataSourceSide(row.sourceDataSources),
        h(ArrowRight, { size: 13, class: 'flow-arrow' }),
        renderDataSourceSide(row.targetDataSources),
      ]),
  },
  {
    title: '负责人',
    key: 'owner',
    width: 145,
    render: (row) => {
      const display = formatOwnerDisplay(row.ownerDisplayName, row.ownerUsername);
      return h('div', { class: 'owner-cell' }, [
        h('span', { class: 'owner-cell__display', title: display }, display),
        row.ownerUsername
          ? h('span', { class: 'owner-cell__username mono muted-text' }, `@${row.ownerUsername}`)
          : null,
      ]);
    },
  },
  {
    title: '授权档位',
    key: 'permission',
    width: 132,
    align: 'right',
    render: (row) => {
      if (isOwnedByTargetUser(row)) {
        return h(NTag, { size: 'small', type: 'success', bordered: false }, () => '本人负责');
      }
      if (!row.id || !(row.id in selectedGrants.value)) {
        return h('span', { class: 'muted-text grant-unselected' }, '未授权');
      }
      if (isTargetViewer.value) {
        return h(NTag, { size: 'small', bordered: false }, () => '只读查看');
      }
      return h(NSelect, {
        size: 'tiny',
        value: selectedGrants.value[row.id],
        options: permissionOptions,
        disabled: saving.value,
        style: { width: '104px' },
        onUpdateValue: (v: SyncJobGrantPermission) => {
          if (row.id) updatePermission(row.id, v);
        },
      });
    },
  },
]);

async function loadData() {
  const userId = props.user?.id;
  if (!userId) return;
  loading.value = true;
  errorMessage.value = null;
  try {
    const [jobsRes, grantsRes] = await Promise.all([
      apiClient.GET('/api/jobs'),
      apiClient.GET('/api/users/{id}/grants', { params: { path: { id: userId } } }),
    ]);
    if (disposed) return;
    allJobs.value = unwrapApiResponse(jobsRes) ?? [];
    const grants = unwrapApiResponse(grantsRes) ?? [];
    const map: Record<string, SyncJobGrantPermission> = {};
    for (const g of grants) {
      if (g.syncJobId) {
        map[g.syncJobId] = isTargetViewer.value
          ? 'ReadOnly'
          : (g.permission ?? g.effectivePermission ?? 'ReadOnly');
      }
    }
    selectedGrants.value = map;
  } catch (err) {
    if (!disposed) errorMessage.value = extractErrorMessage(err, '加载用户授权作业清单失败');
  } finally {
    if (!disposed) loading.value = false;
  }
}

async function handleSave() {
  const userId = props.user?.id;
  if (!userId) return;
  saving.value = true;
  try {
    const grants = Object.entries(selectedGrants.value).map(([syncJobId, permission]) => ({
      syncJobId,
      permission: isTargetViewer.value ? ('ReadOnly' as const) : permission,
    }));
    await unwrapApiResponse(
      await apiClient.POST('/api/users/{id}/grants/sync', {
        params: { path: { id: userId } },
        body: { grants },
      }),
    );
    if (disposed) return;
    message.success(`已同步「${props.user?.displayName || props.user?.username}」的 ${grants.length} 项作业授权`);
    emit('saved');
    emit('update:show', false);
  } catch (err) {
    if (!disposed) message.error(extractErrorMessage(err, '保存用户作业授权失败'));
  } finally {
    if (!disposed) saving.value = false;
  }
}

onMounted(() => void loadData());
onUnmounted(() => {
  disposed = true;
});
</script>

<template>
  <NModal
    :show="show"
    preset="card"
    :mask-closable="false"
    style="width: 960px; max-width: 96vw"
    @update:show="(v) => { if (!saving) emit('update:show', v); }"
    @after-leave="emit('after-leave')"
  >
    <template #header>
      <div class="grants-header">
        <span class="grants-header__title">授权同步作业 · {{ user?.displayName || user?.username || '' }}</span>
        <span v-if="user?.username" class="mono muted-text grants-header__uname">@{{ user.username }}</span>
        <NTag size="small" :bordered="false" :type="getRoleTagType(user?.role)">
          {{ getRoleLabel(user?.role) }}
        </NTag>
      </div>
    </template>

    <NSpin :show="loading">
      <div class="grants-body">
        <NAlert v-if="errorMessage" type="error" :bordered="false">{{ errorMessage }}</NAlert>
        <div v-else class="grants-role-hint">
          {{
            isTargetViewer
              ? '只读角色（Viewer）勾选的所有作业将自动锁定为「只读查看」，且仅能访问此处勾选的作业与对应运行监控。'
              : '可按数据源归属、负责人与环境精准筛选，为该运维人员分配「只读查看」或「协作运维（启停 / 触发 / 取消）」权限。'
          }}
        </div>

        <!-- 多维组合过滤栏（紧凑两行栅格 + 一键重置） -->
        <div class="grants-filter-panel">
          <div class="grants-filter-row1">
            <NInput
              v-model:value="keyword"
              size="small"
              clearable
              placeholder="搜索作业名称、描述..."
            >
              <template #prefix><Search :size="14" class="muted-text" /></template>
            </NInput>
            <NSelect
              v-model:value="ownerFilter"
              size="small"
              filterable
              clearable
              placeholder="全部负责人"
              :options="ownerOptions"
            />
            <NSelect
              v-model:value="sourceDsFilter"
              size="small"
              filterable
              clearable
              placeholder="全部源数据源"
              :options="sourceDsOptions"
              :render-label="renderDataSourceOptionLabel"
            />
            <NSelect
              v-model:value="targetDsFilter"
              size="small"
              filterable
              clearable
              placeholder="全部目标数据源"
              :options="targetDsOptions"
              :render-label="renderDataSourceOptionLabel"
            />
          </div>

          <div class="grants-filter-row2">
            <div class="grants-filter-row2__left">
              <div class="capsule-group" role="group" aria-label="数据源归属筛选">
                <button
                  v-for="item in dsOwnershipChips"
                  :key="item.value"
                  type="button"
                  class="capsule-btn"
                  :class="{ 'capsule-btn--active': dsOwnershipFilter === item.value }"
                  @click="dsOwnershipFilter = item.value"
                >
                  {{ item.label }}
                </button>
              </div>

              <NSelect
                v-model:value="envFilter"
                size="small"
                :options="envOptions"
                style="width: 112px"
              />

              <div class="capsule-group" role="group" aria-label="授权状态筛选">
                <button
                  v-for="item in grantStatusChips"
                  :key="item.value"
                  type="button"
                  class="capsule-btn"
                  :class="{ 'capsule-btn--active': grantStatusFilter === item.value }"
                  @click="grantStatusFilter = item.value"
                >
                  {{ item.label }}
                </button>
              </div>
            </div>

            <NButton
              size="tiny"
              quaternary
              :disabled="!hasActiveFilters"
              @click="resetFilters"
            >
              <template #icon><RotateCcw :size="12" /></template>
              重置筛选
            </NButton>
          </div>
        </div>

        <!-- 批量操作条 -->
        <div class="grants-batch-bar">
          <div class="grants-batch-bar__stats tabular-nums">
            筛选命中 <strong>{{ filteredJobs.length }}</strong> / 总计 <strong>{{ allJobs.length }}</strong>
            <span class="grants-batch-bar__sep">·</span>
            已额外授权 <strong class="grants-batch-bar__accent">{{ totalSelectedCount }}</strong> 个作业
          </div>

          <NSpace :size="6" align="center" :wrap="true">
            <NButton
              size="tiny"
              secondary
              :disabled="saving || filteredGrantableIds.length === 0 || isAllFilteredSelected"
              @click="selectAllFiltered"
            >
              <template #icon><CheckSquare :size="12" /></template>
              全选当前筛选
            </NButton>
            <NButton
              size="tiny"
              secondary
              :disabled="saving || filteredSelectedGrantableIds.length === 0"
              @click="clearFilteredSelection"
            >
              <template #icon><Square :size="12" /></template>
              取消当前筛选选中
            </NButton>
            <template v-if="!isTargetViewer">
              <NButton
                size="tiny"
                secondary
                :disabled="saving || filteredSelectedGrantableIds.length === 0"
                @click="batchSetFilteredPermission('ReadOnly')"
              >
                已选批量设为只读
              </NButton>
              <NButton
                size="tiny"
                secondary
                type="primary"
                :disabled="saving || filteredSelectedGrantableIds.length === 0"
                @click="batchSetFilteredPermission('Operate')"
              >
                已选批量设为协作运维
              </NButton>
            </template>
          </NSpace>
        </div>

        <!-- 固定表头专业数据表格 -->
        <div class="grants-table-wrap">
          <NDataTable
            :columns="columns"
            :data="filteredJobs"
            :row-key="(row: SyncJobSummaryResponse) => row.id ?? row.name ?? ''"
            :bordered="false"
            :max-height="380"
            :scroll-x="880"
            size="small"
          >
            <template #empty>
              <NEmpty
                size="small"
                :description="hasActiveFilters ? '当前筛选条件下暂无匹配的同步作业' : '系统暂无可授权的同步作业'"
                style="padding: 28px 0"
              >
                <template v-if="hasActiveFilters" #extra>
                  <NButton size="tiny" secondary @click="resetFilters">清空筛选条件</NButton>
                </template>
              </NEmpty>
            </template>
          </NDataTable>
        </div>
      </div>
    </NSpin>

    <template #footer>
      <div class="drawer-footer">
        <span class="muted-text tabular-nums">
          提交后将原子同步该用户的全部额外授权（共 {{ totalSelectedCount }} 个作业，不含本人负责作业）
        </span>
        <div class="drawer-footer-actions">
          <NButton size="small" :disabled="saving" @click="emit('update:show', false)">取消</NButton>
          <NButton size="small" type="primary" :loading="saving" :disabled="loading" @click="handleSave">
            <template #icon><Save :size="14" /></template>
            保存授权
          </NButton>
        </div>
      </div>
    </template>
  </NModal>
</template>

<style scoped>
.grants-header { display: inline-flex; align-items: center; gap: 8px; }
.grants-header__title { font-weight: 600; color: var(--text-primary); }
.grants-header__uname { font-size: 12px; }
.grants-body { display: flex; flex-direction: column; gap: 10px; }

.grants-role-hint {
  padding: 6px 10px;
  font-size: 12px;
  color: var(--text-secondary);
  background-color: var(--color-primary-soft);
  border-left: 3px solid var(--color-primary);
  border-radius: var(--radius-sm);
}

.grants-filter-panel {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 10px 12px;
  background-color: var(--bg-surface-muted);
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
}
.grants-filter-row1 {
  display: grid;
  grid-template-columns: 1.25fr 1fr 1.15fr 1.15fr;
  gap: 8px;
}
.grants-filter-row2 {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  flex-wrap: wrap;
}
.grants-filter-row2__left {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}

.capsule-group {
  display: inline-flex;
  align-items: center;
  padding: 2px;
  background-color: var(--bg-surface);
  border: 1px solid var(--border-color);
  border-radius: var(--radius-sm);
  gap: 2px;
}
.capsule-btn {
  padding: 2px 8px;
  font-size: 11.5px;
  line-height: 1.5;
  color: var(--text-secondary);
  background: transparent;
  border: none;
  border-radius: 3px;
  cursor: pointer;
  white-space: nowrap;
  transition: background-color 0.12s ease, color 0.12s ease;
}
.capsule-btn:hover {
  color: var(--text-primary);
  background-color: var(--bg-hover);
}
.capsule-btn--active {
  color: var(--color-primary);
  background-color: var(--color-primary-soft);
  font-weight: 600;
}

.grants-batch-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  flex-wrap: wrap;
  padding: 6px 10px;
  background-color: var(--bg-surface);
  border: 1px solid var(--border-color);
  border-radius: var(--radius-sm);
}
.grants-batch-bar__stats { font-size: 12px; color: var(--text-secondary); }
.grants-batch-bar__stats strong { color: var(--text-primary); font-weight: 600; }
.grants-batch-bar__accent { color: var(--color-primary) !important; }
.grants-batch-bar__sep { margin: 0 6px; color: var(--border-strong); }

.grants-table-wrap {
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  overflow: hidden;
}

/* 表格内部单元格与下拉选项样式 */
:deep(.job-cell) { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
:deep(.job-cell__title-line) { display: flex; align-items: center; gap: 6px; min-width: 0; }
:deep(.job-cell__name) {
  font-size: 12.5px; font-weight: 600; color: var(--text-primary);
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
:deep(.job-cell__desc) {
  font-size: 11px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 240px;
}

:deep(.flow-cell) { display: flex; align-items: center; gap: 6px; min-width: 0; flex-wrap: nowrap; }
:deep(.flow-side) { display: inline-flex; align-items: center; gap: 4px; min-width: 0; }
:deep(.flow-chip) { display: inline-flex; align-items: center; gap: 4px; min-width: 0; max-width: 150px; }
:deep(.flow-chip__name) {
  font-size: 12px; color: var(--text-primary);
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
:deep(.flow-arrow) { flex-shrink: 0; color: var(--text-muted); }
:deep(.flow-more-tag) { cursor: help; flex-shrink: 0; }

:deep(.owner-cell) { display: flex; flex-direction: column; line-height: 1.3; min-width: 0; }
:deep(.owner-cell__display) {
  font-size: 12px; font-weight: 500; color: var(--text-primary);
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
:deep(.owner-cell__username) { font-size: 11px; }
:deep(.grant-unselected) { font-size: 11.5px; }

@media (max-width: 820px) {
  .grants-filter-row1 { grid-template-columns: repeat(2, minmax(0, 1fr)); }
}
</style>

<style>
/* NSelect 下拉弹层与 NTooltip 挂载于 body，需使用非 scoped 样式保证排版一致 */
.ds-select-group-label {
  font-size: 11.5px;
  font-weight: 600;
  color: var(--text-muted);
}
.ds-select-option {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  max-width: 100%;
}
.ds-select-option__name {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.flow-tooltip-list {
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 2px 0;
}
.flow-tooltip-item {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  white-space: nowrap;
}
</style>
