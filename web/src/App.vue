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
import AppRoot from '@/layout/AppRoot.vue';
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
        <AppRoot />
      </NDialogProvider>
    </NMessageProvider>
  </NConfigProvider>
</template>
