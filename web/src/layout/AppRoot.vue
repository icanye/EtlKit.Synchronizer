<script setup lang="ts">
import { computed, onUnmounted } from 'vue';
import { RouterView, useRoute, useRouter } from 'vue-router';
import { NSpin, useMessage } from 'naive-ui';
import { setUnauthorizedHandler } from '@/api/client';
import AppShell from '@/layout/AppShell.vue';
import { useAuthStore } from '@/stores/auth';
import { notifyWarning, registerGlobalMessage } from '@/utils/feedback';

/**
 * 应用根壳层分发器（位于 NMessageProvider / NDialogProvider 内部）：
 * 1. 注册全局 message 桥接与 401 失效拦截器，使路由守卫与 apiClient 可弹出统一主题提示；
 * 2. 独立路由（如 /login）直接渲染 RouterView，且未认证时绝不挂载 AppShell，彻底杜绝未授权业务请求。
 */
const route = useRoute();
const router = useRouter();
const message = useMessage();
const authStore = useAuthStore();

registerGlobalMessage(message);

setUnauthorizedHandler((pathname) => {
  // 冷启动期间 ensureSessionChecked 校验 /api/auth/me 失败由路由守卫静默引导至登录页，不误触发活跃态过期弹窗。
  if (pathname === '/api/auth/me' && !authStore.initialized) {
    return false;
  }

  const currentPath = router.currentRoute.value.fullPath;
  const onLoginPage = router.currentRoute.value.path === '/login';
  authStore.clearLocalSession();

  if (!onLoginPage) {
    notifyWarning('登录已过期或未认证，请重新登录');
    const query =
      currentPath && currentPath !== '/' && !currentPath.startsWith('/login')
        ? { redirect: currentPath }
        : undefined;
    void router.replace({ path: '/login', query });
  }
  return true;
});

onUnmounted(() => {
  registerGlobalMessage(null);
  setUnauthorizedHandler(null);
});

const isStandalone = computed(() => Boolean(route.meta.standalone));
</script>

<template>
  <RouterView v-if="isStandalone" />
  <AppShell v-else-if="authStore.isAuthenticated" />
  <div v-else class="boot-screen" aria-busy="true">
    <NSpin size="medium" />
    <span class="boot-screen__text">正在校验登录会话...</span>
  </div>
</template>

<style scoped>
.boot-screen {
  width: 100%;
  height: 100vh;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 12px;
  background-color: var(--bg-canvas);
}

.boot-screen__text {
  font-size: 13px;
  color: var(--text-muted);
}
</style>
