import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';
import tailwind from '@tailwindcss/vite';

export default defineConfig({
  plugins: [react(), tailwind()],
  server: {
    port: 5174,
    proxy: {
      '/api': 'http://localhost:5080',
      '/openapi': 'http://localhost:5080',
    },
  },
  build: { rollupOptions: { output: { manualChunks: { charts: ['recharts'], router: ['react-router-dom'] } } } },
  test: { environment: 'jsdom' },
});
