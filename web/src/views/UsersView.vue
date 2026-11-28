<script setup lang="ts">
import { computed, h, onMounted, reactive, ref } from 'vue';
import {
  NAlert,
  NButton,
  NDataTable,
  NEmpty,
  NInput,
  NModal,
  NPopconfirm,
  NSelect,
  NSpace,
  NSwitch,
  NTag,
  NTooltip,
  type DataTableColumns,
  useDialog,
  useMessage,
} from 'naive-ui';
import { ArrowRightLeft, KeyRound, Pencil, Plus, RefreshCw, Search, ShieldCheck, Trash2, Unlock } from 'lucide-vue-next';
import { ApiProblemError, apiClient, extractErrorMessage, unwrapApiResponse, unwrapVoidResponse } from '@/api/client';
import type { AuthUserResponse, UserRole } from '@/api/types';
import { formatDateTime } from '@/composables/useFormatters';
import { USER_ROLE_OPTIONS, getRoleLabel, getRoleTagType } from '@/constants/auth';
import { useAuthStore } from '@/stores/auth';
import UserGrantsModal from '@/components/users/UserGrantsModal.vue';
import TransferAssetsModal from '@/components/users/TransferAssetsModal.vue';

/**
 * 系统用户与三角色权限管理页（/users，仅 Admin 可访问）：
 * 对接 /api/users 全量 GET/POST 端点，支持用户按角色/状态检索、行内启停开关（停用二次确认）、
 * 登录锁定即时解锁、新建/编辑、强制改密重置密码、作业授权与离职资产过户（禁对当前登录自身账号执行禁用/降级/删除）。
 */
const message = useMessage();
const dialog = useDialog();
const authStore = useAuthStore();

type UserStatusFilter = 'ALL' | 'ENABLED' | 'DISABLED' | 'LOCKED';

const users = ref<AuthUserResponse[]>([]);
const loading = ref(false);
const keyword = ref('');
const roleFilter = ref<'ALL' | UserRole>('ALL');
const statusFilter = ref<UserStatusFilter>('ALL');

/** 行内启停与解锁的逐行加载态及停用 Popconfirm 受控锚点 */
const statusLoadingIds = ref<Record<string, boolean>>({});
const unlockLoadingIds = ref<Record<string, boolean>>({});
const disablePopconfirmUserId = ref<string | null>(null);

const roleOptions = [...USER_ROLE_OPTIONS];
const roleFilterOptions = [{ label: '全部角色', value: 'ALL' }, ...USER_ROLE_OPTIONS];
const statusFilterOptions: Array<{ label: string; value: UserStatusFilter }> = [
  { label: '全部状态', value: 'ALL' },
  { label: '已启用', value: 'ENABLED' },
  { label: '已停用', value: 'DISABLED' },
  { label: '已锁定', value: 'LOCKED' },
];

// 新建用户弹窗状态
const createShow = ref(false);
const creating = ref(false);
const createErr = ref<string | null>(null);
const createForm = reactive({
  username: '',
  displayName: '',
  password: '',
  confirmPassword: '',
  role: 'Operator' as UserRole,
  mustChangePassword: true,
});

// 编辑用户弹窗状态
const editShow = ref(false);
const editing = ref(false);
const editErr = ref<string | null>(null);
const editingUser = ref<AuthUserResponse | null>(null);
const editForm = reactive({
  displayName: '',
  role: 'Operator' as UserRole,
  isEnabled: true,
});

// 重置密码弹窗状态
const resetShow = ref(false);
const resetting = ref(false);
const resetErr = ref<string | null>(null);
const resettingUser = ref<AuthUserResponse | null>(null);
const resetForm = reactive({
  newPassword: '',
  confirmPassword: '',
  mustChangePassword: true,
});

// 授权作业弹窗独立实例状态
const grantsModalShow = ref(false);
const grantsModalMounted = ref(false);
const grantsModalKey = ref(0);
const grantingUser = ref<AuthUserResponse | null>(null);

