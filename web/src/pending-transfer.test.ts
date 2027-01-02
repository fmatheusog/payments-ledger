/** Exercises pending transfers at the storage boundary without a browser or network. */
import { expect, it, vi } from 'vitest'
import {
  createPendingTransferStore,
  type PendingTransfer,
} from './pending-transfer.ts'

/** Supplies the part of sessionStorage that survives a simulated reload. */
function tabStorage() {
  const entries = new Map<string, string>()
  return {
    entries,
    getItem: (key: string) => entries.get(key) ?? null,
    setItem: vi.fn((key: string, value: string) => entries.set(key, value)),
    removeItem: vi.fn((key: string) => entries.delete(key)),
  }
}

/** Models a reviewed transfer with exact cents and significant description whitespace. */
function review(actor = 'alba'): PendingTransfer {
  return {
    actor,
    idempotencyKey: crypto.randomUUID(),
    recipientName: 'Cora das Flores',
    transfer: {
      receiverCode: 'cora',
      amountCents: 1_250,
      description: '  Almoço e café  ',
    },
  }
}

it('preserves the reviewed values across a reload and isolates actors in the same tab', () => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const alba = review()
  const bento = { ...review('bento'), idempotencyKey: alba.idempotencyKey }
  expect(store.save(alba)).toBe('saved')
  expect(store.read('bento')).toEqual({ kind: 'missing' })
  expect(store.save(bento)).toBe('saved')

  const reopened = createPendingTransferStore(() => storage)
  expect(reopened.read('alba')).toEqual({ kind: 'pending', value: alba })
  expect(reopened.read('bento')).toEqual({ kind: 'pending', value: bento })
  expect(reopened.clear('alba', alba.idempotencyKey)).toBe('cleared')
  expect(reopened.read('bento')).toEqual({ kind: 'pending', value: bento })
})

it('keeps the original slot when a different intent or changed body tries to replace it', () => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const original = review()
  expect(store.save(original)).toBe('saved')
  expect(store.save(review())).toBe('conflict')
  expect(
    store.save({
      ...original,
      transfer: { ...original.transfer, amountCents: 1 },
    }),
  ).toBe('conflict')
  expect(store.save({ ...original, transfer: { ...original.transfer } })).toBe(
    'saved',
  )
  expect(storage.setItem).toHaveBeenCalledTimes(1)
  expect(store.read('alba')).toEqual({ kind: 'pending', value: original })
})

it('does not let a late answer remove a new pending key', () => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const old = review()
  const newer = review()
  expect(store.save(old)).toBe('saved')
  expect(store.clear('alba', old.idempotencyKey)).toBe('cleared')
  expect(store.save(newer)).toBe('saved')
  expect(store.clear('alba', old.idempotencyKey)).toBe('conflict')
  expect(store.read('alba')).toEqual({ kind: 'pending', value: newer })
  expect(store.clear('alba', newer.idempotencyKey)).toBe('cleared')
  expect(store.clear('alba', newer.idempotencyKey)).toBe('missing')
})

it.each([
  ['malformed JSON', '{'],
  ['an unknown schema version', JSON.stringify({ ...review(), version: 2 })],
  ['an actor mismatch', JSON.stringify({ ...review('bento'), version: 1 })],
  [
    'a missing recipient label',
    JSON.stringify({ ...review(), recipientName: '', version: 1 }),
  ],
  [
    'an invalid key',
    JSON.stringify({ ...review(), idempotencyKey: 'wrong', version: 1 }),
  ],
  [
    'an incomplete request',
    JSON.stringify({ ...review(), transfer: {}, version: 1 }),
  ],
])('preserves the stored data if it contains %s', (_condition, raw) => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const original = review()
  expect(store.save(original)).toBe('saved')
  const slot = [...storage.entries.keys()][0]
  if (slot === undefined) throw new Error('Expected an actor slot')
  storage.entries.set(slot, raw)

  expect(store.read('alba')).toEqual({ kind: 'invalid' })
  expect(store.save(review())).toBe('invalid')
  expect(store.clear('alba', original.idempotencyKey)).toBe('invalid')
  expect(storage.entries.get(slot)).toBe(raw)
})

