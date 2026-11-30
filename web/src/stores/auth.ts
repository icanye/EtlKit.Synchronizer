import { computed, ref } from 'vue';
import { defineStore } from 'pinia';
import {
  clearStoredAuthToken,
  getStoredAuthToken,
  setStoredAuthToken,
} from '@/api/authToken';
import {
  apiClient,
  extractErrorMessage,
  resetUnauthorizedNoticeLock,
  unwrapApiResponse,
} from '@/api/client';
import type {
  AuthLoginRequest,
  AuthLoginResponse,
  AuthUserResponse,
  ChangePasswordRequest,
  MetadataDatabaseSetupRequest,
  MetadataDatabaseTestResponse,
  MetadataDbProvider,
  SetupInitialAdminRequest,
} from '@/api/types';
import { DEFAULT_METADATA_PROVIDERS } from '@/constants/metadataDb';
import { useDataSourceStore } from './datasources';
import { useEnvironmentStore } from './environments';
import { useHealthStore } from './health';

/**
 * 全局身份认证与三角色 RBAC 状态 Store：
 * 持久化 Bearer Token（localStorage key: etlkit.auth.token），维护初始化状态、
 * 平台元数据库类型、当前登录用户与 Admin/Operator/Viewer 权限派生状态；在登出或会话失效时联动清理业务缓存。
 */
