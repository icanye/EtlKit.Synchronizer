<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { NAlert, NButton, NInput, NSpin, NTag, NTooltip, useMessage } from 'naive-ui';
import { Lock, Moon, RefreshCw, ShieldCheck, Sun, User } from 'lucide-vue-next';
import { ApiProblemError, extractErrorMessage } from '@/api/client';
import { resolveSafeRedirect } from '@/router';
import { useAuthStore } from '@/stores/auth';
import { useUiStore } from '@/stores/ui';

/**
 * 独立身份认证与首次部署初始化页面（/login）：
 * 自动识别后端 bootstrap-status：
 * - isInitialized === false：引导初始化首个管理员账号并自动登录；
 * - isInitialized === true：呈现常规账号登录表单，清晰展示 401 凭据错误与 429 锁定提示。
 */
const route = useRoute();
const router = useRouter();
const message = useMessage();
const authStore = useAuthStore();
const uiStore = useUiStore();

const checkingStatus = ref(false);
const submitting = ref(false);
const errorBanner = ref<string | null>(null);
const errorBannerType = ref<'error' | 'warning'>('error');

const setupForm = reactive({
  username: 'admin',
  displayName: '系统管理员',
  password: '',
  confirmPassword: '',
});

const loginForm = reactive({
  username: '',
  password: '',
});

const isSetupMode = computed(() => !authStore.bootstrapError && !authStore.isInitialized);

async function retryBootstrapStatus() {
  checkingStatus.value = true;
  errorBanner.value = null;
  try {
    await authStore.ensureSessionChecked(true);
    if (authStore.isAuthenticated) {
      await router.replace(resolveSafeRedirect(route.query.redirect, '/jobs'));
    }
  } finally {
    checkingStatus.value = false;
  }
}

async function handleSetupSubmit() {
  errorBanner.value = null;
  const username = setupForm.username.trim();
  if (!username) {
    errorBannerType.value = 'warning';
    errorBanner.value = '请输入管理员用户名';
    return;
  }
  if (setupForm.password.length < 8) {
    errorBannerType.value = 'warning';
    errorBanner.value = '管理员密码长度不能少于 8 位';
    return;
  }
  if (setupForm.password !== setupForm.confirmPassword) {
    errorBannerType.value = 'warning';
    errorBanner.value = '两次输入的密码不一致，请重新确认';
    return;
  }

  submitting.value = true;
  try {
    await authStore.setupInitialAdmin({
      username,
      displayName: setupForm.displayName.trim() || null,
      password: setupForm.password,
    });
    message.success('管理员账号初始化成功，已自动登录');
    await router.replace(resolveSafeRedirect(route.query.redirect, '/jobs'));
  } catch (err) {
    errorBannerType.value = 'error';
    errorBanner.value = extractErrorMessage(err, '初始化管理员账号失败');
    // 若并发场景下已被其他终端完成初始化（409），自动刷新引导状态切回登录页。
    if (err instanceof ApiProblemError && err.status === 409) {
      await authStore.ensureSessionChecked(true);
    }
  } finally {
    submitting.value = false;
  }
}

async function handleLoginSubmit() {
  errorBanner.value = null;
  const username = loginForm.username.trim();
  if (!username) {
    errorBannerType.value = 'warning';
    errorBanner.value = '请输入用户名';
    return;
  }
  if (!loginForm.password) {
    errorBannerType.value = 'warning';
    errorBanner.value = '请输入登录密码';
    return;
  }

  submitting.value = true;
  try {
    const res = await authStore.login({
      username,
      password: loginForm.password,
    });
    const display = res.user?.displayName || res.user?.username || username;
    message.success(`欢迎回来，${display}`);
    await router.replace(resolveSafeRedirect(route.query.redirect, '/jobs'));
  } catch (err) {
    if (err instanceof ApiProblemError && err.status === 429) {
      errorBannerType.value = 'warning';
      errorBanner.value = err.detail || '连续失败次数过多，登录已被临时限制，请稍后再试';
    } else if (err instanceof ApiProblemError && err.status === 401) {
      errorBannerType.value = 'error';
      errorBanner.value = err.detail || '用户名或密码错误，或账号已被禁用';
    } else {
      errorBannerType.value = 'error';
      errorBanner.value = extractErrorMessage(err, '登录失败，请稍后重试');
    }
  } finally {
    submitting.value = false;
  }
}

onMounted(() => {
  if (!authStore.initialized) {
    void retryBootstrapStatus();
  }
});
</script>

