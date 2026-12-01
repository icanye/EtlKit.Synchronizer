<script setup lang="ts">
import { computed, h, onMounted, onUnmounted, ref, watch } from 'vue';
import { RouterLink, RouterView, useRoute, useRouter } from 'vue-router';
import {
  NButton,
  NDropdown,
  NSelect,
  NTag,
  NTooltip,
  type DropdownOption,
  type SelectOption,
  useMessage,
} from 'naive-ui';
import { ChevronDown, ExternalLink, KeyRound, LogOut, Moon, Sun } from 'lucide-vue-next';
import ChangePasswordModal from '@/components/auth/ChangePasswordModal.vue';
import { getRoleLabel, getRoleTagType } from '@/constants/auth';
import { useAuthStore } from '@/stores/auth';
import { useDataSourceStore } from '@/stores/datasources';
import { useEnvironmentStore } from '@/stores/environments';
import { useHealthStore } from '@/stores/health';
import { useUiStore } from '@/stores/ui';

const route = useRoute();
const router = useRouter();
const message = useMessage();
const uiStore = useUiStore();
const authStore = useAuthStore();
const healthStore = useHealthStore();
const envStore = useEnvironmentStore();
const dataSourceStore = useDataSourceStore();

const manualChangePwdOpen = ref(false);
const changePwdModalShow = computed(
  () => authStore.mustChangePassword || manualChangePwdOpen.value,
);

/**
 * 左侧固定导航栏按角色精准裁剪：
 * - Viewer 纯净视图仅展示「同步作业」与「运行监控」2 项，完全隐藏数据源/环境配置/用户管理；
 * - Operator 展示 4 项业务菜单；
 * - Admin 额外开放「用户管理」。
 */
const navItems = computed(() => {
  const items: { key: string; label: string; to: string }[] = [
    { key: 'jobs', label: '同步作业', to: '/jobs' },
    { key: 'runs', label: '运行监控', to: '/runs' },
  ];
  if (authStore.canWrite) {
    items.push(
      { key: 'datasources', label: '数据源', to: '/datasources' },
      { key: 'environments', label: '环境配置', to: '/environments' },
    );
  }
  if (authStore.isAdmin) {
    items.push({ key: 'users', label: '用户管理', to: '/users' });
    items.push({ key: 'transfer', label: '导入导出', to: '/transfer' });
  }
  return items;
});

const activeNavKey = computed(() => route.meta.navKey ?? 'jobs');
const parentTitle = computed(() => route.meta.parentTitle ?? '');
const parentPath = computed(() => route.meta.parentPath ?? '');
const currentTitle = computed(() => uiStore.breadcrumbLabel || route.meta.title || '同步作业');

const currentUserLabel = computed(
  () => authStore.user?.displayName?.trim() || authStore.user?.username || '已登录',
);
const currentRoleLabel = computed(() => getRoleLabel(authStore.user?.role));
const currentRoleTagType = computed(() => getRoleTagType(authStore.user?.role));

const userMenuOptions = computed<DropdownOption[]>(() => [
  {
    key: 'change-password',
    label: '修改密码',
    icon: () => h(KeyRound, { size: 14 }),
  },
  { type: 'divider', key: 'div-1' },
  {
    key: 'logout',
    label: '退出登录',
    icon: () => h(LogOut, { size: 14 }),
  },
]);

const envOptions = computed<SelectOption[]>(() =>
  envStore.items
    .filter((item): item is typeof item & { key: string } => Boolean(item.key))
    .map((item) => ({
      label: item.name ? `${item.key} · ${item.name}` : item.key,
      value: item.key,
    })),
);

function envDotColor(key?: string): string {
  const k = key?.toLowerCase();
  if (k === 'prod' || k === 'production') return 'var(--env-prod-dot)';
  if (k === 'test' || k === 'staging' || k === 'uat') return 'var(--env-test-dot)';
  if (k === 'dev' || k === 'development') return 'var(--env-dev-dot)';
  return 'var(--env-custom-dot)';
}

function renderEnvLabel(option: SelectOption) {
  const key = String(option.value ?? '');
  return h('span', { class: 'env-option-label' }, [
    h('span', { class: 'env-option-dot', style: { backgroundColor: envDotColor(key) } }),
    h('span', { class: 'mono' }, key),
  ]);
}

function handleHealthClick() {
  void router.push({ path: '/runs', query: { status: 'Running' } });
}

function openScalarDocs() {
  window.open('/scalar/v1', '_blank', 'noopener,noreferrer');
}

