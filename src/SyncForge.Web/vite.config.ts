import { configDefaults, defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';
import tailwind from '@tailwindcss/vite';

export default defineConfig(({ mode }) => {
  const demo = mode === 'browser-demo';
  return {
  base: demo ? '/syncforge-ai/' : '/',

  plugins: [react(), tailwind()],
  server: {
    port: 5174,
    fs: { allow: ['.', '../../samples'] },
    ...(demo ? {} : { proxy: {
      '/api': 'http://localhost:5080',
      '/openapi': 'http://localhost:5080',
    } }),
  },
  build: { outDir: demo ? 'dist-demo' : 'dist', rollupOptions: {
    ...(demo ? { input: {
      landing: 'index.html',
      demo: 'demo/index.html',
    } } : {}),
    output: { manualChunks: { charts: ['recharts'], router: ['react-router-dom'] } } } },
  test: { environment: 'jsdom', exclude: [...configDefaults.exclude, 'browser-tests/**'] },
  };
});
