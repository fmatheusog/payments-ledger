/** Tests the real client boundary with controlled HTTP responses. */
import { expect, it, vi } from 'vitest'
import { createHttpWalletClient } from './http-wallet-client.ts'

it('reads balance with the displayed actor and forwards cancellation', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValue(Response.json({ balanceCents: 42_000 }))
  const client = createHttpWalletClient(fetcher)
  const { signal } = new AbortController()

  await expect(client.readBalance('bento', signal)).resolves.toEqual({
    ok: true,
    value: { balanceCents: 42_000 },
  })
  expect(fetcher).toHaveBeenCalledWith('/api/v1/account', {
    credentials: 'same-origin',
    redirect: 'error',
    headers: { 'Expected-Actor': 'bento' },
    signal,
  })
})

it('recovers the current session without sending the actor from a stale page', async () => {
  const session = { actor: 'bento', role: 'customer', name: 'Bento' }
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(
      Response.json({ code: 'session_required' }, { status: 401 }),
    )
    .mockResolvedValueOnce(Response.json(session))
  const client = createHttpWalletClient(fetcher)

  await expect(client.readSession()).resolves.toEqual({ ok: true, value: null })
  await expect(client.readSession()).resolves.toEqual({
    ok: true,
    value: session,
  })
  expect(fetcher).toHaveBeenLastCalledWith('/api/v1/session', {
    credentials: 'same-origin',
    redirect: 'error',
    signal: undefined,
  })
})

it('keeps the refusal code and request ID without exposing server text', async () => {
  const client = createHttpWalletClient(
    vi.fn<typeof fetch>().mockResolvedValue(
      Response.json(
        {
          code: 'session_changed',
          requestId: 'local-request',
          detail: 'An internal message',
        },
        { status: 409 },
      ),
    ),
  )

  await expect(client.readBalance('alba')).resolves.toEqual({
    ok: false,
    error: {
      kind: 'http',
      status: 409,
      code: 'session_changed',
      requestId: 'local-request',
    },
  })
})

it('prohibits unsafe amounts in successful API data and preserves non-JSON error status', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(
      Response.json({ balanceCents: Number.MAX_SAFE_INTEGER + 1 }),
    )
    .mockResolvedValueOnce(new Response('unavailable', { status: 503 }))
  const client = createHttpWalletClient(fetcher)

  await expect(client.readBalance('alba')).resolves.toEqual({
    ok: false,
    error: { kind: 'protocol' },
  })
  await expect(client.readBalance('alba')).resolves.toMatchObject({
    ok: false,
    error: { kind: 'http', status: 503, code: 'http_error' },
  })
})

it('propagates cancellation instead of reporting a failed request', async () => {
  const controller = new AbortController()
  controller.abort()
  const client = createHttpWalletClient(
    vi.fn<typeof fetch>().mockRejectedValue(controller.signal.reason),
  )

  await expect(client.readBalance('alba', controller.signal)).rejects.toBe(
    controller.signal.reason,
  )
})

it('signs out only the actor displayed by the page', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValue(
      Response.json({ code: 'session_changed' }, { status: 409 }),
    )
  await expect(
    createHttpWalletClient(fetcher).endSession('alba'),
  ).resolves.toMatchObject({
    ok: false,
    error: { code: 'session_changed', status: 409 },
  })
  expect(fetcher.mock.calls[0]?.[1]).toMatchObject({
    method: 'DELETE',
    headers: { 'Expected-Actor': 'alba' },
  })
})
