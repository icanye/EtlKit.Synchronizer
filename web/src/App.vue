<script setup lang="ts">
import { computed } from 'vue';
import {
  NConfigProvider,
  NDialogProvider,
  NMessageProvider,
  darkTheme,
  dateZhCN,
  zhCN,
} from 'naive-ui';
import AppShell from '@/layout/AppShell.vue';
import { useUiStore } from '@/stores/ui';
import { darkThemeOverrides, lightThemeOverrides } from '@/theme/naiveTheme';

const uiStore = useUiStore();

const naiveTheme = computed(() => (uiStore.isDark ? darkTheme : null));
const themeOverrides = computed(() =>
  uiStore.isDark ? darkThemeOverrides : lightThemeOverrides,
);
</script>

<template>
  <NConfigProvider
    :theme="naiveTheme"
    :theme-overrides="themeOverrides"
    :locale="zhCN"
    :date-locale="dateZhCN"
  >
    <NMessageProvider>
      <NDialogProvider>
        <AppShell />
      </NDialogProvider>
    </NMessageProvider>
  </NConfigProvider>
</template>
