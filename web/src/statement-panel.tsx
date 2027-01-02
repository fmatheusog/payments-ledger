/** Lists the entries that explain the customer's balance and opens the transaction behind each one. */
import {
  type MouseEvent,
  useEffect,
  useEffectEvent,
  useRef,
  useState,
} from 'react'
import type { CustomerTransaction } from './api/generated/types.gen.ts'
import type { WalletClient, WalletFailure } from './api/wallet-client.ts'
import { formatCents } from './money.ts'

/** The pages on screen. Rows stay visible while a newer first page is on its way. */
type History =
  | { kind: 'loading' }
  | { kind: 'failed'; requestId?: string }
  | {
      kind: 'ready'
      items: CustomerTransaction[]
      nextCursor: string | null
      updating: boolean
      older: 'idle' | 'loading' | 'failed'
    }

/** The one line whose transaction is open. */
type Detail =
  | { kind: 'loading'; id: string }
  | { kind: 'failed'; id: string; requestId?: string }
  | { kind: 'ready'; id: string; transaction: CustomerTransaction }

/** What the statement needs from the wallet around it. */
interface Props {
  actor: string
  client: WalletClient
  /** Changes after a refresh or a confirmed transfer; each change reads the newest entries again. */
  revision: number
  /** True while the wallet is reading or sending, when a refresh would be ignored. */
  disabled: boolean
  onRefresh: () => void
  recoverActor: (error: WalletFailure) => boolean
}

