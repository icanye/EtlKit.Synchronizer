<script setup lang="ts">
import { reactive, ref, watch } from 'vue';
import { useRouter } from 'vue-router';
import { NAlert, NButton, NInput, NModal, useMessage } from 'naive-ui';
import { KeyRound, LogOut } from 'lucide-vue-next';
import { extractErrorMessage } from '@/api/client';
import { useAuthStore } from '@/stores/auth';

/**
 * 当前登录用户修改密码弹窗：
 * - 普通模式（forced = false）：由顶栏用户菜单主动打开，可取消关闭；
 * - 强制模式（forced = true，即 mustChangePassword === true）：禁止遮罩/ESC/右上角关闭，
 *   强制用户完成密码修改并轮换令牌后方可继续使用控制台（同时提供退出登录入口以便切换账号）。
 */
const props = withDefaults(
  defineProps<{
    show: boolean;
    forced?: boolean;
  }>(),
  {
    forced: false,
  },
);

const emit = defineEmits<{
  'update:show': [value: boolean];
}>();

const router = useRouter();
const message = useMessage();
const authStore = useAuthStore();

const submitting = ref(false);
const errorMsg = ref<string | null>(null);
const form = reactive({
  currentPassword: '',
  newPassword: '',
  confirmPassword: '',
});

function resetForm() {
  form.currentPassword = '';
  form.newPassword = '';
  form.confirmPassword = '';
  errorMsg.value = null;
}

watch(
  () => props.show,
  (visible) => {
    if (visible) {
      resetForm();
    }
  },
);

function handleUpdateShow(visible: boolean) {
  if (!visible && (props.forced || submitting.value)) {
    return;
  }
  emit('update:show', visible);
}

async function handleSubmit() {
  errorMsg.value = null;
  if (!form.currentPassword) {
    errorMsg.value = '请输入当前密码';
    return;
  }
  if (form.newPassword.length < 8) {
    errorMsg.value = '新密码长度不能少于 8 位';
    return;
  }
  if (form.newPassword === form.currentPassword) {
    errorMsg.value = '新密码不能与当前密码相同';
    return;
  }
  if (form.newPassword !== form.confirmPassword) {
    errorMsg.value = '两次输入的新密码不一致';
    return;
  }

  submitting.value = true;
  try {
    await authStore.changePassword({
      currentPassword: form.currentPassword,
      newPassword: form.newPassword,
    });
    message.success('密码修改成功，会话令牌已安全轮换');
    resetForm();
    emit('update:show', false);
  } catch (err) {
    errorMsg.value = extractErrorMessage(err, '修改密码失败，请检查当前密码是否正确');
  } finally {
    submitting.value = false;
  }
}

async function handleForcedLogout() {
  await authStore.logout();
  emit('update:show', false);
  await router.replace('/login');
}
</script>

<template>
  <NModal
    :show="show"
    preset="card"
    :title="forced ? '请先修改密码' : '修改登录密码'"
    :closable="!forced && !submitting"
    :mask-closable="false"
    :close-on-esc="!forced && !submitting"
    style="width: 440px; max-width: 92vw"
    @update:show="handleUpdateShow"
  >
    <form class="pwd-form" @submit.prevent="handleSubmit">
      <NAlert v-if="forced" type="warning" :bordered="false">
        管理员已要求您首次登录或重置密码后修改密码。完成修改前无法执行控制台操作。
      </NAlert>

      <NAlert v-if="errorMsg" type="error" :bordered="false">
        {{ errorMsg }}
      </NAlert>

      <div class="pwd-field">
        <label for="chg-current-pwd">当前密码 *</label>
        <NInput
          id="chg-current-pwd"
          v-model:value="form.currentPassword"
          type="password"
          show-password-on="click"
          autocomplete="current-password"
          placeholder="请输入当前密码"
          :disabled="submitting"
        />
      </div>

      <div class="pwd-field">
        <label for="chg-new-pwd">新密码 *（至少 8 位）</label>
        <NInput
          id="chg-new-pwd"
          v-model:value="form.newPassword"
          type="password"
          show-password-on="click"
          autocomplete="new-password"
          placeholder="请输入至少 8 位的新密码"
          :disabled="submitting"
        />
      </div>

      <div class="pwd-field">
        <label for="chg-confirm-pwd">确认新密码 *</label>
        <NInput
          id="chg-confirm-pwd"
          v-model:value="form.confirmPassword"
          type="password"
          show-password-on="click"
          autocomplete="new-password"
          placeholder="请再次输入新密码"
          :disabled="submitting"
        />
      </div>

      <div class="drawer-footer pwd-footer">
        <NButton
          v-if="forced"
          size="small"
          quaternary
          :disabled="submitting"
          @click="handleForcedLogout"
        >
          <template #icon><LogOut :size="14" /></template>
          退出登录
        </NButton>
        <div class="drawer-footer-actions">
          <NButton
            v-if="!forced"
            size="small"
            :disabled="submitting"
            @click="emit('update:show', false)"
          >
            取消
          </NButton>
          <NButton size="small" type="primary" attr-type="submit" :loading="submitting">
            <template #icon><KeyRound :size="14" /></template>
            确认修改
          </NButton>
        </div>
      </div>
    </form>
  </NModal>
</template>

<style scoped>
.pwd-form {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.pwd-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.pwd-field label {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
}

.pwd-footer {
  padding-top: 6px;
}
</style>
