// Turns recorded HTTP and journal observations into read-only rows for the explorer.

type Account = {
  code: string
  name: string
  openingCents: number
  finalCents: number
}

type Entry = {
  sequence: number
  transactionId: string
  account: string
  amountCents: number
  balanceAfterCents: number
}

type Delivery = {
  number: number
  actor: string
  key: string
  body: { receiverCode: string; amountCents: number; description: string }
  startedUs: number
  endedUs: number
  status: number
  replayed: boolean
  location: string | null
  answer: Record<string, unknown>
}

export type Recording = {
  version: 1
  commit: string
  capturedAtUtc: string
  gateReleaseStartedUs: number
  postingWaiters: number
  duplicateWaiters: number
  accounts: Account[]
  deliveries: Delivery[]
  entries: Entry[]
}

export type Outcome =
  | 'all'
  | 'posted'
  | 'replayed'
  | 'insufficient_funds'
  | 'idempotency_key_reused'
export type RecordingRow = {
  delivery: Delivery
  entries: Entry[]
  outcome: Exclude<Outcome, 'all'>
  originalNumber?: number
}
export type RecordingGroups = {
  posted: RecordingRow[]
  replies: RecordingRow[]
}

/** Checks the downloaded structure before presenting a date, source link, or receipt. */
export function parseRecording(value: unknown): Recording | null {
  if (
    !isObject(value) ||
    value.version !== 1 ||
    typeof value.commit !== 'string' ||
    !/^[0-9a-f]{40}$/i.test(value.commit) ||
    typeof value.capturedAtUtc !== 'string' ||
    !/(?:Z|\+00:00)$/.test(value.capturedAtUtc) ||
    !Number.isFinite(Date.parse(value.capturedAtUtc)) ||
    !isCount(value.gateReleaseStartedUs) ||
    !isCount(value.postingWaiters) ||
    !isCount(value.duplicateWaiters) ||
    !Array.isArray(value.accounts) ||
    !value.accounts.every(isAccount) ||
    !Array.isArray(value.deliveries) ||
    !value.deliveries.every(isDelivery) ||
    !Array.isArray(value.entries) ||
    !value.entries.every(isEntry)
  ) {
    return null
  }

  const accounts = new Set(value.accounts.map((account) => account.code))
  const numbers = new Set(value.deliveries.map((delivery) => delivery.number))
  if (
    accounts.size !== value.accounts.length ||
    numbers.size !== value.deliveries.length ||
    value.deliveries.some(
      (delivery) =>
        !accounts.has(delivery.actor) ||
        !accounts.has(delivery.body.receiverCode),
    ) ||
    value.entries.some(
      (entry, index, entries) =>
        !accounts.has(entry.account) ||
        entry.sequence <= (entries[index - 1]?.sequence ?? 0),
    )
  ) {
    return null
  }
  // The .NET verifier owns the financial invariants. This check protects rendering and receipt links.
  const recording: Recording = {
    version: value.version,
    commit: value.commit,
    capturedAtUtc: value.capturedAtUtc,
    gateReleaseStartedUs: value.gateReleaseStartedUs,
    postingWaiters: value.postingWaiters,
    duplicateWaiters: value.duplicateWaiters,
    accounts: value.accounts,
    deliveries: value.deliveries,
    entries: value.entries,
  }
  const groups = buildRecordingGroups(recording)
  if (
    groups.posted.some((row) => row.entries.length !== 2) ||
    groups.posted.length * 2 !== recording.entries.length ||
    groups.replies.some(
      (row) => row.outcome === 'replayed' && row.originalNumber === undefined,
    ) ||
    new Set(groups.posted.map((row) => row.delivery.answer.id)).size !==
      groups.posted.length
  ) {
    return null
  }
  return recording
}