async function handleUserMenuSelect(key: string) {
  if (key === 'change-password') {
    manualChangePwdOpen.value = true;
    return;
  }
  if (key === 'logout') {
    await authStore.logout();
    message.success('已安全退出登录');
    await router.replace('/login');
  }
}

function handleChangePwdModalUpdate(visible: boolean) {
  if (!visible && !authStore.mustChangePassword) {
    manualChangePwdOpen.value = false;
  }
}

// 切换路由时重置页面动态面包屑，防止上一个详情页标题残留。
watch(
  () => route.fullPath,
  () => uiStore.setBreadcrumbLabel(null),
);

onMounted(() => {
  healthStore.startPolling();
  // Viewer 仅访问已授权作业与运行监控，严禁首屏预拉 /api/environments 与 /api/datasources，确保零 403。
  if (authStore.canWrite) {
    void envStore.ensureLoaded().catch(() => undefined);
    void dataSourceStore.ensureLoaded().catch(() => undefined);
  }
});

onUnmounted(() => {
  healthStore.stopPolling();
});
</script>

<template>
  <div class="app-shell">
    <!-- 左侧 200px 固定导航栏：纯文字菜单（Admin 额外展示用户管理），底部留空 -->
    <aside class="app-sidebar">
      <div class="app-brand">
        <RouterLink to="/jobs" class="app-brand__link">EtlKit.Synchronizer</RouterLink>
      </div>

      <nav class="app-nav" aria-label="主导航">
        <RouterLink
          v-for="item in navItems"
          :key="item.key"
          :to="item.to"
          class="app-nav__item"
          :class="{ 'app-nav__item--active': activeNavKey === item.key }"
        >
          <span>{{ item.label }}</span>
          <span
            v-if="item.key === 'runs' && healthStore.activeRuns > 0"
            class="app-nav__pill tabular-nums"
          >
            {{ healthStore.activeRuns }}
          </span>
        </RouterLink>
      </nav>
    </aside>

    <!-- 右侧主视口：48px 顶栏 + 路由内容 -->
    <div class="app-main">
      <header class="app-topbar">
        <div class="app-breadcrumb">
          <template v-if="parentTitle && parentPath">
            <RouterLink :to="parentPath" class="app-breadcrumb__parent">{{ parentTitle }}</RouterLink>
            <span class="app-breadcrumb__sep">/</span>
          </template>
          <span class="app-breadcrumb__current">{{ currentTitle }}</span>
        </div>

        <div class="app-topbar__controls">
          <NTooltip v-if="authStore.canWrite" trigger="hover" placement="bottom">
            <template #trigger>
              <div class="app-env-select-wrap">
                <NSelect
                  :value="envStore.currentEnvironmentKey || null"
                  :options="envOptions"
                  :render-label="renderEnvLabel"
                  size="small"
                  placeholder="选择环境"
                  class="app-env-select"
                  @update:value="(v) => envStore.setCurrentEnvironmentKey(String(v ?? ''))"
                />
              </div>
            </template>
            默认操作环境：决定新建数据源/作业的默认环境、&#36;{VAR} 变量预览与共享数据源测试（不过滤列表，也不改变已有作业的执行环境）
          </NTooltip>

          <NTooltip trigger="hover">
            <template #trigger>
              <button
                type="button"
                class="health-pill"
                :class="healthStore.isOnline ? 'health-pill--online' : 'health-pill--offline'"
                @click="handleHealthClick"
              >
                <span class="health-pill__dot" aria-hidden="true" />
                <span>{{ healthStore.isOnline ? 'API 在线' : 'API 离线' }}</span>
              </button>
            </template>
            <span v-if="healthStore.isOnline">
              服务正常 · 可见活跃运行 {{ healthStore.activeRuns }} 个（点击查看运行监控）
            </span>
            <span v-else>无法连接后端 API，请检查服务是否运行在 localhost:54921</span>
          </NTooltip>

          <NButton v-if="authStore.canWrite" size="small" quaternary @click="openScalarDocs">
            <template #icon><ExternalLink :size="14" /></template>
            API 文档
          </NButton>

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
                  <Sun v-if="uiStore.isDark" :size="15" />
                  <Moon v-else :size="15" />
                </template>
              </NButton>
            </template>
            {{ uiStore.isDark ? '切换为浅色模式' : '切换为暗黑模式' }}
          </NTooltip>

          <NDropdown
            trigger="click"
            placement="bottom-end"
            :options="userMenuOptions"
            @select="(k) => void handleUserMenuSelect(String(k))"
          >
            <button
              type="button"
              class="user-menu-btn"
              :title="`当前账号：${authStore.user?.username ?? ''}（${currentRoleLabel}）`"
            >
              <span class="user-menu-btn__name">{{ currentUserLabel }}</span>
              <NTag size="tiny" :type="currentRoleTagType" :bordered="false">
                {{ currentRoleLabel }}
              </NTag>
              <ChevronDown :size="13" class="muted-text" />
            </button>
          </NDropdown>
        </div>
      </header>

      <main class="app-content">
        <RouterView />
      </main>
    </div>

    <ChangePasswordModal
      :show="changePwdModalShow"
      :forced="authStore.mustChangePassword"
      @update:show="handleChangePwdModalUpdate"
    />
  </div>