// 过户资产弹窗独立实例状态
const transferModalShow = ref(false);
const transferModalMounted = ref(false);
const transferModalKey = ref(0);
const transferringUser = ref<AuthUserResponse | null>(null);

function openGrantsModal(row: AuthUserResponse) {
  if (!row.id || row.role === 'Admin') return;
  grantingUser.value = row;
  grantsModalKey.value += 1;
  grantsModalMounted.value = true;
  grantsModalShow.value = true;
}

function handleGrantsModalAfterLeave() {
  if (!grantsModalShow.value) {
    grantsModalMounted.value = false;
    grantingUser.value = null;
  }
}

function openTransferModal(row: AuthUserResponse) {
  if (!row.id || (row.role !== 'Admin' && row.role !== 'Operator')) return;
  transferringUser.value = row;
  transferModalKey.value += 1;
  transferModalMounted.value = true;
  transferModalShow.value = true;
}

function handleTransferModalAfterLeave() {
  if (!transferModalShow.value) {
    transferModalMounted.value = false;
    transferringUser.value = null;
  }
}

const isSelf = (row?: AuthUserResponse | null) =>
  Boolean(row?.id && authStore.user?.id && row.id === authStore.user.id);

const filteredUsers = computed(() => {
  const kw = keyword.value.trim().toLowerCase();
  return users.value.filter((u) => {
    if (roleFilter.value !== 'ALL' && u.role !== roleFilter.value) return false;
    if (statusFilter.value === 'ENABLED' && u.isEnabled === false) return false;
    if (statusFilter.value === 'DISABLED' && u.isEnabled !== false) return false;
    if (statusFilter.value === 'LOCKED' && u.isLockedOut !== true) return false;
    if (!kw) return true;
    return (
      (u.username ?? '').toLowerCase().includes(kw) ||
      (u.displayName ?? '').toLowerCase().includes(kw)
    );
  });
});

/** 原地合并单行更新后的用户状态，避免行内启停/解锁触发整表重载闪烁 */
function patchUserRow(updated: AuthUserResponse) {
  if (!updated.id) return;
  const idx = users.value.findIndex((u) => u.id === updated.id);
  if (idx >= 0) {
    users.value[idx] = updated;
  }
  if (isSelf(updated) && authStore.user) {
    authStore.user = updated;
  }
}

/** 行内调用 POST /api/users/{id}/status 切换账号启用/停用状态 */
async function submitUserStatus(row: AuthUserResponse, isEnabled: boolean) {
  const userId = row.id;
  if (!userId || isSelf(row)) return;
  disablePopconfirmUserId.value = null;
  statusLoadingIds.value = { ...statusLoadingIds.value, [userId]: true };
  try {
    const updated = unwrapApiResponse(
      await apiClient.POST('/api/users/{id}/status', {
        params: { path: { id: userId } },
        body: { isEnabled },
      }),
    );
    patchUserRow(updated);
    const label = row.username || row.displayName || '';
    message.success(
      isEnabled
        ? `已启用账号「${label}」`
        : `已停用账号「${label}」，其活跃会话已强制下线`,
    );
  } catch (err) {
    message.error(extractErrorMessage(err, isEnabled ? '启用账号失败' : '停用账号失败'));
  } finally {
    const next = { ...statusLoadingIds.value };
    delete next[userId];
    statusLoadingIds.value = next;
  }
}

/** 行内调用 POST /api/users/{id}/unlock 立即解除登录频控锁定 */
async function handleUnlockUser(row: AuthUserResponse) {
  const userId = row.id;
  if (!userId) return;
  unlockLoadingIds.value = { ...unlockLoadingIds.value, [userId]: true };
  try {
    const updated = unwrapApiResponse(
      await apiClient.POST('/api/users/{id}/unlock', {
        params: { path: { id: userId } },
      }),
    );
    patchUserRow(updated);
    message.success(`已解锁账号「${row.username || row.displayName || ''}」`);
  } catch (err) {
    message.error(extractErrorMessage(err, '解锁账号失败'));
  } finally {
    const next = { ...unlockLoadingIds.value };
    delete next[userId];
    unlockLoadingIds.value = next;
  }
}

