<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import {
  NAlert,
  NButton,
  NDivider,
  NEmpty,
  NModal,
  NPopconfirm,
  NSelect,
  NSpin,
  NTag,
  type SelectOption,
  useMessage,
} from 'naive-ui';
import { ArrowRightLeft, Plus, Trash2 } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type {
  ShareableUserResponse,
  SyncJobGrantPermission,
  SyncJobGrantResponse,
  SyncJobSummaryResponse,
} from '@/api/types';
import {
  SYNC_JOB_GRANT_PERMISSION_OPTIONS,
  formatOwnerDisplay,
  getGrantPermissionLabel,
  getRoleLabel,
  getRoleTagType,
} from '@/constants/auth';
import { useAuthStore } from '@/stores/auth';

/**
 * 同步作业共享与负责人过户极简弹窗（480px）：
 * - Owner / Admin 可为成员授予「只读查看」或「协作运维」权限，选择 Viewer 时自动锁定「只读查看」；
 * - Admin 额外可在底部一键将作业负责人过户给目标已启用运维或管理员（POST /api/jobs/{id}/transfer-owner）。
 */
const props = defineProps<{
  show: boolean;
  jobId: string;
  jobName?: string | null;
  ownerUserId?: string | null;
  ownerDisplayName?: string | null;
  ownerUsername?: string | null;
}>();

const emit = defineEmits<{
  'update:show': [value: boolean];
  changed: [];
  'owner-transferred': [updated: SyncJobSummaryResponse];
  'after-leave': [];
}>();

const message = useMessage();
const authStore = useAuthStore();
const isAdmin = computed(() => authStore.isAdmin);

const loading = ref(true);
const submittingGrant = ref(false);
const removingUserId = ref<string | null>(null);
const transferring = ref(false);
const errorMessage = ref<string | null>(null);

const grants = ref<SyncJobGrantResponse[]>([]);
const shareableUsers = ref<ShareableUserResponse[]>([]);
const selectedUserId = ref<string | null>(null);
const selectedPermission = ref<SyncJobGrantPermission>('ReadOnly');
const transferTargetUserId = ref<string | null>(null);

let disposed = false;

const permissionOptions = [...SYNC_JOB_GRANT_PERMISSION_OPTIONS];

const currentOwnerLabel = computed(() =>
  formatOwnerDisplay(props.ownerDisplayName, props.ownerUsername),
);

const selectedUser = computed(() =>
  shareableUsers.value.find((u) => u.id && u.id === selectedUserId.value) ?? null,
);

const isSelectedViewer = computed(() => selectedUser.value?.role === 'Viewer');

/** 过滤掉 Admin（天然全权）与当前作业 Owner，同时标注已授权成员 */
const memberSelectOptions = computed<SelectOption[]>(() => {
  const grantedIds = new Set(grants.value.map((g) => g.userId).filter(Boolean));
  return shareableUsers.value
    .filter((u) => Boolean(u.id) && u.role !== 'Admin' && u.id !== props.ownerUserId)
    .map((u) => {
      const name = u.displayName?.trim() ? `${u.displayName} (${u.username})` : (u.username ?? u.id ?? '');
      const roleText = getRoleLabel(u.role);
      const grantedSuffix = grantedIds.has(u.id) ? ' · 已授权' : '';
      return {
        label: `${name} · ${roleText}${grantedSuffix}`,
        value: u.id!,
      };
    });
});

/** 仅 Admin 可见：可接任作业负责人的已启用 Admin / Operator 候选人（排除当前 Owner 与 Viewer） */
const transferOwnerOptions = computed<SelectOption[]>(() =>
  shareableUsers.value
    .filter(
      (u) =>
        Boolean(u.id) &&
        (u.role === 'Admin' || u.role === 'Operator') &&
        u.id !== props.ownerUserId,
    )
    .map((u) => ({
      label: `${u.displayName?.trim() ? `${u.displayName} (${u.username})` : (u.username ?? '')} · ${getRoleLabel(u.role)}`,
      value: u.id!,
    })),
);

// 选中 Viewer 时自动锁定权限为 ReadOnly，符合老板决策 #3 角色防呆护栏。
watch(selectedUser, (next) => {
  if (next?.role === 'Viewer') {
    selectedPermission.value = 'ReadOnly';
  }
});

