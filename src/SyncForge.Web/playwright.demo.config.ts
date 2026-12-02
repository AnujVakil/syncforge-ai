import { defineConfig } from '@playwright/test';

const hosted = process.env.SYNCFORGE_DEMO_URL;
const local = 'http://127.0.0.1:15175/syncforge-ai/';
export default defineConfig({
  testDir: './browser-tests',
  outputDir: './browser-tests/test-results',
  timeout: 45_000,
  workers: 1,
  use: {
    baseURL: hosted || local,
    trace: 'retain-on-failure',
    channel: process.env.SYNCFORGE_DEMO_SYSTEM_CHROME === 'true' ? 'chrome' : undefined,
  },
  webServer: hosted ? undefined : {
    command: 'npm exec -- vite preview --mode browser-demo --host 127.0.0.1 --port 15175 --strictPort',
    url: local,
    reuseExistingServer: false,
  },
});
