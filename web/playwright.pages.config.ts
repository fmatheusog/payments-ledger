/** Runs only the read-only suite, against the exact static output or its public deployment. */
import { defineConfig, devices } from '@playwright/test'

const published = process.env.LEDGER_DEMO_ORIGIN
const loopback = 'http://127.0.0.1:4246/payments-ledger/'
if (
  published &&
  published !== 'https://fmatheusog.github.io/payments-ledger/'
) {
  throw new Error('Expected the Payments Ledger GitHub Pages URL')
}

export default defineConfig({
  testDir: './tests/browser',
  testMatch: 'recording.e2e.ts',
  outputDir: './TestResults/pages',
  forbidOnly: Boolean(process.env.CI),
  workers: 1,
  retries: 0,
  use: {
    ...devices['Desktop Chrome'],
    baseURL: published || loopback,
    trace: 'off',
  },
  webServer: published
    ? undefined
    : {
        command:
          'pnpm exec vite preview --mode demo --host 127.0.0.1 --port 4246 --strictPort',
        url: loopback,
        reuseExistingServer: false,
      },
})
