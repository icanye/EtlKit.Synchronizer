<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue';
import {
  NAlert,
  NButton,
  NCheckbox,
  NEmpty,
  NInput,
  NModal,
  NSelect,
  NSpin,
  NTag,
  useMessage,
} from 'naive-ui';
import { Save, Search } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  AuthUserResponse,
  SyncJobGrantPermission,
  SyncJobSummaryResponse,
} from '@/api/types';
import {
  SYNC_JOB_GRANT_PERMISSION_OPTIONS,
  formatOwnerDisplay,
  getRoleLabel,
  getRoleTagType,
} from '@/constants/auth';
import EnvTag from '@/components/common/EnvTag.vue';

/**
 * 用户侧批量授权作业弹窗（480px，仅 Admin 在 /users 打开）：
 * 加载全站同步作业与目标用户当前已获授权清单，支持搜索勾选并调用 POST /api/users/{id}/grants/sync 全量同步；
 * 当目标用户为 Viewer 时自动锁定权限档位为 ReadOnly（只读查看），Operator 可自由切换 ReadOnly / Operate。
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

const loading = ref(true);
const saving = ref(false);
const errorMessage = ref<string | null>(null);
const keyword = ref('');
const allJobs = ref<SyncJobSummaryResponse[]>([]);
/** 选中的作业 ID -> 授权档位映射（不含用户本人作为 Owner 拥有的作业） */
const selectedGrants = ref<Record<string, SyncJobGrantPermission>>({});

let disposed = false;

const isTargetViewer = computed(() => props.user?.role === 'Viewer');
const permissionOptions = [...SYNC_JOB_GRANT_PERMISSION_OPTIONS];

const isOwnedByTargetUser = (job: SyncJobSummaryResponse) =>
  Boolean(props.user?.id && job.ownerUserId && job.ownerUserId === props.user.id);

const filteredJobs = computed(() => {
  const q = keyword.value.trim().toLowerCase();
  if (!q) return allJobs.value;
  return allJobs.value.filter(
    (j) =>
      (j.name ?? '').toLowerCase().includes(q) ||
      (j.environmentKey ?? '').toLowerCase().includes(q) ||
      (j.ownerDisplayName ?? '').toLowerCase().includes(q) ||
      (j.ownerUsername ?? '').toLowerCase().includes(q),
  );
});

const selectedCount = computed(() => Object.keys(selectedGrants.value).length);

function toggleJob(jobId: string, checked: boolean) {
  const next = { ...selectedGrants.value };
  if (checked) {
    next[jobId] = 'ReadOnly';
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
    style="width: 520px; max-width: 94vw"
    @update:show="(v) => { if (!saving) emit('update:show', v); }"
    @after-leave="emit('after-leave')"
  >
    <template #header>
      <div class="grants-header">
        <span>授权同步作业 · {{ user?.displayName || user?.username || '' }}</span>
        <NTag size="small" :bordered="false" :type="getRoleTagType(user?.role)">
          {{ getRoleLabel(user?.role) }}
        </NTag>
      </div>
    </template>

    <NSpin :show="loading">
      <div class="grants-body">
        <NAlert v-if="errorMessage" type="error" :bordered="false">{{ errorMessage }}</NAlert>
        <NAlert v-else-if="isTargetViewer" type="info" :bordered="false">
          只读角色（Viewer）勾选的所有作业将自动锁定为「只读查看」，且仅能看到此处勾选的作业及其运行监控。
        </NAlert>
        <NAlert v-else type="info" :bordered="false">
          可为该运维人员分配其他成员作业的「只读查看」或「协作运维（可启停/触发/取消）」权限。
        </NAlert>

        <NInput v-model:value="keyword" size="small" clearable placeholder="搜索作业名称、环境或负责人...">
          <template #prefix><Search :size="14" class="muted-text" /></template>
        </NInput>

        <div class="grants-list">
          <NEmpty
            v-if="!loading && filteredJobs.length === 0"
            size="small"
            description="暂无匹配的同步作业"
            style="padding: 24px 0"
          />

          <div v-for="job in filteredJobs" :key="job.id" class="grants-row">
            <div class="grants-row__left">
              <NCheckbox
                :checked="isOwnedByTargetUser(job) || Boolean(job.id && job.id in selectedGrants)"
                :disabled="saving || isOwnedByTargetUser(job)"
                @update:checked="(v) => job.id && toggleJob(job.id, v)"
              />
              <div class="grants-row__info">
                <div class="grants-row__title-line">
                  <span class="grants-row__name" :title="job.name">{{ job.name || '未命名作业' }}</span>
                  <EnvTag :env-key="job.environmentKey" />
                </div>
                <span class="muted-text grants-row__owner">
                  负责人：{{ formatOwnerDisplay(job.ownerDisplayName, job.ownerUsername) }}
                </span>
              </div>
            </div>

            <div class="grants-row__right">
              <NTag v-if="isOwnedByTargetUser(job)" size="tiny" type="success" :bordered="false">
                负责人
              </NTag>
              <template v-else-if="job.id && job.id in selectedGrants">
                <NTag v-if="isTargetViewer" size="tiny" :bordered="false">只读查看</NTag>
                <NSelect
                  v-else
                  size="tiny"
                  :value="selectedGrants[job.id]"
                  :options="permissionOptions"
                  :disabled="saving"
                  style="width: 100px"
                  @update:value="(v: SyncJobGrantPermission) => job.id && updatePermission(job.id, v)"
                />
              </template>
            </div>
          </div>
        </div>
      </div>
    </NSpin>

    <template #footer>
      <div class="drawer-footer">
        <span class="muted-text tabular-nums">已额外授权 {{ selectedCount }} 个作业</span>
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
.grants-body { display: flex; flex-direction: column; gap: 10px; }
.grants-list {
  display: flex; flex-direction: column; max-height: 310px; overflow-y: auto;
  border: 1px solid var(--border-color); border-radius: var(--radius-sm);
}
.grants-row {
  display: flex; align-items: center; justify-content: space-between; gap: 10px;
  padding: 8px 10px; border-bottom: 1px solid var(--border-color);
}
.grants-row:last-child { border-bottom: none; }
.grants-row__left { display: flex; align-items: center; gap: 8px; min-width: 0; flex: 1; }
.grants-row__info { display: flex; flex-direction: column; gap: 2px; min-width: 0; flex: 1; }
.grants-row__title-line { display: flex; align-items: center; gap: 6px; min-width: 0; }
.grants-row__name { font-size: 12.5px; font-weight: 600; color: var(--text-primary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.grants-row__owner { font-size: 11px; }
.grants-row__right { flex-shrink: 0; }
</style>
