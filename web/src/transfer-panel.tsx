/** Reviews and recovers transfers for the actor confirmed by the current session. */
import {
  type FormEvent,
  useEffect,
  useEffectEvent,
  useRef,
  useState,
} from 'react'
import type {
  CustomerChoice,
  CustomerTransaction,
} from './api/generated/types.gen.ts'
import type { WalletClient, WalletFailure } from './api/wallet-client.ts'
import { formatCents, parseTransferCents } from './money.ts'
import {
  createPendingTransferStore,
  type PendingTransfer,
  type TransferInconsistency,
} from './pending-transfer.ts'

type Draft = { receiver: string; amount: string; description: string }
type Step =
  | { kind: 'restoring' }
  | { kind: 'blocked'; notice: string }
  | { kind: 'draft'; notice?: string }
  | { kind: 'review'; transfer: PendingTransfer }
  | { kind: 'recovering'; transfer: PendingTransfer; retryAt: number }
  | {
      kind: 'unknown'
      transfer: PendingTransfer
      retryAt?: number
      inconsistency?: string
    }
  | {
      kind: 'confirmed'
      receipt: CustomerTransaction
      storageBlocked: boolean
      balanceUnavailable?: boolean
    }

const emptyDraft: Draft = { receiver: '', amount: '', description: '' }
const store = createPendingTransferStore()
const inconsistencyNotice: Record<TransferInconsistency, string> = {
  receipt_mismatch:
    'The receipt differs from the saved transfer. Further attempts are paused in this tab.',
  key_reused:
    'The saved key belongs to a different transfer. Further attempts are paused in this tab.',
}
const storageNotice =
  'This tab could not save the transfer. Restore access to tab storage and reload to check for a saved transfer.'

interface Props {
  actor: string
  client: WalletClient
  disabled: boolean
  pending: boolean
  onPending: (pending: boolean) => void
  /** The server confirmed a posting, even if the balance cannot be read afterwards. */
  onConfirmed: () => void
  onPosted: (balance: number) => void
  recoverActor: (error: WalletFailure) => boolean
}

