import { defineConfig } from 'vitest/config'
import vue from '@vitejs/plugin-vue'

const backend = process.env.SPACEBATTLE_API_URL ?? 'http://127.0.0.1:8080'

export default defineConfig({
  plugins: [vue()],
  server: { proxy: { '/api': backend } },
  preview: { proxy: { '/api': backend } },
  test: { environment: 'jsdom', include: ['src/**/*.test.ts'] },
})