async function loadUsers() {
  loading.value = true;
  try {
    users.value = unwrapApiResponse(await apiClient.GET('/api/users')) ?? [];
  } catch (err) {
    message.error(extractErrorMessage(err, '加载用户列表失败'));
  } finally {
    loading.value = false;
  }
}

function openCreateModal() {
  Object.assign(createForm, {
    username: '',
    displayName: '',
    password: '',
    confirmPassword: '',
    role: 'Operator' as UserRole,
    mustChangePassword: true,
  });
  createErr.value = null;
  createShow.value = true;
}

async function submitCreate() {
  createErr.value = null;
  const username = createForm.username.trim();
  if (!username) {
    createErr.value = '请输入用户名';
    return;
  }
  if (createForm.password.length < 8) {
    createErr.value = '初始密码长度不能少于 8 位';
    return;
  }
  if (createForm.password !== createForm.confirmPassword) {
    createErr.value = '两次输入的密码不一致';
    return;
  }

  creating.value = true;
  try {
    await unwrapApiResponse(
      await apiClient.POST('/api/users', {
        body: {
          username,
          displayName: createForm.displayName.trim() || null,
          password: createForm.password,
          role: createForm.role,
          mustChangePassword: createForm.mustChangePassword,
        },
      }),
    );
    message.success(`已创建用户「${username}」`);
    createShow.value = false;
    await loadUsers();
  } catch (err) {
    createErr.value = extractErrorMessage(err, '创建用户失败');
  } finally {
    creating.value = false;
  }
}

function openEditModal(row: AuthUserResponse) {
  editingUser.value = row;
  Object.assign(editForm, {
    displayName: row.displayName ?? '',
    role: (row.role ?? 'Viewer') as UserRole,
    isEnabled: row.isEnabled !== false,
  });
  editErr.value = null;
  editShow.value = true;
}

async function submitEdit() {
  const target = editingUser.value;
  if (!target?.id) return;
  editErr.value = null;
  const displayName = editForm.displayName.trim();
  if (!displayName) {
    editErr.value = '显示名称不能为空';
    return;
  }

  editing.value = true;
  try {
    const updated = unwrapApiResponse(
      await apiClient.POST('/api/users/{id}/update', {
        params: { path: { id: target.id } },
        body: {
          displayName,
          role: editForm.role,
          isEnabled: editForm.isEnabled,
        },
      }),
    );
    if (isSelf(target) && authStore.user) {
      authStore.user = updated;
    }
    message.success(`已更新用户「${target.username ?? displayName}」`);
    editShow.value = false;
    await loadUsers();
  } catch (err) {
    editErr.value = extractErrorMessage(err, '更新用户信息失败');
  } finally {
    editing.value = false;
  }
}

function openResetModal(row: AuthUserResponse) {
  resettingUser.value = row;
  Object.assign(resetForm, {
    newPassword: '',
    confirmPassword: '',
    mustChangePassword: true,
  });
  resetErr.value = null;
  resetShow.value = true;
}

async function submitResetPassword() {
  const target = resettingUser.value;
  if (!target?.id) return;
  resetErr.value = null;
  if (resetForm.newPassword.length < 8) {
    resetErr.value = '新密码长度不能少于 8 位';
    return;
  }
  if (resetForm.newPassword !== resetForm.confirmPassword) {
    resetErr.value = '两次输入的新密码不一致';
    return;
  }

  resetting.value = true;
  try {
    unwrapVoidResponse(
      await apiClient.POST('/api/users/{id}/reset-password', {
        params: { path: { id: target.id } },
        body: {
          newPassword: resetForm.newPassword,
          mustChangePassword: resetForm.mustChangePassword,
        },
      }),
    );
    message.success(`已重置用户「${target.username ?? ''}」的密码`);
    resetShow.value = false;
    await loadUsers();
  } catch (err) {
    resetErr.value = extractErrorMessage(err, '重置密码失败');
  } finally {
    resetting.value = false;
  }
}

