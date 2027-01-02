/** Tests the real client boundary with controlled HTTP responses. */
import { expect, it, vi } from 'vitest'
import { createHttpWalletClient } from './http-wallet-client.ts'

const intentKey = crypto.randomUUID()
const reviewedTransfer = {
  receiverCode: 'bento',
  amountCents: 1250,
  description: 'Lunch',
}
const transferReceipt = {
  id: 'transfer',
  kind: 'transfer',
  description: reviewedTransfer.description,
  businessDate: '2027-01-02',
  createdAt: '2027-01-02T11:42:00Z',
  entry: { id: 1, amountCents: -1250, balanceAfterCents: 48_750 },
  counterpartyName: 'Bento',
}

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

it('scopes each statement read to the displayed actor without rounding its cursor', async () => {
  const cursor = '9223372036854775807'
  const page = { items: [transferReceipt], nextCursor: cursor }
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json(page))
    .mockResolvedValueOnce(Response.json({ items: [], nextCursor: null }))
  const client = createHttpWalletClient(fetcher)
  const { signal } = new AbortController()
  await expect(
    client.readStatement('alba', undefined, signal),
  ).resolves.toEqual({ ok: true, value: page })
  await expect(client.readStatement('alba', cursor, signal)).resolves.toEqual({
    ok: true,
    value: { items: [], nextCursor: null },
  })
  const init = {
    credentials: 'same-origin',
    redirect: 'error',
    headers: { 'Expected-Actor': 'alba' },
    signal,
  }
  expect(fetcher.mock.calls).toEqual([
    ['/api/v1/account/entries', init],
    [`/api/v1/account/entries?cursor=${cursor}`, init],
  ])
})

it('rejects a malformed statement page before showing its balance or moving its cursor', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(
      Response.json({
        items: [transferReceipt],
        nextCursor: '9223372036854775808',
      }),
    )
    .mockResolvedValueOnce(
      Response.json({
        items: [
          {
            ...transferReceipt,
            entry: { ...transferReceipt.entry, balanceAfterCents: 1.5 },
          },
        ],
        nextCursor: null,
      }),
    )
  const client = createHttpWalletClient(fetcher)
  await expect(client.readStatement('alba')).resolves.toEqual({
    ok: false,
    error: { kind: 'protocol' },
  })
  await expect(client.readStatement('alba')).resolves.toEqual({
    ok: false,
    error: { kind: 'protocol' },
  })
})

it('sends the displayed actor on detail requests and rejects a different receipt', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json(transferReceipt))
    .mockResolvedValueOnce(
      Response.json({ ...transferReceipt, id: 'other-transaction' }),
    )
    .mockResolvedValueOnce(
      Response.json({ code: 'session_changed' }, { status: 409 }),
    )
  const client = createHttpWalletClient(fetcher)
  const { signal } = new AbortController()
  await expect(
    client.readTransaction('alba', transferReceipt.id, signal),
  ).resolves.toEqual({ ok: true, value: transferReceipt })
  expect(fetcher).toHaveBeenNthCalledWith(1, '/api/v1/transactions/transfer', {
    credentials: 'same-origin',
    redirect: 'error',
    headers: { 'Expected-Actor': 'alba' },
    signal,
  })
  await expect(
    client.readTransaction('alba', transferReceipt.id),
  ).resolves.toEqual({ ok: false, error: { kind: 'protocol' } })
  await expect(
    client.readTransaction('alba', transferReceipt.id),
  ).resolves.toMatchObject({ ok: false, error: { code: 'session_changed' } })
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