/** Gives posted transfers journal order and other responses request-start order. */
export function buildRecordingGroups(recording: Recording): RecordingGroups {
  const entriesByTransaction = Map.groupBy(
    recording.entries,
    (entry) => entry.transactionId,
  )
  const originals = new Map(
    recording.deliveries
      .filter((delivery) => delivery.status === 201 && !delivery.replayed)
      .map((delivery) => [delivery.answer.id, delivery]),
  )
  const rows = recording.deliveries.map((delivery): RecordingRow => {
    if (delivery.replayed) {
      const original = originals.get(delivery.answer.id)
      // An ID in an invalid response must never link to another actor's recorded receipt.
      const sameKey =
        original?.actor === delivery.actor && original.key === delivery.key
      return {
        delivery,
        outcome: 'replayed',
        entries: [],
        originalNumber: sameKey ? original.number : undefined,
      }
    }
    if (delivery.status === 201) {
      return {
        delivery,
        outcome: 'posted',
        entries: entriesByTransaction.get(String(delivery.answer.id)) ?? [],
      }
    }
    const outcome =
      delivery.answer.code === 'insufficient_funds'
        ? 'insufficient_funds'
        : 'idempotency_key_reused'
    return { delivery, outcome, entries: [] }
  })
  return {
    posted: rows
      .filter((row) => row.outcome === 'posted')
      .sort(
        (left, right) =>
          (left.entries[0]?.sequence ?? 0) - (right.entries[0]?.sequence ?? 0),
      ),
    replies: rows
      .filter((row) => row.outcome !== 'posted')
      .sort(
        (left, right) =>
          left.delivery.startedUs - right.delivery.startedUs ||
          left.delivery.number - right.delivery.number,
      ),
  }
}

/** Matches the account in either role without changing order or recomputing its balance. */
export function filterRecordingGroups(
  groups: RecordingGroups,
  account: string,
  outcome: Outcome,
): RecordingGroups {
  const matches = (row: RecordingRow) =>
    (account === '' ||
      row.delivery.actor === account ||
      row.delivery.body.receiverCode === account) &&
    (outcome === 'all' || row.outcome === outcome)
  return {
    posted: groups.posted.filter(matches),
    replies: groups.replies.filter(matches),
  }
}

/** Identifies JSON objects that can be inspected without assuming a class or prototype. */
function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

/** Accepts only nonnegative integers that JavaScript can represent exactly. */
function isCount(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
}

/** Protects the account selector and the recorded balance values from malformed data. */
function isAccount(value: unknown): value is Account {
  return (
    isObject(value) &&
    typeof value.code === 'string' &&
    value.code.length > 0 &&
    typeof value.name === 'string' &&
    isCount(value.openingCents) &&
    isCount(value.finalCents)
  )
}

/** Keeps the visible amounts, IDs and transaction relationships usable at render time. */
function isEntry(value: unknown): value is Entry {
  return (
    isObject(value) &&
    isCount(value.sequence) &&
    typeof value.transactionId === 'string' &&
    typeof value.account === 'string' &&
    Number.isSafeInteger(value.amountCents) &&
    isCount(value.balanceAfterCents)
  )
}

/** Allows only response kinds understood by this version of the explorer. */
function isDelivery(value: unknown): value is Delivery {
  if (
    !isObject(value) ||
    !isCount(value.number) ||
    value.number === 0 ||
    typeof value.actor !== 'string' ||
    typeof value.key !== 'string' ||
    !isObject(value.body) ||
    typeof value.body.receiverCode !== 'string' ||
    typeof value.body.description !== 'string' ||
    !isCount(value.body.amountCents) ||
    !isCount(value.startedUs) ||
    !isCount(value.endedUs) ||
    value.endedUs <= value.startedUs ||
    typeof value.replayed !== 'boolean' ||
    !isObject(value.answer)
  ) {
    return false
  }
  if (value.status === 201) {
    return (
      typeof value.answer.id === 'string' &&
      value.location === `/api/v1/transactions/${value.answer.id}`
    )
  }
  return (
    value.status === 422 &&
    value.location === null &&
    !value.replayed &&
    (value.answer.code === 'insufficient_funds' ||
      value.answer.code === 'idempotency_key_reused')
  )
}