async function loadData() {
  if (!props.jobId) return;
  loading.value = true;
  errorMessage.value = null;
  try {
    const [grantsRes, usersRes] = await Promise.all([
      apiClient.GET('/api/jobs/{id}/grants', { params: { path: { id: props.jobId } } }),
      apiClient.GET('/api/auth/shareable-users'),
    ]);
    if (disposed) return;
    grants.value = unwrapApiResponse(grantsRes) ?? [];
    shareableUsers.value = unwrapApiResponse(usersRes) ?? [];
  } catch (err) {
    if (!disposed) {
      errorMessage.value = extractErrorMessage(err, '加载共享成员信息失败');
    }
  } finally {
    if (!disposed) loading.value = false;
  }
}

async function handleAddGrant() {
  if (!props.jobId || !selectedUserId.value) return;
  const permission: SyncJobGrantPermission = isSelectedViewer.value ? 'ReadOnly' : selectedPermission.value;
  submittingGrant.value = true;
  try {
    await unwrapApiResponse(
      await apiClient.POST('/api/jobs/{id}/grants', {
        params: { path: { id: props.jobId } },
        body: { userId: selectedUserId.value, permission },
      }),
    );
    if (disposed) return;
    message.success('作业共享权限已保存');
    selectedUserId.value = null;
    selectedPermission.value = 'ReadOnly';
    await loadData();
    emit('changed');
  } catch (err) {
    if (!disposed) message.error(extractErrorMessage(err, '保存作业共享权限失败'));
  } finally {
    if (!disposed) submittingGrant.value = false;
  }
}

async function handleRemoveGrant(grant: SyncJobGrantResponse) {
  if (!props.jobId || !grant.userId) return;
  removingUserId.value = grant.userId;
  try {
    unwrapVoidResponse(
      await apiClient.POST('/api/jobs/{id}/grants/{userId}/delete', {
        params: { path: { id: props.jobId, userId: grant.userId } },
      }),
    );
    if (disposed) return;
    message.success(`已移除「${grant.displayName || grant.username || '该成员'}」的共享访问权限`);
    await loadData();
    emit('changed');
  } catch (err) {
    if (!disposed) message.error(extractErrorMessage(err, '移除共享权限失败'));
  } finally {
    if (!disposed) removingUserId.value = null;
  }
}