/** Renders the recipient picker, review, and receipt under one actor-specific React key. */
export function TransferPanel({
  actor,
  client,
  disabled,
  pending,
  onPending,
  onConfirmed,
  onPosted,
  recoverActor,
}: Props) {
  const [draft, setDraft] = useState(emptyDraft)
  const [step, setStep] = useState<Step>({ kind: 'restoring' })
  const [customers, setCustomers] = useState<CustomerChoice[] | null>(null)
  const [unavailable, setUnavailable] = useState(false)
  const request = useRef<AbortController | null>(null)
  const heading = useRef<HTMLHeadingElement>(null)

  useEffect(() => {
    if (unavailable) return
    const load = new AbortController()
    void client.listCustomers(load.signal).then(
      (result) => {
        if (load.signal.aborted) return
        if (result.ok)
          setCustomers(result.value.filter((choice) => choice.code !== actor))
        else setUnavailable(true)
      },
      () => {
        if (!load.signal.aborted) setUnavailable(true)
      },
    )
    return () => load.abort()
  }, [actor, client, unavailable])

  useEffect(() => {
    // The parent only mounts this panel after validating the session and keys it by actor.
    const saved = store.read(actor)
    setStep(
      saved.kind === 'pending'
        ? saved.inconsistency
          ? {
              kind: 'unknown',
              transfer: saved.value,
              inconsistency: inconsistencyNotice[saved.inconsistency],
            }
          : { kind: 'recovering', transfer: saved.value, retryAt: Date.now() }
        : saved.kind === 'missing'
          ? { kind: 'draft' }
          : { kind: 'blocked', notice: storageNotice },
    )

    return () => {
      // A recipient-list request or its cleanup must not cancel a transfer.
      const active = request.current
      if (!active) return
      request.current = null
      active.abort()
      onPending(false)
    }
  }, [actor, onPending])

  const retrySaved = useEffectEvent((transfer: PendingTransfer) => {
    void submit(transfer, 'retry')
  })

  // A plain draft on entry keeps the parent account heading focused.
  const focusStep =
    step.kind === 'restoring' || (step.kind === 'draft' && !step.notice)
      ? null
      : step.kind === 'unknown' && step.inconsistency
        ? 'inconsistent'
        : step.kind
  useEffect(() => {
    if (focusStep) heading.current?.focus()
  }, [focusStep])

  useEffect(() => {
    if (disabled || pending) return
    if (step.kind === 'recovering') {
      // Scheduling makes the initial StrictMode cleanup harmless and gives React an opportunity to announce recovery.
      const timer = window.setTimeout(
        () => retrySaved(step.transfer),
        Math.max(0, step.retryAt - Date.now()),
      )
      return () => window.clearTimeout(timer)
    }
    if (step.kind === 'unknown' && step.retryAt !== undefined) {
      const timer = window.setTimeout(
        () => setStep({ ...step, retryAt: undefined }),
        Math.max(0, step.retryAt - Date.now()),
      )
      return () => window.clearTimeout(timer)
    }
  }, [disabled, pending, step])

  /** Validates the strings locally and locks them into the review shown to the customer. */
  function review(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const recipient = customers?.find(
      (choice) => choice.code === draft.receiver,
    )
    const cents = parseTransferCents(draft.amount)
    const description = draft.description.trim()
    if (
      !recipient ||
      cents === null ||
      description.length === 0 ||
      description.length > 200 ||
      description.includes('\0')
    ) {
      setStep({
        kind: 'draft',
        notice:
          'Choose a recipient, enter R$ 0,01 to R$ 1.000.000,00 and add a description.',
      })
      return
    }
    // A changed review represents a new intent. Only confirmation writes it to storage.
    setStep({
      kind: 'review',
      transfer: {
        actor,
        recipientName: recipient.name,
        transfer: {
          receiverCode: recipient.code,
          amountCents: cents,
          description,
        },
        idempotencyKey: crypto.randomUUID(),
      },
    })
  }

  /** Keeps a final refusal distinct from a failure that may hide a committed transfer. */
  function handleFailure(
    transfer: PendingTransfer,
    error: WalletFailure,
    mode: 'first' | 'retry',
  ) {
    if (recoverActor(error)) return
    const refusal = knownRefusal(error, mode === 'first')
    if (refusal) {
      const cleared = clearIntent(transfer)
      setStep(
        cleared
          ? { kind: 'draft', notice: refusal }
          : {
              kind: 'blocked',
              notice: `${refusal} The saved transfer could not be cleared.`,
            },
      )
      return
    }

    const delay = error.kind === 'http' ? error.retryAfterSeconds : undefined
    const retryAt = delay === undefined ? undefined : Date.now() + delay * 1000
    if (
      mode === 'first' &&
      (error.kind === 'transport' || retryAt !== undefined)
    ) {
      setStep({ kind: 'recovering', transfer, retryAt: retryAt ?? Date.now() })
      return
    }
    if (
      error.kind === 'http' &&
      error.status === 422 &&
      error.code === 'idempotency_key_reused'
    ) {
      stopInconsistentTransfer(transfer, 'key_reused')
      return
    }
    setStep({ kind: 'unknown', transfer, retryAt })
  }

  /** Keeps the reason to stop retrying available after the tab reloads. */
  function stopInconsistentTransfer(
    transfer: PendingTransfer,
    reason: TransferInconsistency,
  ) {
    const saved = store.markInconsistent(
      transfer.actor,
      transfer.idempotencyKey,
      reason,
    )
    setStep({
      kind: 'unknown',
      transfer,
      inconsistency: saved
        ? inconsistencyNotice[reason]
        : `${inconsistencyNotice[reason]} The stop marker could not be saved in this tab.`,
    })
  }

  /** Persists the reviewed request before the first POST and reuses it on every later attempt. */
  async function submit(transfer: PendingTransfer, mode: 'first' | 'retry') {
    if (request.current || disabled || transfer.actor !== actor) return
    // A retry may only use an existing slot. save also checks that all reviewed fields still match.
    if (
      (mode === 'retry' && store.read(actor).kind !== 'pending') ||
      store.save(transfer) !== 'saved'
    ) {
      setStep({ kind: 'blocked', notice: storageNotice })
      return
    }

    const active = new AbortController()
    request.current = active
    onPending(true)
    try {
      const result = await client.sendTransfer(
        actor,
        transfer.transfer,
        transfer.idempotencyKey,
        active.signal,
      )
      if (active.signal.aborted) return
      if (!result.ok) {
        handleFailure(transfer, result.error, mode)
        return
      }
      if (!matchesReceipt(transfer, result.value)) {
        stopInconsistentTransfer(transfer, 'receipt_mismatch')
        return
      }

      const receipt: Step = {
        kind: 'confirmed',
        receipt: result.value,
        storageBlocked: !clearIntent(transfer),
      }
      setStep(receipt)
      onConfirmed()
      if (result.replayed) {
        // A replay carries the original post-transfer balance, which may since have changed.
        const balance = await client
          .readBalance(actor, active.signal)
          .catch(() => null)
        if (active.signal.aborted) return
        if (balance?.ok) onPosted(balance.value.balanceCents)
        else if (!balance || !recoverActor(balance.error))
          setStep({ ...receipt, balanceUnavailable: true })
      } else {
        onPosted(result.value.entry.balanceAfterCents)
      }
    } catch {
      if (!active.signal.aborted) setStep({ kind: 'unknown', transfer })
    } finally {
      if (request.current === active) {
        request.current = null
        onPending(false)
      }
    }
  }

  return (
    <section className="wallet-panel" aria-labelledby="transfer-title">
      <h2 id="transfer-title" ref={heading} tabIndex={-1}>
        {step.kind === 'review'
          ? 'Review transfer'
          : step.kind === 'confirmed'
            ? 'Transfer confirmed'
            : step.kind === 'recovering'
              ? 'Recovering transfer'
              : step.kind === 'unknown'
                ? 'Transfer outcome unknown'
                : 'Send a transfer'}
      </h2>
      {step.kind === 'restoring' && (
        <p role="status">Checking for a saved transfer…</p>
      )}
      {step.kind === 'blocked' && (
        <p className="wallet-refusal" role="alert">
          {step.notice}
        </p>
      )}
      {step.kind === 'draft' && (
        <>
          {step.notice && (
            <p id="transfer-error" className="wallet-refusal" role="alert">
              {step.notice}
            </p>
          )}
          {unavailable ? (
            <>
              <p>Could not load recipients.</p>
              <button
                type="button"
                disabled={disabled}
                onClick={() => setUnavailable(false)}
              >
                Retry recipient list
              </button>
            </>
          ) : customers === null ? (
            <p role="status">Loading recipients…</p>
          ) : customers.length === 0 ? (
            <p>No other demo customers are available.</p>
          ) : (
            <form onSubmit={review}>
              <label htmlFor="receiver">Recipient</label>
              <select
                id="receiver"
                aria-describedby={step.notice ? 'transfer-error' : undefined}
                required
                value={draft.receiver}
                onChange={(event) =>
                  setDraft({ ...draft, receiver: event.currentTarget.value })
                }
              >
                <option value="" disabled>
                  Select a recipient
                </option>
                {customers.map((customer) => (
                  <option key={customer.code} value={customer.code}>
                    {customer.name}
                  </option>
                ))}
              </select>
              <label htmlFor="amount">Amount in reais</label>
              <input
                id="amount"
                aria-describedby={step.notice ? 'transfer-error' : undefined}
                inputMode="decimal"
                required
                maxLength={16}
                value={draft.amount}
                onChange={(event) =>
                  setDraft({ ...draft, amount: event.currentTarget.value })
                }
              />
              <label htmlFor="description">Description</label>
              <input
                id="description"
                aria-describedby={step.notice ? 'transfer-error' : undefined}
                required
                maxLength={200}
                value={draft.description}
                onChange={(event) =>
                  setDraft({ ...draft, description: event.currentTarget.value })
                }
              />
              <button type="submit" disabled={disabled}>
                Review transfer
              </button>
            </form>
          )}
        </>
      )}
      {(step.kind === 'review' ||
        step.kind === 'recovering' ||
        step.kind === 'unknown') && (
        <>
          <p>To {step.transfer.recipientName}</p>
          <p>{formatCents(step.transfer.transfer.amountCents)}</p>
          <p>{step.transfer.transfer.description}</p>
        </>
      )}
      {step.kind === 'recovering' && (
        <p role="status">Retrying the saved transfer.</p>
      )}
      {step.kind === 'unknown' && (
        <>
          <p className="wallet-refusal" role="alert">
            {step.inconsistency ??
              'The transfer result is unknown. Refreshing the balance cannot confirm this transfer.'}
          </p>
          {!step.inconsistency && (
            <button
              type="button"
              disabled={disabled || pending || step.retryAt !== undefined}
              onClick={() => void submit(step.transfer, 'retry')}
            >
              Retry transfer
            </button>
          )}
          {pending && <p role="status">Retrying the saved transfer.</p>}
          {step.retryAt !== undefined && <p role="status">Waiting to retry.</p>}
        </>
      )}
      {step.kind === 'review' && (
        <>
          <button
            type="button"
            disabled={disabled || pending}
            onClick={() => void submit(step.transfer, 'first')}
          >
            Confirm transfer
          </button>
          <button
            className="wallet-secondary"
            type="button"
            disabled={disabled || pending}
            onClick={() => setStep({ kind: 'draft' })}
          >
            Edit transfer
          </button>
          {pending && <p role="status">Sending transfer…</p>}
        </>
      )}
      {step.kind === 'confirmed' && (
        <>
          <p className="wallet-success" role="status">
            Debited {formatCents(step.receipt.entry.amountCents)} for{' '}
            {step.receipt.counterpartyName ?? 'the recipient'}.
          </p>
          <p>
            Reference <code>{step.receipt.id}</code>
          </p>
          {step.storageBlocked && (
            <p role="alert">
              The saved transfer could not be cleared. Reload before sending
              another transfer.
            </p>
          )}
          {step.balanceUnavailable && (
            <p role="alert">
              The current balance could not be refreshed. Use Refresh balance to
              try again.
            </p>
          )}
          <button
            type="button"
            disabled={disabled || pending || step.storageBlocked}
            onClick={() => {
              setDraft(emptyDraft)
              setStep({ kind: 'draft' })
            }}
          >
            New transfer
          </button>
        </>
      )}
    </section>
  )
}