it('sends the reviewed key and exact transfer once even when the connection fails', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockRejectedValue(new TypeError('connection dropped'))
  const client = createHttpWalletClient(fetcher)
  const transfer = {
    receiverCode: 'bento',
    amountCents: 1250,
    description: 'Shared lunch',
  }

  await expect(
    client.sendTransfer('alba', transfer, intentKey),
  ).resolves.toEqual({
    ok: false,
    error: { kind: 'transport' },
  })
  expect(fetcher).toHaveBeenCalledTimes(1)
  const [path, init] = fetcher.mock.calls[0] ?? []
  expect(path).toBe('/api/v1/transfers')
  expect(init?.method).toBe('POST')
  expect(init?.body).toBe(JSON.stringify(transfer))
  const headers = new Headers(init?.headers)
  expect(headers.get('expected-actor')).toBe('alba')
  expect(headers.get('idempotency-key')).toBe(intentKey)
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

it('classifies a receipt stream that fails after 201 without retrying the POST', async () => {
  const failure = new ReadableStream({
    start: (stream) => stream.error(new Error('disconnected')),
  })
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValue(new Response(failure, { status: 201 }))
  const draft = {
    receiverCode: 'bento',
    amountCents: 1250,
    description: 'Lunch',
  }
  await expect(
    createHttpWalletClient(fetcher).sendTransfer('alba', draft, intentKey),
  ).resolves.toEqual({
    ok: false,
    error: { kind: 'transport' },
  })
  expect(fetcher).toHaveBeenCalledTimes(1)
})

it('requires a valid receipt even when the server marks it as replayed', async () => {
  const fetcher = vi
    .fn<typeof fetch>()
    .mockResolvedValueOnce(
      Response.json(
        { ...transferReceipt, counterpartyName: null },
        { status: 201 },
      ),
    )
    .mockResolvedValueOnce(
      Response.json(
        { ...transferReceipt, counterpartyName: undefined },
        {
          status: 201,
          headers: { 'Idempotency-Replayed': 'true' },
        },
      ),
    )
  const client = createHttpWalletClient(fetcher)
  await expect(
    client.sendTransfer('alba', reviewedTransfer, intentKey),
  ).resolves.toMatchObject({
    ok: true,
    value: { counterpartyName: null },
  })
  await expect(
    client.sendTransfer('alba', reviewedTransfer, intentKey),
  ).resolves.toEqual({
    ok: false,
    error: { kind: 'protocol' },
  })
})

it.each([null, 'true', 'TRUE', 'true, true'])(
  'keeps ordinary receipts compatible and marks replay only for exact true (%s)',
  async (marker) => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      Response.json(transferReceipt, {
        status: 201,
        headers:
          marker === null ? undefined : { 'Idempotency-Replayed': marker },
      }),
    )
    const client = createHttpWalletClient(fetcher)

    await expect(
      client.sendTransfer('alba', reviewedTransfer, intentKey),
    ).resolves.toStrictEqual(
      marker === 'true'
        ? { ok: true, value: transferReceipt, replayed: true }
        : { ok: true, value: transferReceipt },
    )
    expect(fetcher).toHaveBeenCalledTimes(1)
  },
)

it.each([
  [409, 'request_in_progress', '2', 2],
  [429, 'transfer_queue_full', '1', 1],
  [429, 'transfer_queue_full', null, undefined],
  [429, 'unknown', '1', undefined],
  [503, 'database_busy', '60', 60],
  [503, 'database_busy', '0', 0],
  [409, 'request_in_progress', null, undefined],
  [409, 'request_in_progress', '-2', undefined],
  [409, 'request_in_progress', '1.5', undefined],
  [503, 'database_busy', '61', undefined],
  [503, 'database_busy', '9007199254740993', undefined],
  [503, 'database_busy', '2, 3', undefined],
  [409, 'session_changed', '2', undefined],
])(
  'preserves only valid retry delay hints (%s %s %s)',
  async (status, code, hint, seconds) => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      Response.json(
        { code, requestId: 'local-request', detail: 'An internal message' },
        {
          status,
          headers: hint === null ? undefined : { 'Retry-After': hint },
        },
      ),
    )
    const client = createHttpWalletClient(fetcher)

    await expect(
      client.sendTransfer('alba', reviewedTransfer, intentKey),
    ).resolves.toStrictEqual({
      ok: false,
      error: {
        kind: 'http',
        status,
        code,
        requestId: 'local-request',
        ...(seconds === undefined ? {} : { retryAfterSeconds: seconds }),
      },
    })
    expect(fetcher).toHaveBeenCalledTimes(1)
  },
)