it('requires an exact UUID with no trailing characters', () => {
  const store = createPendingTransferStore(tabStorage)
  const original = review()
  expect(
    store.save({ ...original, idempotencyKey: `${original.idempotencyKey}\n` }),
  ).toBe('invalid')
})

it.each([
  { amountCents: 0 },
  { amountCents: 1.5 },
  { amountCents: 100_000_001 },
  { receiverCode: ' '.repeat(4) },
  { receiverCode: 'r'.repeat(65) },
  { description: 'x'.repeat(201) },
  { description: 'x\0y' },
])('rejects request fields outside the wallet input bounds', (fields) => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const original = review()
  expect(
    store.save({ ...original, transfer: { ...original.transfer, ...fields } }),
  ).toBe('invalid')
  expect(store.read('alba')).toEqual({ kind: 'missing' })
})

it('reports blocked access lazily and keeps the caller from relying on storage', () => {
  const accessStorage = vi.fn(() => {
    throw new DOMException('Storage blocked', 'SecurityError')
  })
  const store = createPendingTransferStore(accessStorage)
  expect(accessStorage).not.toHaveBeenCalled()
  expect(store.read('alba')).toEqual({ kind: 'unavailable' })
  expect(store.save(review())).toBe('unavailable')
  expect(store.clear('alba', crypto.randomUUID())).toBe('unavailable')
})

it('reports a failed write or removal without treating the intent as saved or cleared', () => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const original = review()
  storage.setItem.mockImplementationOnce(() => {
    throw new DOMException('Quota reached', 'QuotaExceededError')
  })
  expect(store.save(original)).toBe('unavailable')
  expect(store.read('alba')).toEqual({ kind: 'missing' })

  expect(store.save(original)).toBe('saved')
  storage.removeItem.mockImplementationOnce(() => {
    throw new DOMException('Storage blocked', 'SecurityError')
  })
  expect(store.clear('alba', original.idempotencyKey)).toBe('unavailable')
  expect(store.read('alba')).toEqual({ kind: 'pending', value: original })
})

it.each(['receipt_mismatch', 'key_reused'] as const)(
  'restores the exact intent with its %s marker without rewriting another actor',
  (reason) => {
    const storage = tabStorage()
    const store = createPendingTransferStore(() => storage)
    const alba = review()
    const bento = review('bento')
    expect(store.save(alba)).toBe('saved')
    expect(store.save(bento)).toBe('saved')
    expect(store.markInconsistent('bento', alba.idempotencyKey, reason)).toBe(
      false,
    )
    expect(store.markInconsistent('alba', alba.idempotencyKey, reason)).toBe(
      true,
    )

    const reopened = createPendingTransferStore(() => storage)
    expect(reopened.read('alba')).toEqual({
      kind: 'pending',
      value: alba,
      inconsistency: reason,
    })
    expect(reopened.read('bento')).toEqual({ kind: 'pending', value: bento })
    expect(reopened.save(alba)).toBe('conflict')
    expect(reopened.clear('alba', bento.idempotencyKey)).toBe('conflict')
    expect(reopened.read('alba')).toMatchObject({ inconsistency: reason })
  },
)

it('leaves an unknown stop marker intact and prevents it from becoming a retryable request', () => {
  const storage = tabStorage()
  const store = createPendingTransferStore(() => storage)
  const intent = review()
  const raw = JSON.stringify({
    ...intent,
    version: 1,
    inconsistency: 'unrecognized',
  })
  storage.entries.set('payments-ledger:pending-transfer:alba', raw)
  expect(store.read('alba')).toEqual({ kind: 'invalid' })
  expect(store.save(intent)).toBe('invalid')
  expect(
    store.markInconsistent('alba', intent.idempotencyKey, 'key_reused'),
  ).toBe(false)
  expect(storage.getItem('payments-ledger:pending-transfer:alba')).toBe(raw)
})
