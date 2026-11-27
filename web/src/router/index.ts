import { createRouter, createWebHistory, type RouteRecordRaw } from 'vue-router';

declare module 'vue-router' {
  interface RouteMeta {
    /** 顶栏当前页标题 */
    title: string;
    /** 可选父级面包屑标题 */
    parentTitle?: string;
    /** 可选父级面包屑跳转路径 */
    parentPath?: string;
    /** 侧边栏高亮的一级导航标识 */
    navKey: 'jobs' | 'runs' | 'datasources' | 'environments';
  }
}

const routes: RouteRecordRaw[] = [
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
    meta: { title: '新建作业', parentTitle: '同步作业', parentPath: '/jobs', navKey: 'jobs' },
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
    meta: { title: '数据源', navKey: 'datasources' },
  },
  {
    path: '/environments',
    name: 'environments',
    component: () => import('@/views/EnvironmentsView.vue'),
    meta: { title: '环境配置', navKey: 'environments' },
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