function confirmDelete(row: AuthUserResponse) {
  if (!row.id || isSelf(row)) return;
  const targetId = row.id;
  dialog.warning({
    title: `删除用户「${row.username ?? ''}」`,
    content: '删除后该用户的所有活跃会话将立即失效且不可恢复（后端同样保护系统最后一个管理员账号）。确认删除吗？',
    positiveText: '确认删除',
    negativeText: '取消',
    onPositiveClick: async () => {
      try {
        unwrapVoidResponse(
          await apiClient.POST('/api/users/{id}/delete', { params: { path: { id: targetId } } }),
        );
        message.success(`已删除用户「${row.username ?? ''}」`);
        await loadUsers();
      } catch (err) {
        if (err instanceof ApiProblemError && err.status === 409 && (row.role === 'Operator' || row.role === 'Admin')) {
          message.warning(`${extractErrorMessage(err, '该用户仍持有数据源或同步作业')}，请先点击「过户资产」完成离职交接`, {
            duration: 6500,
          });
        } else {
          message.error(extractErrorMessage(err, '删除用户失败'));
        }
      }
    },
  });
}

const columns = computed<DataTableColumns<AuthUserResponse>>(() => [
  {
    title: '用户名',
    key: 'username',
    minWidth: 150,
    render: (row) =>
      h('div', { class: 'user-cell' }, [
        h('span', { class: 'mono user-cell__name' }, row.username ?? '—'),
        isSelf(row)
          ? h(NTag, { size: 'tiny', type: 'info', bordered: false }, () => '当前账号')
          : null,
      ]),
  },
  {
    title: '显示名称',
    key: 'displayName',
    minWidth: 140,
    ellipsis: { tooltip: true },
    render: (row) => h('span', row.displayName || '—'),
  },
  {
    title: '角色',
    key: 'role',
    width: 100,
    render: (row) =>
      h(
        NTag,
        { size: 'small', type: getRoleTagType(row.role), bordered: false },
        () => getRoleLabel(row.role),
      ),
  },
  {
    title: '状态',
    key: 'isEnabled',
    width: 248,
    render: (row) => {
      const self = isSelf(row);
      const userId = row.id ?? '';
      const enabled = row.isEnabled !== false;
      const statusBusy = Boolean(userId && statusLoadingIds.value[userId]);
      const unlockBusy = Boolean(userId && unlockLoadingIds.value[userId]);

      const switchNode = h(
        NSwitch,
        {
          size: 'small',
          value: enabled,
          loading: statusBusy,
          disabled: self,
          onUpdateValue: (nextVal: boolean) => {
            if (!userId || self || statusBusy) return;
            if (!nextVal) {
              // 停用操作需经 NPopconfirm 二次确认，避免误点踢出在线运维成员。
              disablePopconfirmUserId.value = userId;
            } else {
              void submitUserStatus(row, true);
            }
          },
        },
        {
          checked: () => '启用',
          unchecked: () => '停用',
        },
      );

      // 自身账号附带禁用提示 Tooltip；可停用的已启用账号包裹受控 NPopconfirm
      const statusControl = self
        ? h(
            NTooltip,
            { placement: 'top' },
            {
              trigger: () => switchNode,
              default: () => '禁止停用当前登录账号',
            },
          )
        : enabled
          ? h(
              NPopconfirm,
              {
                show: disablePopconfirmUserId.value === userId,
                positiveText: '确认停用',
                negativeText: '取消',
                positiveButtonProps: { type: 'error', size: 'tiny' },
                negativeButtonProps: { size: 'tiny' },
                onPositiveClick: () => submitUserStatus(row, false),
                onNegativeClick: () => {
                  if (disablePopconfirmUserId.value === userId) disablePopconfirmUserId.value = null;
                },
                onClickoutside: () => {
                  if (disablePopconfirmUserId.value === userId) disablePopconfirmUserId.value = null;
                },
              },
              {
                trigger: () => switchNode,
                default: () => '停用后将立即强制该账号下线并禁止登录（不影响其名下定时作业），确认停用吗？',
              },
            )
          : switchNode;

      const lockoutTooltip = row.lockoutEndUtc
        ? `锁定至 ${formatDateTime(row.lockoutEndUtc)}（连续登录失败触发）`
        : '账号因连续登录失败被临时锁定';

      return h(NSpace, { size: 6, align: 'center', wrap: false }, () => [
        statusControl,
        row.isLockedOut === true
          ? h(
              NTooltip,
              { placement: 'top' },
              {
                trigger: () =>
                  h(NTag, { size: 'tiny', type: 'error', bordered: false }, () => '已锁定'),
                default: () => lockoutTooltip,
              },
            )
          : null,
        row.isLockedOut === true
          ? h(
              NButton,
              {
                size: 'tiny',
                secondary: true,
                type: 'warning',
                loading: unlockBusy,
                onClick: () => void handleUnlockUser(row),
              },
              { icon: () => h(Unlock, { size: 12 }), default: () => '解锁' },
            )
          : null,
        row.mustChangePassword
          ? h(NTag, { size: 'tiny', type: 'warning', bordered: false }, () => '待改密')
          : null,
      ]);
    },
  },
  {
    title: '上次登录时间',
    key: 'lastLoginAtUtc',
    width: 170,
    render: (row) =>
      h('span', { class: 'mono tabular-nums muted-text' }, formatDateTime(row.lastLoginAtUtc, '从未登录')),
  },
  {
    title: '创建时间',
    key: 'createdAtUtc',
    width: 170,
    render: (row) =>
      h('span', { class: 'mono tabular-nums muted-text' }, formatDateTime(row.createdAtUtc)),
  },
  {
    title: '操作',
    key: 'actions',
    width: 396,
    fixed: 'right',
    render: (row) => {
      const self = isSelf(row);
      const canGrantJobs = row.role !== 'Admin';
      const canTransferAssets = row.role === 'Admin' || row.role === 'Operator';
      return h(NSpace, { size: 2, align: 'center', wrap: false }, () => [
        canGrantJobs
          ? h(
              NButton,
              { size: 'tiny', quaternary: true, type: 'primary', onClick: () => openGrantsModal(row) },
              { icon: () => h(ShieldCheck, { size: 12 }), default: () => '授权作业' },
            )
          : null,
        canTransferAssets
          ? h(
              NButton,
              { size: 'tiny', quaternary: true, type: 'warning', onClick: () => openTransferModal(row) },
              { icon: () => h(ArrowRightLeft, { size: 12 }), default: () => '过户资产' },
            )
          : null,
        h(
          NButton,
          { size: 'tiny', quaternary: true, onClick: () => openEditModal(row) },
          { icon: () => h(Pencil, { size: 12 }), default: () => '编辑' },
        ),
        h(
          NButton,
          { size: 'tiny', quaternary: true, onClick: () => openResetModal(row) },
          { icon: () => h(KeyRound, { size: 12 }), default: () => '重置密码' },
        ),
        h(
          NTooltip,
          { disabled: !self },
          {
            trigger: () =>
              h(
                NButton,
                {
                  size: 'tiny',
                  quaternary: true,
                  type: 'error',
                  disabled: self,
                  onClick: () => confirmDelete(row),
                },
                { icon: () => h(Trash2, { size: 12 }), default: () => '删除' },
              ),
            default: () => '禁止删除当前登录账号',
          },
        ),
      ]);
    },
  },
]);

