import { createRouter, createWebHistory, type RouteRecordRaw } from 'vue-router';
import { useAuthStore } from '@/stores/auth';
import { notifyWarning } from '@/utils/feedback';

declare module 'vue-router' {
  interface RouteMeta {
    /** 顶栏当前页标题 */
    title: string;
    /** 可选父级面包屑标题 */
    parentTitle?: string;
    /** 可选父级面包屑跳转路径 */
    parentPath?: string;
    /** 侧边栏高亮的一级导航标识 */
    navKey?: 'jobs' | 'runs' | 'datasources' | 'environments' | 'users' | 'transfer';
    /** 无需身份认证即可访问的公开路由（如 /login） */
    public?: boolean;
    /** 独立全屏页面（不挂载 AppShell 侧边栏与顶栏） */
    standalone?: boolean;
    /** 仅允许 Admin 角色访问 */
    requiresAdmin?: boolean;
    /** 仅允许 Admin 或 Operator 角色访问（拦截 Viewer，杜绝 403） */
    requiresOperator?: boolean;
    /** 需要写权限（Admin 或 Operator）方可进入 */
    requiresWrite?: boolean;
  }
}

/** 校验并归一化登录回跳路径，防止开放重定向与 /login 死循环 */
export function resolveSafeRedirect(raw: unknown, fallback = '/jobs'): string {
  const first = Array.isArray(raw) ? raw[0] : raw;
  if (typeof first !== 'string') {
    return fallback;
  }
  const trimmed = first.trim();
  if (!trimmed.startsWith('/') || trimmed.startsWith('//') || trimmed.startsWith('/login')) {
    return fallback;
  }
  return trimmed;
}

const routes: RouteRecordRaw[] = [
  {
    path: '/login',
    name: 'login',
    component: () => import('@/views/LoginView.vue'),
    meta: { public: true, standalone: true, title: '登录' },
  },
  {
    path: '/',
    redirect: '/jobs',
  },
  {
    path: '/jobs',
    name: 'jobs-list',
    component: () => import('@/views/JobsListView.vue'),
    meta: { title: '同步作业', navKey: 'jobs' },
  },
  {
    path: '/jobs/new',
    name: 'job-create',
    component: () => import('@/views/JobEditorView.vue'),
    meta: {
      title: '新建作业',
      parentTitle: '同步作业',
      parentPath: '/jobs',
      navKey: 'jobs',
      requiresWrite: true,
    },
  },
  {
    path: '/jobs/:id/edit',
    name: 'job-edit',
    component: () => import('@/views/JobEditorView.vue'),
    meta: { title: '编辑作业', parentTitle: '同步作业', parentPath: '/jobs', navKey: 'jobs' },
  },
  {
    path: '/runs',
    name: 'runs-monitor',
    component: () => import('@/views/RunsMonitorView.vue'),
    meta: { title: '运行监控', navKey: 'runs' },
  },
  {
    path: '/runs/:runId',
    name: 'run-detail',
    component: () => import('@/views/RunDetailView.vue'),
    meta: { title: '运行详情', parentTitle: '运行监控', parentPath: '/runs', navKey: 'runs' },
  },
  {
    path: '/datasources',
    name: 'datasources',
    component: () => import('@/views/DataSourcesView.vue'),
    meta: { title: '数据源', navKey: 'datasources', requiresOperator: true },
  },
  {
    path: '/environments',
    name: 'environments',
    component: () => import('@/views/EnvironmentsView.vue'),
    meta: { title: '环境配置', navKey: 'environments', requiresOperator: true },
  },
  {
    path: '/users',
    name: 'users',
    component: () => import('@/views/UsersView.vue'),
    meta: { title: '用户管理', navKey: 'users', requiresAdmin: true },
  },
  {
    path: '/transfer',
    name: 'transfer',
    component: () => import('@/views/TransferView.vue'),
    meta: { title: '导入导出', navKey: 'transfer', requiresAdmin: true },
  },
  {
    path: '/:pathMatch(.*)*',
    redirect: '/jobs',
  },
];

export const router = createRouter({
  history: createWebHistory(),
  routes,
});

/**
 * 全局身份认证与 RBAC 路由守卫：
 * 1. 首次导航自动去重执行 ensureSessionChecked()；
 * 2. 未登录访问任意受保护路由一律跳转 /login?redirect=...；
 * 3. 已登录访问 /login 自动回跳 redirect 或 /jobs；
 * 4. 非 Admin 访问 requiresAdmin 路由、只读角色访问 requiresWrite 路由一律拦截回 /jobs 并提示。
 */
router.beforeEach(async (to) => {
  const authStore = useAuthStore();
  await authStore.ensureSessionChecked();

  if (to.meta.public) {
    if (authStore.isAuthenticated) {
      return resolveSafeRedirect(to.query.redirect, '/jobs');
    }
    return true;
  }

  if (!authStore.isAuthenticated) {
    const query =
      to.fullPath && to.fullPath !== '/' && !to.fullPath.startsWith('/login')
        ? { redirect: to.fullPath }
        : undefined;
    return { path: '/login', query };
  }

  if (to.meta.requiresAdmin && !authStore.isAdmin) {
    notifyWarning('无权访问：仅管理员角色可进入用户管理页面');
    return '/jobs';
  }

  if (to.meta.requiresOperator && !authStore.canWrite) {
    notifyWarning('无权访问：只读角色仅可访问已授权的同步作业与运行监控');
    return '/jobs';
  }

  if (to.meta.requiresWrite && !authStore.canWrite) {
    notifyWarning('无权操作：只读角色不可新建同步作业');
    return '/jobs';
  }

  return true;
});