/** Keeps one actor's pages and open transaction. The parent keys it by actor, so nothing crosses sessions. */
export function StatementPanel({
  actor,
  client,
  revision,
  disabled,
  onRefresh,
  recoverActor,
}: Props) {
  const [history, setHistory] = useState<History>({ kind: 'loading' })
  const [detail, setDetail] = useState<Detail | null>(null)
  const [announcement, setAnnouncement] = useState('')
  const olderRequest = useRef<AbortController | null>(null)
  const detailRequest = useRef<AbortController | null>(null)
  const section = useRef<HTMLElement>(null)
  const focusEntry = useRef<number | null>(null)
  const recover = useEffectEvent(recoverActor)

  // A new revision starts again from the latest entry and drops the older pages.
  // biome-ignore lint/correctness/useExhaustiveDependencies: revision only requests a fresh first page.
  useEffect(() => {
    const load = new AbortController()
    olderRequest.current?.abort()
    setAnnouncement('')
    setHistory((current) =>
      current.kind === 'ready'
        ? { ...current, updating: true, older: 'idle' }
        : { kind: 'loading' },
    )
    void client.readStatement(actor, undefined, load.signal).then(
      (result) => {
        if (load.signal.aborted) return
        if (result.ok) {
          setHistory({
            kind: 'ready',
            items: result.value.items,
            nextCursor: result.value.nextCursor,
            updating: false,
            older: 'idle',
          })
          setAnnouncement('Statement up to date.')
        } else if (!recover(result.error))
          setHistory({ kind: 'failed', requestId: requestIdOf(result.error) })
      },
      () => {
        if (!load.signal.aborted) setHistory({ kind: 'failed' })
      },
    )
    return () => load.abort()
  }, [actor, client, revision])

  // Leaving the account cancels reads that would otherwise answer for the previous customer.
  useEffect(
    () => () => {
      olderRequest.current?.abort()
      detailRequest.current?.abort()
    },
    [],
  )

  // The older button disappears with the last page, so focus moves to the first line it brought.
  useEffect(() => {
    if (history.kind !== 'ready' || focusEntry.current === null) return
    section.current
      ?.querySelector<HTMLButtonElement>(`[data-entry="${focusEntry.current}"]`)
      ?.focus()
    focusEntry.current = null
  }, [history])

  /** Appends the page below the server's cursor; the rows already shown stay if it fails. */
  async function showOlder(
    cursor: string,
    event: MouseEvent<HTMLButtonElement>,
  ) {
    const button = event.currentTarget
    const load = new AbortController()
    olderRequest.current = load
    setAnnouncement('')
    setHistory((current) =>
      current.kind === 'ready' ? { ...current, older: 'loading' } : current,
    )
    const result = await client
      .readStatement(actor, cursor, load.signal)
      .catch(() => null)
    if (load.signal.aborted) return
    if (result && !result.ok && recoverActor(result.error)) return
    if (result?.ok) {
      const { items, nextCursor } = result.value
      // Only a customer still on the button is moved; typing elsewhere is left alone.
      if (nextCursor === null && document.activeElement === button)
        focusEntry.current = items[0]?.entry.id ?? null
      setAnnouncement(`Older entries loaded: ${items.length}.`)
    }
    setHistory((current) => {
      if (current.kind !== 'ready') return current
      return result?.ok
        ? {
            ...current,
            items: [...current.items, ...result.value.items],
            nextCursor: result.value.nextCursor,
            older: 'idle',
          }
        : { ...current, older: 'failed' }
    })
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
    else if (!result) setDetail({ kind: 'failed', id })
    else if (!recoverActor(result.error))
      setDetail({ kind: 'failed', id, requestId: requestIdOf(result.error) })
  }

  /** Closes the open line and forgets its pending read. */
  function close() {
    detailRequest.current?.abort()
    setDetail(null)
  }

  const updating = history.kind === 'ready' && history.updating
  const status =
    history.kind === 'loading'
      ? 'Loading statement…'
      : updating
        ? 'Updating statement…'
        : detail?.kind === 'loading'
          ? 'Loading transaction…'
          : history.kind === 'ready' && history.older === 'loading'
            ? 'Loading older entries…'
            : announcement

  return (
    <section
      className="wallet-panel statement"
      aria-labelledby="statement"
      ref={section}
    >
      <h2 id="statement">Statement</h2>
      <button
        className="wallet-secondary statement-refresh"
        type="button"
        aria-disabled={disabled}
        onClick={() => {
          if (!disabled) onRefresh()
        }}
      >
        Refresh statement
      </button>
      {/* Always mounted, so screen readers hear the text change. */}
      <p className="statement-status" role="status">
        {status}
      </p>
      {history.kind === 'failed' && (
        <p className="wallet-refusal" role="alert">
          Could not load the statement. Refresh to try again.
          {reference(history.requestId)}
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
                    className="statement-open"
                    type="button"
                    data-entry={line.entry.id}
                    aria-expanded={expanded}
                    onClick={() => (expanded ? close() : void open(line.id))}
                  >
                    {expanded ? 'Hide' : 'Show'} transaction
                    <span className="sr-only">
                      {` with ${otherSide(line)}, ${signedCents(line.entry.amountCents)}, ${line.description}, ${formatDate(line.businessDate)}`}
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
              aria-disabled={history.older === 'loading' || history.updating}
              onClick={(event) => {
                if (
                  history.older !== 'loading' &&
                  !history.updating &&
                  history.nextCursor !== null
                )
                  void showOlder(history.nextCursor, event)
              }}
            >
              Show older entries
            </button>
          )}
        </>
      )}
    </section>
  )
}

/** Shows what the server returns for one transaction, which never includes the other side's balance. */
function TransactionDetail({ detail }: { detail: Detail }) {
  if (detail.kind === 'loading') return null
  if (detail.kind === 'failed')
    return (
      <p className="wallet-refusal" role="alert">
        Could not load this transaction. Hide it and try again.
        {reference(detail.requestId)}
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
  if (line.counterpartyName) return line.counterpartyName
  return line.kind === 'deposit' || line.kind === 'withdrawal'
    ? 'Payment provider (fictional)'
    : 'Ledger adjustment'
}

/** Gives support an identifier to search the server logs with, when the API sent one. */
function reference(requestId: string | undefined): string {
  return requestId ? ` Reference: ${requestId}` : ''
}

/** Reads the request identifier of a refused request; transport failures have none. */
function requestIdOf(error: WalletFailure): string | undefined {
  return error.kind === 'http' ? error.requestId : undefined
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
