/** Lists the entries that explain the customer's balance and opens the transaction behind each one. */
import { useEffect, useRef, useState } from 'react'
import type { CustomerTransaction } from './api/generated/types.gen.ts'
import type { WalletClient, WalletFailure } from './api/wallet-client.ts'
import { formatCents } from './money.ts'

type History =
  | { kind: 'loading' }
  | { kind: 'failed' }
  | {
      kind: 'ready'
      items: CustomerTransaction[]
      nextCursor: string | null
      older: 'idle' | 'loading' | 'failed'
    }

type Detail =
  | { kind: 'loading'; id: string }
  | { kind: 'failed'; id: string }
  | { kind: 'ready'; id: string; transaction: CustomerTransaction }

interface Props {
  actor: string
  client: WalletClient
  /** The balance on screen; a new value means there are newer entries to read. */
  balance: number | null
  recoverActor: (error: WalletFailure) => boolean
}

/** Keeps one actor's pages and open transaction. The parent keys it by actor, so nothing crosses sessions. */
export function StatementPanel({
  actor,
  client,
  balance,
  recoverActor,
}: Props) {
  const [history, setHistory] = useState<History>({ kind: 'loading' })
  const [detail, setDetail] = useState<Detail | null>(null)
  const [reload, setReload] = useState(0)
  const olderRequest = useRef<AbortController | null>(null)
  const detailRequest = useRef<AbortController | null>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  // The parent creates this callback on each render; keeping it in a ref avoids reloading the first page for that.
  const recover = useRef(recoverActor)
  recover.current = recoverActor

  // A new balance or a manual refresh starts again from the latest entry and drops the older pages.
  // biome-ignore lint/correctness/useExhaustiveDependencies: balance and reload only request a fresh first page.
  useEffect(() => {
    const load = new AbortController()
    olderRequest.current?.abort()
    setHistory({ kind: 'loading' })
    void client.readStatement(actor, undefined, load.signal).then(
      (result) => {
        if (load.signal.aborted) return
        if (result.ok)
          setHistory({
            kind: 'ready',
            items: result.value.items,
            nextCursor: result.value.nextCursor,
            older: 'idle',
          })
        else if (!recover.current(result.error)) setHistory({ kind: 'failed' })
      },
      () => {
        if (!load.signal.aborted) setHistory({ kind: 'failed' })
      },
    )
    return () => load.abort()
  }, [actor, client, balance, reload])

  // Leaving the account cancels reads that would otherwise answer for the previous customer.
  useEffect(
    () => () => {
      olderRequest.current?.abort()
      detailRequest.current?.abort()
    },
    [],
  )

  /** Appends the page below the server's cursor; the rows already shown stay if it fails. */
  async function showOlder(cursor: string) {
    const load = new AbortController()
    olderRequest.current = load
    setHistory((current) =>
      current.kind === 'ready' ? { ...current, older: 'loading' } : current,
    )
    const result = await client
      .readStatement(actor, cursor, load.signal)
      .catch(() => null)
    if (load.signal.aborted) return
    if (result && !result.ok && recover.current(result.error)) return
    setHistory((current) => {
      if (current.kind !== 'ready') return current
      return result?.ok
        ? {
            kind: 'ready',
            items: [...current.items, ...result.value.items],
            nextCursor: result.value.nextCursor,
            older: 'idle',
          }
        : { ...current, older: 'failed' }
    })
    // The button disappears after the last page, so focus needs a place that still exists.
    if (result?.ok && result.value.nextCursor === null) heading.current?.focus()
  }

  /** Reads the transaction of one line. Only one line is open at a time. */
  async function open(id: string) {
    detailRequest.current?.abort()
    const load = new AbortController()
    detailRequest.current = load
    setDetail({ kind: 'loading', id })
    const result = await client
      .readTransaction(actor, id, load.signal)
      .catch(() => null)
    if (load.signal.aborted) return
    if (result?.ok) setDetail({ kind: 'ready', id, transaction: result.value })
    else if (!result || !recover.current(result.error))
      setDetail({ kind: 'failed', id })
  }

  /** Closes the open line and forgets its pending read. */
  function close() {
    detailRequest.current?.abort()
    setDetail(null)
  }

  return (
    <section className="wallet-panel statement" aria-labelledby="statement">
      <h2 id="statement" ref={heading} tabIndex={-1}>
        Statement
      </h2>
      <button
        className="wallet-secondary statement-refresh"
        type="button"
        disabled={history.kind === 'loading'}
        onClick={() => {
          close()
          setReload((value) => value + 1)
        }}
      >
        Refresh statement
      </button>
      {history.kind === 'loading' && <p role="status">Loading statement…</p>}
      {history.kind === 'failed' && (
        <p className="wallet-refusal" role="alert">
          Could not load the statement. Refresh to try again.
        </p>
      )}
      {history.kind === 'ready' && history.items.length === 0 && (
        <p>No entries yet.</p>
      )}
      {history.kind === 'ready' && history.items.length > 0 && (
        <>
          <ol className="statement-lines" aria-label="Entries, newest first">
            {history.items.map((line) => {
              const expanded = detail?.id === line.id
              return (
                <li key={line.entry.id}>
                  <div className="statement-line">
                    <span className="statement-date">
                      {formatDate(line.businessDate)}
                    </span>
                    <span className="statement-who">
                      <strong>{otherSide(line)}</strong>
                      <span>{line.description}</span>
                    </span>
                    <span className="statement-money">
                      <strong
                        className={
                          line.entry.amountCents > 0 ? 'wallet-success' : ''
                        }
                      >
                        {signedCents(line.entry.amountCents)}
                      </strong>
                      <span>
                        Balance {formatCents(line.entry.balanceAfterCents)}
                      </span>
                    </span>
                  </div>
                  <button
                    className="wallet-secondary statement-open"
                    type="button"
                    aria-expanded={expanded}
                    onClick={() => (expanded ? close() : void open(line.id))}
                  >
                    {expanded ? 'Hide' : 'Show'} transaction
                    <span className="sr-only">
                      {` with ${otherSide(line)}, ${signedCents(line.entry.amountCents)}`}
                    </span>
                  </button>
                  {expanded && <TransactionDetail detail={detail} />}
                </li>
              )
            })}
          </ol>
          {history.older === 'failed' && (
            <p className="wallet-refusal" role="alert">
              Could not load older entries. Try again.
            </p>
          )}
          {history.nextCursor !== null && (
            <button
              type="button"
              aria-disabled={history.older === 'loading'}
              onClick={() => {
                if (history.older !== 'loading' && history.nextCursor !== null)
                  void showOlder(history.nextCursor)
              }}
            >
              {history.older === 'loading' ? 'Loading…' : 'Show older entries'}
            </button>
          )}
        </>
      )}
    </section>
  )
}