</template>

<style scoped>
.app-shell { display: flex; width: 100%; height: 100vh; overflow: hidden; background-color: var(--bg-canvas); }
.app-sidebar { width: var(--sidebar-width); flex-shrink: 0; display: flex; flex-direction: column; background-color: var(--bg-surface); border-right: 1px solid var(--border-color); }
.app-brand { height: var(--topbar-height); display: flex; align-items: center; padding: 0 16px; border-bottom: 1px solid var(--border-color); }
.app-brand__link { font-family: var(--font-sans); font-size: 14px; font-weight: 700; letter-spacing: -0.01em; color: var(--text-primary); text-decoration: none; white-space: nowrap; }
.app-nav { display: flex; flex-direction: column; gap: 2px; padding: 10px 8px; }
.app-nav__item { display: flex; align-items: center; justify-content: space-between; padding: 8px 12px; border-radius: 6px; font-size: 13px; font-weight: 500; color: var(--text-secondary); text-decoration: none; transition: background-color 0.15s ease, color 0.15s ease; }
.app-nav__item:hover { background-color: var(--bg-hover); color: var(--text-primary); }
.app-nav__item--active { background-color: var(--bg-active); color: var(--color-primary); font-weight: 600; }
.app-nav__pill { min-width: 20px; height: 18px; padding: 0 6px; border-radius: 999px; background-color: #0f62fe; color: #ffffff; font-size: 11px; font-weight: 600; display: inline-flex; align-items: center; justify-content: center; }
.app-main { flex: 1; min-width: 0; display: flex; flex-direction: column; overflow: hidden; }
.app-topbar { height: var(--topbar-height); flex-shrink: 0; display: flex; align-items: center; justify-content: space-between; gap: 16px; padding: 0 20px; background-color: var(--bg-surface); border-bottom: 1px solid var(--border-color); }
.app-breadcrumb { display: flex; align-items: center; gap: 8px; min-width: 0; font-size: 14px; }
.app-breadcrumb__parent { color: var(--text-muted); text-decoration: none; white-space: nowrap; }
.app-breadcrumb__parent:hover { color: var(--color-primary); }
.app-breadcrumb__sep { color: var(--border-strong); }
.app-breadcrumb__current { font-weight: 600; color: var(--text-primary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.app-topbar__controls { display: flex; align-items: center; gap: 10px; flex-shrink: 0; }
.app-env-select { width: 124px; }
.health-pill { display: inline-flex; align-items: center; gap: 6px; padding: 4px 10px; border: 1px solid var(--border-color); border-radius: 999px; background-color: var(--bg-surface-muted); font-size: 12px; font-weight: 500; cursor: pointer; white-space: nowrap; }
.health-pill:hover { border-color: var(--border-strong); }
.health-pill__dot { width: 7px; height: 7px; border-radius: 50%; }
.health-pill--online { color: var(--status-success-fg); }
.health-pill--online .health-pill__dot { background-color: #16a34a; }
.health-pill--offline { color: var(--status-error-fg); }
.health-pill--offline .health-pill__dot { background-color: #dc2626; }
.user-menu-btn { display: inline-flex; align-items: center; gap: 6px; padding: 3px 9px; border: 1px solid var(--border-color); border-radius: var(--radius-sm); background-color: var(--bg-surface-muted); color: var(--text-primary); font-size: 12px; font-weight: 500; cursor: pointer; white-space: nowrap; max-width: 210px; }
.user-menu-btn:hover { border-color: var(--border-strong); background-color: var(--bg-hover); }
.user-menu-btn__name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 100px; }
.app-content { flex: 1; overflow: auto; min-height: 0; }
:deep(.env-option-label) { display: inline-flex; align-items: center; gap: 6px; }
:deep(.env-option-dot) { width: 6px; height: 6px; border-radius: 50%; flex-shrink: 0; }
</style>
