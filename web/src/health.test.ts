/** Protects the browser contract with the same-origin API. */
import { afterEach, expect, it, vi } from 'vitest'
import { readApiHealth } from './health.ts'

afterEach(() => vi.unstubAllGlobals())

it('reads the health endpoint through the proxy and passes the cancellation signal', async () => {
  const fetch = vi.fn().mockResolvedValue(Response.json({ status: 'ok' }))
  vi.stubGlobal('fetch', fetch)
  const { signal } = new AbortController()

  await expect(readApiHealth(signal)).resolves.toBe(true)
  expect(fetch).toHaveBeenCalledWith('/api/v1/health', { signal })
})

it('does not treat an HTTP failure as healthy even when the body says ok', async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn().mockResolvedValue(Response.json({ status: 'ok' }, { status: 503 })),
  )

  await expect(readApiHealth(new AbortController().signal)).resolves.toBe(false)
})