export const useAuthStore = defineStore('auth', () => {
  const token = ref<string>(getStoredAuthToken());
  const user = ref<AuthUserResponse | null>(null);
  /** 后端系统是否已完成首次管理员初始化 */
  const isInitialized = ref<boolean>(true);
  /** 后端会话有效期配置（小时），供登录页提示 */
  const sessionTimeoutHours = ref<number>(12);
  /** 当前平台运行使用的元数据库引擎 */
  const metadataProvider = ref<MetadataDbProvider>('Sqlite');
  /** 平台元数据库是否已完成引导配置 */
  const isDatabaseConfigured = ref<boolean>(false);
  /** 后端支持的平台元数据库引擎清单 */
  const supportedMetadataProviders = ref<MetadataDbProvider[]>([
    ...DEFAULT_METADATA_PROVIDERS,
  ]);
  /** 前端是否已完成至少一次启动期会话检查 */
  const initialized = ref<boolean>(false);
  /** 启动期探测 bootstrap-status 失败时的错误提示（如后端离线） */
  const bootstrapError = ref<string | null>(null);

  /** 去重并发的启动期检查 Promise，避免多个路由钩子重复请求 */
  let checkPromise: Promise<void> | null = null;

  const isAuthenticated = computed(() => Boolean(token.value && user.value));
  const isAdmin = computed(() => isAuthenticated.value && user.value?.role === 'Admin');
  const isOperator = computed(() => isAuthenticated.value && user.value?.role === 'Operator');
  const isViewer = computed(() => isAuthenticated.value && user.value?.role === 'Viewer');
  const canWrite = computed(
    () =>
      isAuthenticated.value &&
      (user.value?.role === 'Admin' || user.value?.role === 'Operator'),
  );
  const mustChangePassword = computed(() =>
    Boolean(isAuthenticated.value && user.value?.mustChangePassword),
  );

  function applyAuthSession(payload: AuthLoginResponse) {
    const nextToken = payload.accessToken?.trim() ?? '';
    token.value = nextToken;
    setStoredAuthToken(nextToken);
    user.value = payload.user ?? null;
    isInitialized.value = true;
    initialized.value = true;
    bootstrapError.value = null;
    resetUnauthorizedNoticeLock();
  }

  /**
   * 清空本地会话并同步重置业务 Store 缓存与健康轮询：
   * 杜绝切换账号或重新登录后短暂残留上一会话的环境/数据源列表与活跃运行计数。
   */
  function clearLocalSession() {
    token.value = '';
    clearStoredAuthToken();
    user.value = null;

    useEnvironmentStore().reset();
    useDataSourceStore().reset();
    useHealthStore().reset();
  }

  /**
   * 仅执行一次去重会话检查：
   * 1. 先查询 GET /api/auth/bootstrap-status 判断是否已完成首次部署初始化；
   * 2. 若系统已初始化且本地存在 Token，再调 GET /api/auth/me 校验会话有效性；失效则清 Token。
   */
  async function ensureSessionChecked(force = false): Promise<void> {
    if (initialized.value && !force) {
      return;
    }
    if (checkPromise) {
      return checkPromise;
    }

    checkPromise = (async () => {
      bootstrapError.value = null;
      try {
        const statusRes = await apiClient.GET('/api/auth/bootstrap-status');
        const status = unwrapApiResponse(statusRes);
        isInitialized.value = Boolean(status.isInitialized);
        if (typeof status.sessionTimeoutHours === 'number' && status.sessionTimeoutHours > 0) {
          sessionTimeoutHours.value = status.sessionTimeoutHours;
        }
        if (status.metadataProvider) {
          metadataProvider.value = status.metadataProvider;
        }
        if (typeof status.isDatabaseConfigured === 'boolean') {
          isDatabaseConfigured.value = status.isDatabaseConfigured;
        }
        if (
          Array.isArray(status.supportedMetadataProviders) &&
          status.supportedMetadataProviders.length > 0
        ) {
          supportedMetadataProviders.value = [...status.supportedMetadataProviders];
        }

        if (!isInitialized.value) {
          clearLocalSession();
          initialized.value = true;
          return;
        }

        const existingToken = getStoredAuthToken();
        token.value = existingToken;
        if (!existingToken) {
          user.value = null;
          initialized.value = true;
          return;
        }

        try {
          const meRes = await apiClient.GET('/api/auth/me');
          user.value = unwrapApiResponse(meRes);
          resetUnauthorizedNoticeLock();
        } catch {
          clearLocalSession();
        }
        initialized.value = true;
      } catch (err) {
        // 后端不可达时记录可读错误并清理认证态，确保路由仍可进入 /login 呈现重试按钮。
        bootstrapError.value = extractErrorMessage(err, '无法连接身份认证服务，请确认后端已启动');
        user.value = null;
      } finally {
        checkPromise = null;
      }
    })();

    return checkPromise;
  }

  /** 首次部署初始化前测试平台元数据库连通性与空库状态 */
  async function testMetadataDatabase(
    payload: MetadataDatabaseSetupRequest,
  ): Promise<MetadataDatabaseTestResponse> {
    const res = await apiClient.POST('/api/auth/setup/test-database', { body: payload });
    return unwrapApiResponse(res);
  }

  /** 首次部署初始化平台元数据库与系统管理员账号并直接登录（免重启热切换生效） */
  async function setupInitialAdmin(payload: SetupInitialAdminRequest): Promise<AuthLoginResponse> {
    const res = await apiClient.POST('/api/auth/setup', { body: payload });
    const data = unwrapApiResponse(res);
    if (payload.database?.provider) {
      metadataProvider.value = payload.database.provider;
    }
    isDatabaseConfigured.value = true;
    applyAuthSession(data);
    return data;
  }

  /** 用户名与密码登录 */
  async function login(payload: AuthLoginRequest): Promise<AuthLoginResponse> {
    const res = await apiClient.POST('/api/auth/login', { body: payload });
    const data = unwrapApiResponse(res);
    applyAuthSession(data);
    return data;
  }

  /** 修改当前登录用户密码并轮换新令牌（自动解除 mustChangePassword 状态） */
  async function changePassword(payload: ChangePasswordRequest): Promise<AuthLoginResponse> {
    const res = await apiClient.POST('/api/auth/change-password', { body: payload });
    const data = unwrapApiResponse(res);
    applyAuthSession(data);
    return data;
  }

  /** 主动退出登录：尽力通知后端吊销令牌，无论网络结果如何均立即清空本地会话与业务缓存 */
  async function logout(): Promise<void> {
    const hadToken = Boolean(token.value);
    try {
      if (hadToken) {
        await apiClient.POST('/api/auth/logout');
      }
    } catch {
      // 忽略网络或已过期导致的登出接口异常，始终确保本地状态干净退出。
    } finally {
      clearLocalSession();
    }
  }

  return {
    token,
    user,
    isInitialized,
    sessionTimeoutHours,
    metadataProvider,
    isDatabaseConfigured,
    supportedMetadataProviders,
    initialized,
    bootstrapError,
    isAuthenticated,
    isAdmin,
    isOperator,
    isViewer,
    canWrite,
    mustChangePassword,
    ensureSessionChecked,
    testMetadataDatabase,
    setupInitialAdmin,
    login,
    changePassword,
    logout,
    clearLocalSession,
  };
});