<template>
  <div class="auth-page">
    <div class="auth-topbar">
      <NTooltip trigger="hover">
        <template #trigger>
          <NButton
            size="small"
            quaternary
            circle
            :aria-label="uiStore.isDark ? '切换为浅色模式' : '切换为暗黑模式'"
            @click="uiStore.toggleTheme"
          >
            <template #icon>
              <Sun v-if="uiStore.isDark" :size="16" />
              <Moon v-else :size="16" />
            </template>
          </NButton>
        </template>
        {{ uiStore.isDark ? '切换为浅色模式' : '切换为暗黑模式' }}
      </NTooltip>
    </div>

    <div class="auth-card surface-card">
      <div class="auth-brand">
        <div class="auth-brand__row">
          <h1 class="auth-brand__title">EtlKit.Synchronizer</h1>
          <NTag v-if="isSetupMode" size="small" type="info" :bordered="false">首次部署</NTag>
        </div>
        <p class="auth-brand__subtitle">
          {{ isSetupMode ? '首次部署 · 初始化管理员账号' : '账号登录 · 跨数据库同步控制台' }}
        </p>
      </div>

      <NSpin :show="checkingStatus">
        <div v-if="authStore.bootstrapError" class="auth-offline">
          <NAlert type="error" :bordered="false" title="无法连接后端服务">
            {{ authStore.bootstrapError }}
          </NAlert>
          <NButton type="primary" block :loading="checkingStatus" @click="retryBootstrapStatus">
            <template #icon><RefreshCw :size="14" /></template>
            重新检测服务状态
          </NButton>
        </div>

        <!-- 首次部署初始化表单 -->
        <form v-else-if="isSetupMode" class="auth-form" @submit.prevent="handleSetupSubmit">
          <NAlert type="info" :bordered="false">
            当前实例尚未配置管理员账号。请设置初始管理员凭据，完成后将自动登录控制台。
          </NAlert>

          <NAlert v-if="errorBanner" :type="errorBannerType" :bordered="false">
            {{ errorBanner }}
          </NAlert>

          <div class="auth-field">
            <label for="setup-username">管理员用户名 *</label>
            <NInput
              id="setup-username"
              v-model:value="setupForm.username"
              placeholder="默认 admin"
              autocomplete="username"
              :disabled="submitting"
            >
              <template #prefix><User :size="14" class="muted-text" /></template>
            </NInput>
          </div>

          <div class="auth-field">
            <label for="setup-display-name">显示名称</label>
            <NInput
              id="setup-display-name"
              v-model:value="setupForm.displayName"
              placeholder="例如：系统管理员"
              :disabled="submitting"
            />
          </div>

          <div class="auth-field">
            <label for="setup-password">登录密码 *（至少 8 位）</label>
            <NInput
              id="setup-password"
              v-model:value="setupForm.password"
              type="password"
              show-password-on="click"
              placeholder="请输入不少于 8 位的强密码"
              autocomplete="new-password"
              :disabled="submitting"
            >
              <template #prefix><Lock :size="14" class="muted-text" /></template>
            </NInput>
          </div>

          <div class="auth-field">
            <label for="setup-confirm">确认密码 *</label>
            <NInput
              id="setup-confirm"
              v-model:value="setupForm.confirmPassword"
              type="password"
              show-password-on="click"
              placeholder="请再次输入密码"
              autocomplete="new-password"
              :disabled="submitting"
            >
              <template #prefix><ShieldCheck :size="14" class="muted-text" /></template>
            </NInput>
          </div>

          <NButton type="primary" attr-type="submit" block :loading="submitting" class="auth-submit">
            初始化并登录
          </NButton>
        </form>

        <!-- 标准账号登录表单 -->
        <form v-else class="auth-form" @submit.prevent="handleLoginSubmit">
          <NAlert v-if="errorBanner" :type="errorBannerType" :bordered="false">
            {{ errorBanner }}
          </NAlert>

          <div class="auth-field">
            <label for="login-username">用户名</label>
            <NInput
              id="login-username"
              v-model:value="loginForm.username"
              placeholder="请输入用户名"
              autocomplete="username"
              autofocus
              :disabled="submitting"
            >
              <template #prefix><User :size="14" class="muted-text" /></template>
            </NInput>
          </div>

          <div class="auth-field">
            <label for="login-password">密码</label>
            <NInput
              id="login-password"
              v-model:value="loginForm.password"
              type="password"
              show-password-on="click"
              placeholder="请输入密码"
              autocomplete="current-password"
              :disabled="submitting"
            >
              <template #prefix><Lock :size="14" class="muted-text" /></template>
            </NInput>
          </div>

          <NButton type="primary" attr-type="submit" block :loading="submitting" class="auth-submit">
            登录
          </NButton>

          <div class="auth-footer-meta muted-text tabular-nums">
            单次会话有效期 {{ authStore.sessionTimeoutHours }} 小时 · Bearer 令牌鉴权
          </div>
        </form>
      </NSpin>
    </div>
  </div>
</template>

<style scoped>
.auth-page {
  min-height: 100vh;
  width: 100%;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  padding: 24px 16px;
  background-color: var(--bg-canvas);
  position: relative;
}

.auth-topbar {
  position: fixed;
  top: 16px;
  right: 20px;
}

.auth-card {
  width: 100%;
  max-width: 400px;
  padding: 28px 28px 24px;
  display: flex;
  flex-direction: column;
  gap: 20px;
}

.auth-brand {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding-bottom: 14px;
  border-bottom: 1px solid var(--border-color);
}

.auth-brand__row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.auth-brand__title {
  margin: 0;
  font-family: var(--font-sans);
  font-size: 18px;
  font-weight: 700;
  letter-spacing: -0.02em;
  color: var(--text-primary);
}

.auth-brand__subtitle {
  margin: 0;
  font-size: 13px;
  color: var(--text-secondary);
}

.auth-offline,
.auth-form {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.auth-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.auth-field label {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
}

.auth-submit {
  margin-top: 4px;
}

.auth-footer-meta {
  text-align: center;
  font-size: 11px;
  padding-top: 2px;
}
</style>
