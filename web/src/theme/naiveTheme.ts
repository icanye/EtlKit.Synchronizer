import type { GlobalThemeOverrides } from 'naive-ui';

const FONT_SANS =
  "-apple-system, BlinkMacSystemFont, 'Segoe UI', 'PingFang SC', 'Microsoft YaHei', sans-serif";
const FONT_MONO = "'JetBrains Mono', 'Cascadia Code', Consolas, 'Courier New', monospace";

/**
 * Naive UI 浅色主题覆写：
 * 精确对齐 tokens.css（#0F62FE 主色、#F6F8FA 画布、#FFFFFF 卡片、#E2E8F0 1px 网格线、8px 圆角及高密度表格）。
 */
export const lightThemeOverrides: GlobalThemeOverrides = {
  common: {
    primaryColor: '#0F62FE',
    primaryColorHover: '#0353E9',
    primaryColorPressed: '#0043CE',
    primaryColorSuppl: '#0F62FE',
    infoColor: '#0F62FE',
    successColor: '#15803D',
    warningColor: '#D97706',
    errorColor: '#DC2626',
    bodyColor: '#F6F8FA',
    cardColor: '#FFFFFF',
    modalColor: '#FFFFFF',
    popoverColor: '#FFFFFF',
    tableColor: '#FFFFFF',
    tableHeaderColor: '#F0F3F6',
    tableColorHover: '#F8FAFC',
    borderColor: '#E2E8F0',
    dividerColor: '#E2E8F0',
    textColorBase: '#0F172A',
    textColor1: '#0F172A',
    textColor2: '#334155',
    textColor3: '#64748B',
    borderRadius: '8px',
    borderRadiusSmall: '6px',
    fontFamily: FONT_SANS,
    fontFamilyMono: FONT_MONO,
    fontSize: '13px',
    fontSizeMedium: '13px',
    fontSizeSmall: '12px',
  },
  DataTable: {
    thPaddingSmall: '8px 10px',
    tdPaddingSmall: '8px 10px',
    thPaddingMedium: '9px 12px',
    tdPaddingMedium: '9px 12px',
    thFontWeight: '600',
    thTextColor: '#334155',
    borderColor: '#E2E8F0',
    borderRadius: '8px',
  },
  Card: {
    borderRadius: '8px',
    borderColor: '#E2E8F0',
    paddingMedium: '16px',
  },
  Drawer: {
    bodyPadding: '16px 20px',
    headerPadding: '14px 20px',
    footerPadding: '12px 20px',
  },
  Modal: {
    borderRadius: '10px',
  },
  Button: {
    borderRadiusMedium: '6px',
    borderRadiusSmall: '6px',
    fontWeight: '500',
  },
  Input: {
    borderRadius: '6px',
  },
};

/**
 * Naive UI 暗黑主题覆写：
 * 与 [data-theme="dark"] CSS 变量保持 1:1 对应，确保抽屉、弹窗与表格在暗黑模式下维持清晰的 1px 层次边界。
 */
export const darkThemeOverrides: GlobalThemeOverrides = {
  common: {
    primaryColor: '#4589FF',
    primaryColorHover: '#78A9FF',
    primaryColorPressed: '#0F62FE',
    primaryColorSuppl: '#4589FF',
    infoColor: '#4589FF',
    successColor: '#4ADE80',
    warningColor: '#FBBF24',
    errorColor: '#F87171',
    bodyColor: '#0D1117',
    cardColor: '#161B22',
    modalColor: '#161B22',
    popoverColor: '#1C222B',
    tableColor: '#161B22',
    tableHeaderColor: '#1F2630',
    tableColorHover: '#212833',
    borderColor: '#30363D',
    dividerColor: '#30363D',
    textColorBase: '#E6EDF3',
    textColor1: '#E6EDF3',
    textColor2: '#C9D1D9',
    textColor3: '#8B949E',
    borderRadius: '8px',
    borderRadiusSmall: '6px',
    fontFamily: FONT_SANS,
    fontFamilyMono: FONT_MONO,
    fontSize: '13px',
    fontSizeMedium: '13px',
    fontSizeSmall: '12px',
  },
  DataTable: {
    thPaddingSmall: '8px 10px',
    tdPaddingSmall: '8px 10px',
    thPaddingMedium: '9px 12px',
    tdPaddingMedium: '9px 12px',
    thFontWeight: '600',
    thTextColor: '#C9D1D9',
    borderColor: '#30363D',
    borderRadius: '8px',
  },
  Card: {
    borderRadius: '8px',
    borderColor: '#30363D',
    paddingMedium: '16px',
  },
  Drawer: {
    bodyPadding: '16px 20px',
    headerPadding: '14px 20px',
    footerPadding: '12px 20px',
  },
  Modal: {
    borderRadius: '10px',
  },
  Button: {
    borderRadiusMedium: '6px',
    borderRadiusSmall: '6px',
    fontWeight: '500',
  },
  Input: {
    borderRadius: '6px',
  },
};
