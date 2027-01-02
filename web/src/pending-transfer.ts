/** Keeps an exact reviewed request available for safe recovery within its browser tab. */
import type { TransferRequest } from './api/generated/types.gen.ts'

/** The actor and recipient label bind the saved request to the review shown to the customer. */
export type PendingTransfer = {
  actor: string
  idempotencyKey: string
  recipientName: string
  transfer: TransferRequest & { receiverCode: string; description: string }
}

export type TransferInconsistency = 'receipt_mismatch' | 'key_reused'

type ReadResult =
  | {
      kind: 'pending'
      value: PendingTransfer
      inconsistency?: TransferInconsistency
    }
  | { kind: 'missing' | 'invalid' | 'unavailable' }
type SaveResult = 'saved' | 'conflict' | 'invalid' | 'unavailable'
type ClearResult =
  'cleared' | 'missing' | 'conflict' | 'invalid' | 'unavailable'
type SessionStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>

const version = 1
const prefix = 'payments-ledger:pending-transfer:'
const uuidV4 =
  /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i

/** Defers storage access to each operation because browsers can block even the property getter. */
export function createPendingTransferStore(
  accessStorage: () => SessionStorage = () => window.sessionStorage,
) {
  return {
    /** Reads only the slot belonging to the actor established by the current session. */
    read(actor: string): ReadResult {
      try {
        return readStored(accessStorage(), actor)
      } catch {
        return { kind: 'unavailable' }
      }
    },

    /** Persists a new intent before any POST, without replacing an unresolved transfer. */
    save(intent: PendingTransfer): SaveResult {
      const validated = parseIntent(intent, intent.actor)
      if (!validated) return 'invalid'

      try {
        const storage = accessStorage()
        const current = readStored(storage, intent.actor)
        if (current.kind === 'pending')
          return !current.inconsistency && sameIntent(current.value, validated)
            ? 'saved'
            : 'conflict'
        if (current.kind !== 'missing') return current.kind

        storage.setItem(
          prefix + intent.actor,
          JSON.stringify({ ...validated, version }),
        )
        return 'saved'
      } catch {
        return 'unavailable'
      }
    },

    /** Stops automatic retries for the matching actor and key without changing the reviewed request. */
    markInconsistent(
      actor: string,
      idempotencyKey: string,
      inconsistency: TransferInconsistency,
    ): boolean {
      try {
        const storage = accessStorage()
        const current = readStored(storage, actor)
        if (
          current.kind !== 'pending' ||
          current.value.idempotencyKey !== idempotencyKey
        )
          return false
        if (current.inconsistency) return true

        storage.setItem(
          prefix + actor,
          JSON.stringify({ ...current.value, version, inconsistency }),
        )
        return true
      } catch {
        return false
      }
    },

    /** Clears the settled key only if it still identifies the pending transfer in that slot. */
    clear(actor: string, idempotencyKey: string): ClearResult {
      try {
        const storage = accessStorage()
        const current = readStored(storage, actor)
        if (current.kind !== 'pending') return current.kind
        if (current.value.idempotencyKey !== idempotencyKey) return 'conflict'

        storage.removeItem(prefix + actor)
        return 'cleared'
      } catch {
        return 'unavailable'
      }
    },
  }
}

/** Leaves corrupt or unrecognized records intact so their intents cannot be overwritten. */
function readStored(storage: SessionStorage, actor: string): ReadResult {
  if (!validText(actor, 64)) return { kind: 'invalid' }
  const raw = storage.getItem(prefix + actor)
  if (raw === null) return { kind: 'missing' }

  let stored: unknown
  try {
    stored = JSON.parse(raw)
  } catch {
    return { kind: 'invalid' }
  }
  if (!isRecord(stored) || stored.version !== version)
    return { kind: 'invalid' }

  const value = parseIntent(stored, actor)
  if (!value) return { kind: 'invalid' }
  const inconsistency = stored.inconsistency
  if (inconsistency === undefined) return { kind: 'pending', value }
  if (inconsistency !== 'receipt_mismatch' && inconsistency !== 'key_reused')
    return { kind: 'invalid' }
  return { kind: 'pending', value, inconsistency }
}

/** Validates stored fields against the wallet input bounds without rewriting their values. */
function parseIntent(value: unknown, actor: string): PendingTransfer | null {
  if (!validText(actor, 64) || !isRecord(value) || value.actor !== actor)
    return null

  const { idempotencyKey, recipientName, transfer } = value
  if (
    typeof idempotencyKey !== 'string' ||
    idempotencyKey.length !== 36 ||
    !uuidV4.test(idempotencyKey) ||
    !validText(recipientName) ||
    !isRecord(transfer)
  )
    return null

  const { receiverCode, amountCents, description } = transfer
  if (
    !validText(receiverCode, 64) ||
    typeof amountCents !== 'number' ||
    !Number.isSafeInteger(amountCents) ||
    amountCents < 1 ||
    amountCents > 100_000_000 ||
    !validText(description, 200)
  )
    return null

  return {
    actor,
    idempotencyKey,
    recipientName,
    transfer: { receiverCode, amountCents, description },
  }
}

/** Recognizes object values before inspecting fields from untrusted browser storage. */
function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

/** Checks presence and optional input limits while keeping significant whitespace in the request. */
function validText(value: unknown, maxLength?: number): value is string {
  return (
    typeof value === 'string' &&
    value.trim().length > 0 &&
    (maxLength === undefined || value.length <= maxLength) &&
    !value.includes('\0')
  )
}

/** Treats a resave as a no-op only when it preserves the exact original review. */
function sameIntent(left: PendingTransfer, right: PendingTransfer): boolean {
  return (
    left.idempotencyKey === right.idempotencyKey &&
    left.recipientName === right.recipientName &&
    left.transfer.receiverCode === right.transfer.receiverCode &&
    left.transfer.amountCents === right.transfer.amountCents &&
    left.transfer.description === right.transfer.description
  )
}