/** Shows what the server returns for one transaction, which never includes the other side's balance. */
function TransactionDetail({ detail }: { detail: Detail }) {
  if (detail.kind === 'loading')
    return <p role="status">Loading transaction…</p>
  if (detail.kind === 'failed')
    return (
      <p className="wallet-refusal" role="alert">
        Could not load this transaction. Hide it and try again.
      </p>
    )
  const { transaction } = detail
  return (
    <dl className="statement-detail">
      <dt>Transaction</dt>
      <dd className="font-mono">{transaction.id}</dd>
      <dt>Type</dt>
      <dd className="capitalize">{transaction.kind}</dd>
      <dt>Posted at</dt>
      <dd>{new Date(transaction.createdAt).toLocaleString('en-GB')}</dd>
      <dt>Other side</dt>
      <dd>{otherSide(transaction)}</dd>
      <dt>Description</dt>
      <dd>{transaction.description}</dd>
      <dt>Your amount</dt>
      <dd>{signedCents(transaction.entry.amountCents)}</dd>
      <dt>Your balance after it</dt>
      <dd>{formatCents(transaction.entry.balanceAfterCents)}</dd>
    </dl>
  )
}

/** Deposits and withdrawals have no customer on the other side: the fictional provider holds that money. */
function otherSide(line: CustomerTransaction): string {
  return line.counterpartyName ?? 'Payment provider (fictional)'
}

/** Marks incoming money with a plus sign, so direction never depends on color. */
function signedCents(cents: number): string {
  return `${cents > 0 ? '+' : ''}${formatCents(cents)}`
}

/** Prints the business date as received. Parsing it as an instant could move it to another day. */
function formatDate(isoDate: string): string {
  const [year, month, day] = isoDate.split('-')
  return `${day}/${month}/${year}`
}
