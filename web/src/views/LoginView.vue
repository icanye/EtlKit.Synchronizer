<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import {
  NAlert,
  NButton,
  NInput,
  NSpin,
  NStep,
  NSteps,
  NTag,
  NTooltip,
  useMessage,
} from 'naive-ui';
import {
  ArrowLeft,
  Database,
  Lock,
  Moon,
  RefreshCw,
  ShieldCheck,
  Sun,
  User,
} from 'lucide-vue-next';
import { ApiProblemError, extractErrorMessage } from '@/api/client';
import type { MetadataDatabaseTestResponse } from '@/api/types';
import MetadataDbSetupStep from '@/components/auth/MetadataDbSetupStep.vue';
import {
  buildMetadataDatabaseRequest,
  createDefaultMetadataDbForm,
  formatMetadataDbTargetSummary,
  getMetadataProviderLabel,
  METADATA_DB_META,
  type MetadataDbFormState,
} from '@/constants/metadataDb';
import { resolveSafeRedirect } from '@/router';
import { useAuthStore } from '@/stores/auth';
import { useUiStore } from '@/stores/ui';

/**
 * 独立身份认证与首次部署 2 步安装向导页面（/login）：
 * 自动识别后端 bootstrap-status：
 * - isInitialized === false：呈现 2 步首次安装向导（Step 1 配置并测试平台元数据库 -> Step 2 创建管理员并免重启生效）；
 * - isInitialized === true：呈现简洁账号登录卡片（底部极简展示当前运行的元数据库类型），清晰区分 401 与 429 提示。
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

/** 首次安装向导当前步骤：1 = 配置元数据库，2 = 创建管理员账号 */
const setupStep = ref<1 | 2>(1);
const dbForm = ref<MetadataDbFormState>(createDefaultMetadataDbForm('Sqlite'));
const dbTestResult = ref<MetadataDatabaseTestResponse | null>(null);
/** 记录用户是否已手动修改过元数据库配置，避免异步刷新覆盖用户选择 */
const dbFormTouched = ref(false);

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
/** 目标库探测到已有用户记录时，Step 2 切换为“验证已有管理员并接入历史元数据库”模式 */
const isConnectingExistingDb = computed(
  () => Boolean(dbTestResult.value?.isSuccess && dbTestResult.value?.hasExistingUsers),
);

const selectedDbMeta = computed(
  () => METADATA_DB_META[dbForm.value.provider] ?? METADATA_DB_META.Sqlite,
);

const selectedDbSummary = computed(() => formatMetadataDbTargetSummary(dbForm.value));

const runningMetadataProviderLabel = computed(() =>
  getMetadataProviderLabel(authStore.metadataProvider),
);

function handleDbFormUpdate(next: MetadataDbFormState) {
  dbFormTouched.value = true;
  dbForm.value = next;
}

function goToAdminStep() {
  errorBanner.value = null;
  setupStep.value = 2;
}

function backToDatabaseStep() {
  if (submitting.value) {
    return;
  }
  errorBanner.value = null;
  setupStep.value = 1;
}

