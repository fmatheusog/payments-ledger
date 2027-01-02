/** Reviews a transfer before sending it once and shows the outcome for the active actor. */
import { type FormEvent, useEffect, useRef, useState } from 'react'
import type {
  CustomerChoice,
  CustomerTransaction,
} from './api/generated/types.gen.ts'
import type { WalletClient, WalletFailure } from './api/wallet-client.ts'
import { formatCents, parseTransferCents } from './money.ts'

type Draft = { receiver: string; amount: string; description: string }
type Reviewed = {
  recipient: CustomerChoice
  cents: number
  description: string
  idempotencyKey: string
}
type Step =
  | { kind: 'draft'; notice?: string }
  | { kind: 'review'; transfer: Reviewed }
  | { kind: 'confirmed'; receipt: CustomerTransaction }
  | { kind: 'unknown'; transfer: Reviewed }

const emptyDraft: Draft = { receiver: '', amount: '', description: '' }

interface Props {
  actor: string
  client: WalletClient
  disabled: boolean
  pending: boolean
  onPending: (pending: boolean) => void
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
  onPosted,
  recoverActor,
}: Props) {
  const [draft, setDraft] = useState(emptyDraft)
  const [step, setStep] = useState<Step>({ kind: 'draft' })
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
    return () => {
      load.abort()
      request.current?.abort()
    }
  }, [actor, client, unavailable])

  useEffect(() => {
    if (step.kind !== 'draft') heading.current?.focus()
  }, [step.kind])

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
      description.length > 200
    ) {
      setStep({
        kind: 'draft',
        notice:
          'Choose a recipient, enter R$ 0,01 to R$ 1.000.000,00 and add a description.',
      })
      return
    }
    // Editing returns to the draft. The next review always represents a fresh intent.
    setStep({
      kind: 'review',
      transfer: {
        recipient,
        cents,
        description,
        idempotencyKey: crypto.randomUUID(),
      },
    })
  }

  /** Never replays a POST after a missing or malformed response. */
  async function confirm(transfer: Reviewed) {
    if (request.current || disabled) return
    const active = new AbortController()
    request.current = active
    onPending(true)
    try {
      const result = await client.sendTransfer(
        actor,
        {
          receiverCode: transfer.recipient.code,
          amountCents: transfer.cents,
          description: transfer.description,
        },
        transfer.idempotencyKey,
        active.signal,
      )
      if (active.signal.aborted) return
      if (result.ok) {
        const { entry, kind, counterpartyName, description } = result.value
        if (
          kind !== 'transfer' ||
          String(entry.amountCents) !== `-${transfer.cents}` ||
          counterpartyName !== transfer.recipient.name ||
          description !== transfer.description
        ) {
          setStep({ kind: 'unknown', transfer })
          return
        }
        onPosted(entry.balanceAfterCents)
        setStep({ kind: 'confirmed', receipt: result.value })
      } else if (!recoverActor(result.error)) {
        const refusal = knownRefusal(result.error)
        setStep(
          refusal
            ? { kind: 'draft', notice: refusal }
            : { kind: 'unknown', transfer },
        )
      }
    } catch {
      if (!active.signal.aborted) setStep({ kind: 'unknown', transfer })
    } finally {
      request.current = null
      onPending(false)
    }
  }

  return (
    <section className="wallet-panel" aria-labelledby="transfer-title">
      <h2 id="transfer-title" ref={heading} tabIndex={-1}>
        {step.kind === 'review'
          ? 'Review transfer'
          : step.kind === 'confirmed'
            ? 'Transfer confirmed'
            : step.kind === 'unknown'
              ? 'Transfer outcome unknown'
              : 'Send a transfer'}
      </h2>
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
      {(step.kind === 'review' || step.kind === 'unknown') && (
        <>
          <p>To {step.transfer.recipient.name}</p>
          <p>{formatCents(step.transfer.cents)}</p>
          <p>{step.transfer.description}</p>
          {step.kind === 'unknown' ? (
            <p className="wallet-refusal" role="alert">
              The transfer result is unknown. Refreshing the balance cannot
              confirm this transfer.
            </p>
          ) : (
            <>
              <button
                type="button"
                disabled={disabled || pending}
                onClick={() => void confirm(step.transfer)}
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
          <button
            type="button"
            disabled={disabled}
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

/** A known refusal leaves the transfer unapplied. Other failures have an unknown outcome. */
function knownRefusal(error: WalletFailure): string | null {
  if (error.kind !== 'http') return null
  if (error.status === 403 && error.code === 'invalid_origin')
    return 'The browser origin was refused. No transfer was sent.'
  if (error.status === 422 && error.code === 'insufficient_funds')
    return 'There is not enough money for this transfer.'
  if (error.status === 422 && error.code === 'self_transfer')
    return 'Choose a different recipient.'
  if (error.status === 404 && error.code === 'unknown_receiver')
    return 'The recipient is no longer available.'
  if (error.status === 400)
    return 'Check the recipient, amount and description before trying again.'
  return null
}