async function handleTransferOwner() {
  if (!props.jobId || !transferTargetUserId.value || !isAdmin.value) return;
  transferring.value = true;
  try {
    const updated = unwrapApiResponse(
      await apiClient.POST('/api/jobs/{id}/transfer-owner', {
        params: { path: { id: props.jobId } },
        body: { targetUserId: transferTargetUserId.value },
      }),
    );
    if (disposed) return;
    message.success('作业负责人已过户');
    transferTargetUserId.value = null;
    emit('owner-transferred', updated);
    emit('changed');
    await loadData();
  } catch (err) {
    if (!disposed) message.error(extractErrorMessage(err, '过户作业负责人失败'));
  } finally {
    if (!disposed) transferring.value = false;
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
    :title="`共享作业 · ${jobName || '未命名作业'}`"
    :mask-closable="false"
    style="width: 480px; max-width: 94vw"
    @update:show="(v) => emit('update:show', v)"
    @after-leave="emit('after-leave')"
  >
    <NSpin :show="loading">
      <div class="share-modal-body">
        <NAlert v-if="errorMessage" type="error" :bordered="false">{{ errorMessage }}</NAlert>

        <div class="share-owner-bar">
          <span class="muted-text">当前负责人</span>
          <span class="share-owner-bar__name">{{ currentOwnerLabel }}</span>
        </div>

        <!-- 添加 / 更新成员授权 -->
        <div class="share-add-block">
          <div class="share-add-row">
            <NSelect
              v-model:value="selectedUserId"
              size="small"
              filterable
              clearable
              placeholder="选择要共享的成员..."
              :options="memberSelectOptions"
              :disabled="submittingGrant"
              class="share-add-row__user"
            />
            <NSelect
              v-model:value="selectedPermission"
              size="small"
              :options="permissionOptions"
              :disabled="submittingGrant || !selectedUserId || isSelectedViewer"
              class="share-add-row__perm"
            />
            <NButton
              size="small"
              type="primary"
              :loading="submittingGrant"
              :disabled="!selectedUserId"
              @click="handleAddGrant"
            >
              <template #icon><Plus :size="14" /></template>
              授权
            </NButton>
          </div>
          <span v-if="isSelectedViewer" class="muted-text share-hint">
            只读角色（Viewer）自动锁定为「只读查看」，不可授予协作运维权限
          </span>
        </div>

        <!-- 已授权成员清单 -->
        <div class="share-list-wrap">
          <div class="share-list-head">
            <span class="share-section-label">已授权成员</span>
            <span class="muted-text tabular-nums">{{ grants.length }} 人</span>
          </div>

          <NEmpty
            v-if="!loading && grants.length === 0"
            size="small"
            description="暂未共享给其他成员"
            style="padding: 18px 0"
          />

          <div v-else class="share-list">
            <div v-for="grant in grants" :key="grant.userId" class="share-item">
              <div class="share-item__info">
                <div class="share-item__name-row">
                  <span class="share-item__name">{{ grant.displayName || grant.username || '未知成员' }}</span>
                  <span v-if="grant.username" class="mono muted-text share-item__uname">@{{ grant.username }}</span>
                  <NTag size="tiny" :bordered="false" :type="getRoleTagType(grant.userRole)">
                    {{ getRoleLabel(grant.userRole) }}
                  </NTag>
                </div>
              </div>
              <div class="share-item__right">
                <NTag
                  size="tiny"
                  :bordered="false"
                  :type="(grant.effectivePermission ?? grant.permission) === 'Operate' ? 'info' : 'default'"
                >
                  {{ getGrantPermissionLabel(grant.effectivePermission ?? grant.permission) }}
                </NTag>
                <NButton
                  size="tiny"
                  quaternary
                  type="error"
                  :loading="removingUserId === grant.userId"
                  @click="handleRemoveGrant(grant)"
                >
                  <template #icon><Trash2 :size="12" /></template>
                  移除
                </NButton>
              </div>
            </div>
          </div>
        </div>

        <!-- Admin 专属：作业负责人一键过户 -->
        <template v-if="isAdmin">
          <NDivider style="margin: 4px 0" />
          <div class="share-transfer-block">
            <span class="share-section-label">负责人过户（仅管理员）</span>
            <div class="share-add-row">
              <NSelect
                v-model:value="transferTargetUserId"
                size="small"
                filterable
                clearable
                placeholder="选择接任的运维或管理员..."
                :options="transferOwnerOptions"
                :disabled="transferring"
                class="share-add-row__user"
              />
              <NPopconfirm
                positive-text="确认过户"
                negative-text="取消"
                @positive-click="handleTransferOwner"
              >
                <template #trigger>
                  <NButton
                    size="small"
                    secondary
                    type="warning"
                    :loading="transferring"
                    :disabled="!transferTargetUserId"
                  >
                    <template #icon><ArrowRightLeft :size="13" /></template>
                    过户
                  </NButton>
                </template>
                确定将该作业的负责人变更为所选成员吗？
              </NPopconfirm>
            </div>
          </div>
        </template>
      </div>
    </NSpin>

    <template #footer>
      <div class="drawer-footer">
        <span />
        <NButton size="small" @click="emit('update:show', false)">关闭</NButton>
      </div>
    </template>
  </NModal>
</template>

<style scoped>
.share-modal-body { display: flex; flex-direction: column; gap: 12px; }
.share-owner-bar {
  display: flex; align-items: center; justify-content: space-between;
  padding: 7px 10px; border-radius: var(--radius-sm);
  background: var(--bg-surface-muted); border: 1px solid var(--border-color); font-size: 12px;
}
.share-owner-bar__name { font-weight: 600; color: var(--text-primary); }
.share-add-block { display: flex; flex-direction: column; gap: 6px; }
.share-add-row { display: flex; align-items: center; gap: 8px; }
.share-add-row__user { flex: 1; min-width: 0; }
.share-add-row__perm { width: 108px; flex-shrink: 0; }
.share-hint { font-size: 11px; }
.share-list-wrap { display: flex; flex-direction: column; gap: 8px; }
.share-list-head { display: flex; align-items: center; justify-content: space-between; font-size: 12px; }
.share-section-label { font-size: 12px; font-weight: 600; color: var(--text-secondary); }
.share-list {
  display: flex; flex-direction: column; max-height: 220px; overflow-y: auto;
  border: 1px solid var(--border-color); border-radius: var(--radius-sm);
}
.share-item {
  display: flex; align-items: center; justify-content: space-between; gap: 8px;
  padding: 8px 10px; border-bottom: 1px solid var(--border-color);
}
.share-item:last-child { border-bottom: none; }
.share-item__info { min-width: 0; flex: 1; }
.share-item__name-row { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.share-item__name { font-size: 12.5px; font-weight: 600; color: var(--text-primary); }
.share-item__uname { font-size: 11px; }
.share-item__right { display: inline-flex; align-items: center; gap: 6px; flex-shrink: 0; }
.share-transfer-block { display: flex; flex-direction: column; gap: 8px; }
</style>