async function handleSetupConflict() {
  errorBannerType.value = 'warning';
  errorBanner.value = '系统已完成初始化，正在切换至登录界面';
  await authStore.ensureSessionChecked(true);
}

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
  if (isConnectingExistingDb.value) {
    if (!setupForm.password) {
      errorBannerType.value = 'warning';
      errorBanner.value = '请输入历史元数据库中该管理员账号的登录密码';
      return;
    }
  } else {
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
  }

  submitting.value = true;
  try {
    await authStore.setupInitialAdmin({
      username,
      displayName: isConnectingExistingDb.value ? null : (setupForm.displayName.trim() || null),
      password: setupForm.password,
      database: buildMetadataDatabaseRequest(dbForm.value),
      connectExistingDatabase: isConnectingExistingDb.value,
    });
    message.success(
      isConnectingExistingDb.value
        ? '已验证历史管理员身份，平台元数据库热切换接入成功并自动登录'
        : '初始化完成，平台元数据库已热切换生效并自动登录',
    );
    await router.replace(resolveSafeRedirect(route.query.redirect, '/jobs'));
  } catch (err) {
    errorBannerType.value = 'error';
    errorBanner.value = extractErrorMessage(err, '初始化失败，请检查元数据库与管理员配置');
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

watch(
  () => authStore.metadataProvider,
  (provider) => {
    if (!dbFormTouched.value && provider && METADATA_DB_META[provider]) {
      dbForm.value = createDefaultMetadataDbForm(provider);
    }
  },
  { immediate: true },
);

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

    <div class="auth-card surface-card" :class="{ 'auth-card--wizard': isSetupMode }">
      <div class="auth-brand">
        <div class="auth-brand__row">
          <h1 class="auth-brand__title">EtlKit.Synchronizer</h1>
          <NTag v-if="isSetupMode" size="small" type="info" :bordered="false">首次安装向导</NTag>
        </div>
        <p class="auth-brand__subtitle">
          {{
            isSetupMode
              ? '首次部署 · 选择平台元数据库并初始化系统管理员'
              : '账号登录 · 跨数据库同步控制台'
          }}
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

        <!-- 首次部署 2 步安装向导 -->
        <div v-else-if="isSetupMode" class="setup-wizard">
          <NSteps :current="setupStep" size="small" class="setup-steps">
            <NStep title="配置元数据库" />
            <NStep :title="isConnectingExistingDb ? '验证历史管理员并接入' : '创建管理员账号'" />
          </NSteps>

          <!-- Step 1：平台元数据库配置与连通性测试 -->
          <MetadataDbSetupStep
            v-if="setupStep === 1"
            :model-value="dbForm"
            :supported-providers="authStore.supportedMetadataProviders"
            :test-result="dbTestResult"
            :disabled="submitting"
            @update:model-value="handleDbFormUpdate"
            @update:test-result="(v) => (dbTestResult = v)"
            @next="goToAdminStep"
            @conflict="handleSetupConflict"
          />

          <!-- Step 2：目标元数据库摘要栏 + 初始系统管理员表单 -->
          <form v-else class="auth-form" @submit.prevent="handleSetupSubmit">
            <div class="db-summary-bar">
              <div class="db-summary-bar__info">
                <span
                  class="db-summary-bar__badge"
                  :style="{
                    color: selectedDbMeta.fgVar,
                    backgroundColor: selectedDbMeta.bgVar,
                    borderColor: selectedDbMeta.borderVar,
                  }"
                >
                  {{ selectedDbMeta.displayName }}
                </span>
                <span class="db-summary-bar__target mono" :title="selectedDbSummary">
                  {{ selectedDbSummary }}
                </span>
              </div>
              <NButton
                text
                type="primary"
                size="tiny"
                :disabled="submitting"
                class="db-summary-bar__back"
                @click="backToDatabaseStep"
              >
                <template #icon><ArrowLeft :size="12" /></template>
                返回修改
              </NButton>
            </div>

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

            <NAlert v-if="isConnectingExistingDb" type="info" :bordered="false">
              目标库为已有历史元数据库，请输入该库中已启用的系统管理员账号与密码；验证通过后将直接热切换接入并完整保留历史作业与数据源。
            </NAlert>

            <div v-if="!isConnectingExistingDb" class="auth-field">
              <label for="setup-display-name">显示名称</label>
              <NInput
                id="setup-display-name"
                v-model:value="setupForm.displayName"
                placeholder="例如：系统管理员"
                :disabled="submitting"
              />
            </div>

            <div class="auth-field">
              <label for="setup-password">{{ isConnectingExistingDb ? '历史管理员密码 *' : '登录密码 *（至少 8 位）' }}</label>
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

            <div v-if="!isConnectingExistingDb" class="auth-field">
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

            <NButton
              type="primary"
              attr-type="submit"
              block
              :loading="submitting"
              class="auth-submit"
            >
              {{ isConnectingExistingDb ? '验证管理员并接入历史库' : '完成初始化并进入控制台' }}
            </NButton>
          </form>
        </div>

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
            <span class="auth-footer-meta__db">
              <Database :size="12" />
              元数据库：{{ runningMetadataProviderLabel }}
            </span>
            <span aria-hidden="true">·</span>
            <span>会话有效期 {{ authStore.sessionTimeoutHours }} 小时</span>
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
  max-width: min(420px, 94vw);
  padding: 28px 28px 24px;
  display: flex;
  flex-direction: column;
  gap: 20px;
  transition: max-width 0.2s ease;
}

.auth-card--wizard {
  max-width: min(560px, 94vw);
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

.setup-wizard {
  display: flex;
  flex-direction: column;
  gap: 18px;
  min-width: 0;
}

.setup-steps {
  padding: 10px 14px;
  border-radius: var(--radius-md);
  background-color: var(--bg-surface-muted);
  border: 1px solid var(--border-color);
}

.db-summary-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 9px 12px;
  border-radius: var(--radius-md);
  background-color: var(--bg-surface-muted);
  border: 1px solid var(--border-color);
  min-width: 0;
}

.db-summary-bar__info {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1;
}

.db-summary-bar__badge {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: var(--radius-sm);
  border: 1px solid transparent;
  font-size: 11px;
  font-weight: 600;
  white-space: nowrap;
  flex-shrink: 0;
}

.db-summary-bar__target {
  font-size: 12px;
  color: var(--text-secondary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
}

.db-summary-bar__back {
  flex-shrink: 0;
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
  display: flex;
  align-items: center;
  justify-content: center;
  flex-wrap: wrap;
  gap: 6px;
  text-align: center;
  font-size: 11px;
  padding-top: 2px;
}

.auth-footer-meta__db {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}

@media (max-width: 480px) {
  .auth-card {
    padding: 20px 18px 18px;
  }

  .db-summary-bar {
    flex-wrap: wrap;
  }
}
</style>