onMounted(() => void loadUsers());
</script>

<template>
  <div class="page-container">
    <div class="page-toolbar">
      <div class="page-toolbar-group">
        <NInput
          v-model:value="keyword"
          size="small"
          clearable
          placeholder="搜索用户名或显示名称..."
          style="width: 220px"
        >
          <template #prefix><Search :size="14" class="muted-text" /></template>
        </NInput>
        <NSelect
          v-model:value="roleFilter"
          size="small"
          :options="roleFilterOptions"
          style="width: 150px"
        />
        <NSelect
          v-model:value="statusFilter"
          size="small"
          :options="statusFilterOptions"
          style="width: 132px"
        />
        <NButton size="small" secondary :loading="loading" @click="loadUsers">
          <template #icon><RefreshCw :size="14" /></template>
          刷新
        </NButton>
      </div>

      <div class="page-toolbar-group">
        <NButton size="small" type="primary" @click="openCreateModal">
          <template #icon><Plus :size="15" /></template>
          新建用户
        </NButton>
      </div>
    </div>

    <div class="surface-card users-table-card">
      <NDataTable
        :columns="columns"
        :data="filteredUsers"
        :loading="loading"
        :row-key="(row: AuthUserResponse) => row.id ?? row.username ?? ''"
        :bordered="false"
        :scroll-x="1340"
        size="small"
      >
        <template #empty>
          <NEmpty description="暂无匹配的系统用户" size="small" style="padding: 28px 0" />
        </template>
      </NDataTable>
    </div>

    <!-- 新建用户弹窗 -->
    <NModal
      v-model:show="createShow"
      preset="card"
      title="新建系统用户"
      :mask-closable="false"
      style="width: 460px; max-width: 92vw"
    >
      <form class="modal-form" @submit.prevent="submitCreate">
        <NAlert v-if="createErr" type="error" :bordered="false">{{ createErr }}</NAlert>
        <div class="modal-field">
          <label>用户名 *</label>
          <NInput v-model:value="createForm.username" class="mono" placeholder="例如：ops_zhang" :disabled="creating" />
        </div>
        <div class="modal-field">
          <label>显示名称</label>
          <NInput v-model:value="createForm.displayName" placeholder="例如：运维工程师" :disabled="creating" />
        </div>
        <div class="modal-field">
          <label>角色 *</label>
          <NSelect v-model:value="createForm.role" :options="roleOptions" :disabled="creating" />
        </div>
        <div class="modal-field">
          <label>初始密码 *（至少 8 位）</label>
          <NInput v-model:value="createForm.password" type="password" show-password-on="click" placeholder="请输入不少于 8 位的密码" :disabled="creating" />
        </div>
        <div class="modal-field">
          <label>确认密码 *</label>
          <NInput v-model:value="createForm.confirmPassword" type="password" show-password-on="click" placeholder="请再次输入密码" :disabled="creating" />
        </div>
        <label class="modal-switch-row">
          <NSwitch v-model:value="createForm.mustChangePassword" size="small" :disabled="creating" />
          <span>要求用户首次登录时强制修改密码</span>
        </label>
        <div class="drawer-footer">
          <div class="drawer-footer-actions">
            <NButton size="small" :disabled="creating" @click="createShow = false">取消</NButton>
            <NButton size="small" type="primary" attr-type="submit" :loading="creating">创建用户</NButton>
          </div>
        </div>
      </form>
    </NModal>

    <!-- 编辑用户弹窗 -->
    <NModal
      v-model:show="editShow"
      preset="card"
      :title="`编辑用户 · ${editingUser?.username ?? ''}`"
      :mask-closable="false"
      style="width: 440px; max-width: 92vw"
    >
      <form class="modal-form" @submit.prevent="submitEdit">
        <NAlert v-if="editErr" type="error" :bordered="false">{{ editErr }}</NAlert>
        <NAlert v-if="isSelf(editingUser)" type="info" :bordered="false">
          当前正在编辑您自己的账号：为防止误锁系统，禁止禁用自身或变更自身角色。
        </NAlert>
        <div class="modal-field">
          <label>显示名称 *</label>
          <NInput v-model:value="editForm.displayName" placeholder="请输入显示名称" :disabled="editing" />
        </div>
        <div class="modal-field">
          <label>角色 *</label>
          <NSelect
            v-model:value="editForm.role"
            :options="roleOptions"
            :disabled="editing || isSelf(editingUser)"
          />
        </div>
        <label class="modal-switch-row">
          <NSwitch v-model:value="editForm.isEnabled" size="small" :disabled="editing || isSelf(editingUser)" />
          <span>启用该账号（禁用后将立即阻断其访问）</span>
        </label>
        <div class="drawer-footer">
          <div class="drawer-footer-actions">
            <NButton size="small" :disabled="editing" @click="editShow = false">取消</NButton>
            <NButton size="small" type="primary" attr-type="submit" :loading="editing">保存修改</NButton>
          </div>
        </div>
      </form>
    </NModal>

    <!-- 重置密码弹窗 -->
    <NModal
      v-model:show="resetShow"
      preset="card"
      :title="`重置密码 · ${resettingUser?.username ?? ''}`"
      :mask-closable="false"
      style="width: 440px; max-width: 92vw"
    >
      <form class="modal-form" @submit.prevent="submitResetPassword">
        <NAlert v-if="resetErr" type="error" :bordered="false">{{ resetErr }}</NAlert>
        <NAlert type="warning" :bordered="false">
          重置密码后，该用户所有既有活跃会话将被立即吊销，需使用新密码重新登录。
        </NAlert>
        <div class="modal-field">
          <label>新密码 *（至少 8 位）</label>
          <NInput v-model:value="resetForm.newPassword" type="password" show-password-on="click" placeholder="请输入不少于 8 位的新密码" :disabled="resetting" />
        </div>
        <div class="modal-field">
          <label>确认新密码 *</label>
          <NInput v-model:value="resetForm.confirmPassword" type="password" show-password-on="click" placeholder="请再次输入新密码" :disabled="resetting" />
        </div>
        <label class="modal-switch-row">
          <NSwitch v-model:value="resetForm.mustChangePassword" size="small" :disabled="resetting" />
          <span>要求该用户下次登录时强制修改密码</span>
        </label>
        <div class="drawer-footer">
          <div class="drawer-footer-actions">
            <NButton size="small" :disabled="resetting" @click="resetShow = false">取消</NButton>
            <NButton size="small" type="primary" attr-type="submit" :loading="resetting">确认重置</NButton>
          </div>
        </div>
      </form>
    </NModal>

    <UserGrantsModal
      v-if="grantsModalMounted && grantingUser"
      :key="grantsModalKey"
      v-model:show="grantsModalShow"
      :user="grantingUser"
      @after-leave="handleGrantsModalAfterLeave"
    />

    <TransferAssetsModal
      v-if="transferModalMounted && transferringUser"
      :key="transferModalKey"
      v-model:show="transferModalShow"
      :source-user="transferringUser"
      :all-users="users"
      @transferred="() => void loadUsers()"
      @after-leave="handleTransferModalAfterLeave"
    />
  </div>
</template>

<style scoped>
.users-table-card { overflow: hidden; }
.user-cell { display: inline-flex; align-items: center; gap: 6px; }
.user-cell__name { font-weight: 600; color: var(--text-primary); }
.modal-form { display: flex; flex-direction: column; gap: 14px; }
.modal-field { display: flex; flex-direction: column; gap: 6px; }
.modal-field label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.modal-switch-row { display: inline-flex; align-items: center; gap: 8px; font-size: 12.5px; color: var(--text-primary); cursor: pointer; }
</style>
