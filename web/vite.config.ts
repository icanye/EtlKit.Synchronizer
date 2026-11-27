import { fileURLToPath, URL } from 'node:url';
import vue from '@vitejs/plugin-vue';
import { defineConfig } from 'vite';

/**
 * 后端 API 代理目标：默认对齐 src/EtlKit.Synchronizer.Api/Properties/launchSettings.json 的 HTTP 端口 54921，
 * 允许通过环境变量 VITE_API_TARGET 覆盖以便连接远程或自定义端口实例。
 */
const apiTarget = process.env.VITE_API_TARGET ?? 'http://localhost:54921';

export default defineConfig({
  plugins: [vue()],
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  server: {
    host: '127.0.0.1',
    port: 5173,
    strictPort: false,
    proxy: {
      '/api': {
        target: apiTarget,
        changeOrigin: true,
      },
      '/openapi': {
        target: apiTarget,
        changeOrigin: true,
      },
      '/scalar': {
        target: apiTarget,
        changeOrigin: true,
      },
      '/health': {
        target: apiTarget,
        changeOrigin: true,
      },
    },
  },
});
