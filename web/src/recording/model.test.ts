// Uses a small in-memory fixture to protect explorer ordering and read-only filters.
import { describe, expect, it } from 'vitest'
import {
  buildRecordingGroups,
  filterRecordingGroups,
  parseRecording,
  type Recording,
} from './model.ts'

/** Gives delivery numbers, start times and journal sequences different orders. */
function example(): Recording {
  const first = {
    number: 4,
    actor: 'alba',
    key: 'repeat',
    body: {
      receiverCode: 'bento',
      amountCents: 100,
      description: 'First posting',
    },
    startedUs: 6,
    endedUs: 50,
    status: 201,
    replayed: false,
    location: '/api/v1/transactions/first',
    answer: { id: 'first' },
  }
  const second = {
    ...first,
    number: 1,
    actor: 'bento',
    key: 'second',
    body: {
      receiverCode: 'cora',
      amountCents: 25,
      description: 'Second posting',
    },
    startedUs: 1,
    endedUs: 30,
    location: '/api/v1/transactions/second',
    answer: { id: 'second' },
  }
  const overdraft = {
    ...first,
    number: 5,
    key: 'large',
    body: { ...first.body, amountCents: 100000 },
    startedUs: 2,
    endedUs: 36,
    status: 422,
    location: null,
    answer: { code: 'insufficient_funds' },
  }
  return {
    version: 1,
    commit: 'a'.repeat(40),
    capturedAtUtc: '2027-01-01T00:00:00+00:00',
    gateReleaseStartedUs: 10,
    postingWaiters: 3,
    duplicateWaiters: 2,
    accounts: [
      { code: 'alba', name: 'Alba', openingCents: 500, finalCents: 400 },
      { code: 'bento', name: 'Bento', openingCents: 100, finalCents: 175 },
      { code: 'cora', name: 'Cora', openingCents: 100, finalCents: 125 },
    ],
    deliveries: [
      second,
      first,
      overdraft,
      { ...first, number: 2, startedUs: 2, endedUs: 52, replayed: true },
      {
        ...overdraft,
        number: 3,
        key: 'second',
        startedUs: 3,
        answer: { code: 'idempotency_key_reused' },
      },
    ],
    entries: [
      {
        sequence: 9,
        transactionId: 'first',
        account: 'alba',
        amountCents: -100,
        balanceAfterCents: 400,
      },
      {
        sequence: 10,
        transactionId: 'first',
        account: 'bento',
        amountCents: 100,
        balanceAfterCents: 200,
      },
      {
        sequence: 12,
        transactionId: 'second',
        account: 'bento',
        amountCents: -25,
        balanceAfterCents: 175,
      },
      {
        sequence: 13,
        transactionId: 'second',
        account: 'cora',
        amountCents: 25,
        balanceAfterCents: 125,
      },
    ],
  }
}

describe('recording explorer model', () => {
  it('uses journal order for postings and initiation order for other replies', () => {
    const data = example()
    expect(parseRecording(data)).toEqual(data)
    const { posted, replies } = buildRecordingGroups(data)
    expect(posted.map((row) => row.delivery.number)).toEqual([4, 1])
    expect(replies.map((row) => row.delivery.number)).toEqual([2, 5, 3])
    expect(replies[0]).toMatchObject({
      outcome: 'replayed',
      originalNumber: 4,
      entries: [],
    })
  })

  it('matches recipients and senders while retaining the recorded entry balance', () => {
    const groups = buildRecordingGroups(example())
    const bento = filterRecordingGroups(groups, 'bento', 'posted')
    expect(
      bento.posted.map(
        (row) =>
          row.entries.find((entry) => entry.account === 'bento')
            ?.balanceAfterCents,
      ),
    ).toEqual([200, 175])
    expect(filterRecordingGroups(groups, 'cora', 'replayed')).toEqual({
      posted: [],
      replies: [],
    })
    expect(
      filterRecordingGroups(groups, '', 'idempotency_key_reused').replies,
    ).toHaveLength(1)
  })

  it('rejects broken links, unknown schema versions and invalid display amounts', () => {
    const data = example()
    expect(parseRecording({ ...data, version: 2 })).toBeNull()
    expect(
      parseRecording({ ...data, commit: 'https://example.com' }),
    ).toBeNull()
    expect(
      parseRecording({ ...data, entries: data.entries.slice(1) }),
    ).toBeNull()
    expect(
      parseRecording({
        ...data,
        deliveries: data.deliveries.filter((delivery) => delivery.number !== 4),
      }),
    ).toBeNull()
    expect(
      parseRecording({
        ...data,
        accounts: [{ ...data.accounts[0], finalCents: Number.NaN }],
      }),
    ).toBeNull()
  })

  it('supports an empty recording without fabricating a receipt', () => {
    const data = { ...example(), accounts: [], deliveries: [], entries: [] }
    expect(parseRecording(data)).toEqual(data)
    expect(buildRecordingGroups(data)).toEqual({ posted: [], replies: [] })
  })

  it('rejects a replay that links to a different actor or key', () => {
    const data = example()
    const deliveries = data.deliveries.map((delivery) =>
      delivery.replayed
        ? {
            ...delivery,
            answer: { id: 'second' },
            location: '/api/v1/transactions/second',
          }
        : delivery,
    )
    expect(parseRecording({ ...data, deliveries })).toBeNull()
    const wrongKey = data.deliveries.map((delivery) =>
      delivery.replayed ? { ...delivery, key: 'different' } : delivery,
    )
    expect(parseRecording({ ...data, deliveries: wrongKey })).toBeNull()
  })
})
