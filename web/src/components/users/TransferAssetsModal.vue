<script setup lang="ts">
import { computed, ref } from 'vue';
import { NAlert, NButton, NModal, NSelect, type SelectOption, useMessage } from 'naive-ui';
import { ArrowRightLeft } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type { AuthUserResponse, TransferAssetsResponse } from '@/api/types';
import { getRoleLabel } from '@/constants/auth';

/**
 * 离职资产一键过户弹窗（460px，仅 Admin 在 /users 打开）：
 * 将指定 Operator / Admin 名下的全部数据源与同步作业过户给已启用的接任 Admin / Operator，
 * 配合删除用户 409 提示形成完整的离职交接闭环。
 */
const props = defineProps<{
  show: boolean;
  sourceUser: AuthUserResponse | null;
  allUsers: AuthUserResponse[];
}>();

const emit = defineEmits<{
  'update:show': [value: boolean];
  transferred: [result: TransferAssetsResponse];
  'after-leave': [];
}>();

const message = useMessage();

const targetUserId = ref<string | null>(null);
const transferring = ref(false);
const errorMessage = ref<string | null>(null);

const sourceLabel = computed(() => {
  const u = props.sourceUser;
  if (!u) return '';
  return u.displayName?.trim() ? `${u.displayName} (${u.username})` : (u.username ?? '');
});

/** 仅允许过户给已启用的其他 Admin / Operator 账号 */
const targetOptions = computed<SelectOption[]>(() =>
  props.allUsers
    .filter(
      (u) =>
        Boolean(u.id) &&
        u.id !== props.sourceUser?.id &&
        u.isEnabled !== false &&
        (u.role === 'Admin' || u.role === 'Operator'),
    )
    .map((u) => ({
      label: `${u.displayName?.trim() ? `${u.displayName} (${u.username})` : (u.username ?? '')} · ${getRoleLabel(u.role)}`,
      value: u.id!,
    })),
);

async function handleTransfer() {
  const sourceId = props.sourceUser?.id;
  if (!sourceId || !targetUserId.value) return;
  errorMessage.value = null;
  transferring.value = true;
  try {
    const result = unwrapApiResponse(
      await apiClient.POST('/api/users/{id}/transfer-assets', {
        params: { path: { id: sourceId } },
        body: { targetUserId: targetUserId.value },
      }),
    );
    const dsCount = result.transferredDataSources ?? 0;
    const jobCount = result.transferredJobs ?? 0;
    message.success(`资产过户完成：已转移 ${dsCount} 个数据源与 ${jobCount} 个同步作业`, {
      duration: 5000,
    });
    emit('transferred', result);
    emit('update:show', false);
  } catch (err) {
    errorMessage.value = extractErrorMessage(err, '过户用户资产失败');
  } finally {
    transferring.value = false;
  }
}
</script>

<template>
  <NModal
    :show="show"
    preset="card"
    :title="`过户名下资产 · ${sourceUser?.username ?? ''}`"
    :mask-closable="false"
    style="width: 460px; max-width: 94vw"
    @update:show="(v) => { if (!transferring) emit('update:show', v); }"
    @after-leave="emit('after-leave')"
  >
    <div class="transfer-body">
      <NAlert v-if="errorMessage" type="error" :bordered="false">{{ errorMessage }}</NAlert>

      <NAlert type="warning" :bordered="false">
        将「{{ sourceLabel }}」名下的<strong>全部数据源</strong>与<strong>全部同步作业</strong>一次性过户给接任者。过户后即可安全禁用或删除原账号。
      </NAlert>

      <div class="transfer-field">
        <label>接任者（仅限已启用的管理员或运维人员）*</label>
        <NSelect
          v-model:value="targetUserId"
          filterable
          clearable
          placeholder="选择接任资产的成员..."
          :options="targetOptions"
          :disabled="transferring"
        />
        <span v-if="targetOptions.length === 0" class="muted-text transfer-hint">
          当前没有其他已启用的管理员或运维账号可供接任，请先新建或启用目标账号。
        </span>
      </div>
    </div>

    <template #footer>
      <div class="drawer-footer">
        <span />
        <div class="drawer-footer-actions">
          <NButton size="small" :disabled="transferring" @click="emit('update:show', false)">取消</NButton>
          <NButton
            size="small"
            type="warning"
            :loading="transferring"
            :disabled="!targetUserId"
            @click="handleTransfer"
          >
            <template #icon><ArrowRightLeft :size="14" /></template>
            确认一键过户
          </NButton>
        </div>
      </div>
    </template>
  </NModal>
</template>

<style scoped>
.transfer-body { display: flex; flex-direction: column; gap: 14px; }
.transfer-field { display: flex; flex-direction: column; gap: 6px; }
.transfer-field label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.transfer-hint { font-size: 11px; }
</style>
