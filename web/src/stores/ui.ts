import { computed, ref, watch } from 'vue';
import { defineStore } from 'pinia';

export type ThemeMode = 'light' | 'dark';

const STORAGE_KEY = 'etlkit.ui.themeMode';

function readInitialTheme(): ThemeMode {
  try {
    const saved = window.localStorage.getItem(STORAGE_KEY);
    if (saved === 'dark' || saved === 'light') {
      return saved;
    }
  } catch {
    // 隐私模式或存储受限时默认采用浅色主题。
  }
  return 'light';
}

function applyThemeToDocument(mode: ThemeMode) {
  document.documentElement.dataset.theme = mode;
}

/**
 * 全局界面状态 Store：
 * 维护浅色（默认）/ 暗黑主题模式（持久化至 localStorage 并同步至 html[data-theme]），
 * 以及顶栏可选的动态二级面包屑文本（如作业名或运行短 ID）。
 */
export const useUiStore = defineStore('ui', () => {
  const themeMode = ref<ThemeMode>(readInitialTheme());
  const isDark = computed(() => themeMode.value === 'dark');
  const breadcrumbLabel = ref<string | null>(null);

  applyThemeToDocument(themeMode.value);

  watch(themeMode, (next) => {
    applyThemeToDocument(next);
    try {
      window.localStorage.setItem(STORAGE_KEY, next);
    } catch {
      // 忽略本地存储写入异常，不阻塞主题切换。
    }
  });

  function setThemeMode(mode: ThemeMode) {
    themeMode.value = mode;
  }

  function toggleTheme() {
    themeMode.value = themeMode.value === 'dark' ? 'light' : 'dark';
  }

  function setBreadcrumbLabel(label: string | null) {
    breadcrumbLabel.value = label;
  }

  return {
    themeMode,
    isDark,
    breadcrumbLabel,
    setThemeMode,
    toggleTheme,
    setBreadcrumbLabel,
  };
});