/** Preserves a newer or unrecognized slot even after this request settles. */
function clearIntent(transfer: PendingTransfer): boolean {
  const result = store.clear(transfer.actor, transfer.idempotencyKey)
  return result === 'cleared' || result === 'missing'
}

/** Rejects an unrelated successful receipt without touching the stored intent. */
function matchesReceipt(
  transfer: PendingTransfer,
  receipt: CustomerTransaction,
): boolean {
  return (
    receipt.kind === 'transfer' &&
    String(receipt.entry.amountCents) === `-${transfer.transfer.amountCents}` &&
    receipt.counterpartyName === transfer.recipientName &&
    receipt.description === transfer.transfer.description
  )
}

/** Only a stored business refusal or a known first-attempt rejection can settle a slot. */
function knownRefusal(
  error: WalletFailure,
  firstAttempt: boolean,
): string | null {
  if (error.kind !== 'http') return null
  if (firstAttempt && error.status === 403 && error.code === 'invalid_origin')
    return 'The browser origin was refused. No transfer was sent.'
  if (error.status === 422 && error.code === 'insufficient_funds')
    return 'There is not enough money for this transfer.'
  if (error.status === 422 && error.code === 'self_transfer')
    return 'Choose a different recipient.'
  if (error.status === 404 && error.code === 'unknown_receiver')
    return 'The recipient is no longer available.'
  if (firstAttempt && error.status === 400 && error.code !== 'http_error')
    return 'Check the recipient, amount and description before trying again.'
  return null
}
