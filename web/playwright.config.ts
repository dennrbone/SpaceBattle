import { defineConfig } from '@playwright/test'
import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

const client = 'http://127.0.0.1:15173'
const server = 'http://127.0.0.1:18080'
const directory = mkdtempSync(join(tmpdir(), 'spacebattle-browser-'))

export default defineConfig({
  testDir: './e2e',
  timeout: 45_000,
  expect: { timeout: 12_000 },
  workers: 1,
  use: {
    baseURL: client,
    channel: process.env.PLAYWRIGHT_CHROME_CHANNEL,
  },
  webServer: [
    {
      command: 'dotnet run --no-launch-profile --project ../src/SpaceBattle.Server',
      url: server + '/health',
      env: {
        SpaceBattle__Url: server,
        SpaceBattle__SnapshotPath: join(directory, 'state.json'),
        Logging__LogLevel__Default: 'Warning',
      },
      timeout: 60_000,
    },
    {
      command: 'npm run dev -- --port 15173 --strictPort',
      url: client,
      env: { SPACEBATTLE_API_URL: server },
    },
  ],
})
