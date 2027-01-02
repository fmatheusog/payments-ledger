/** Points browser tests only at the fresh loopback fixture created by wallet-browser.mjs. */
import { defineConfig, devices } from '@playwright/test'

const baseURL = process.env.LEDGER_BROWSER_ORIGIN
if (!baseURL || !/^http:\/\/127\.0\.0\.1:\d{1,5}$/.test(baseURL)) {
  throw new Error(
    'Run the wallet browser tests through node tests/wallet-browser.mjs',
  )
}

export default defineConfig({
  testDir: './tests/browser',
  testMatch: '**/*.e2e.ts',
  outputDir: './TestResults/browser',
  forbidOnly: Boolean(process.env.CI),
  workers: 1,
  retries: 0,
  use: {
    ...devices['Desktop Chrome'],
    baseURL,
    trace: 'off',
  },
})
