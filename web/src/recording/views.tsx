// Presents recorded requests and their public responses as semantic, selectable data.
import type { RefObject } from 'react'
import { formatCents } from '../money.ts'
import type { RecordingRow } from './model.ts'

const labels = {
  posted: 'Posted',
  replayed: 'Replayed',
  idempotency_key_reused: 'Conflicting key',
  insufficient_funds: 'Insufficient funds',
}

/** Displays one ordered group with a keyboard-scrollable table on narrow viewports. */
export function RecordingTable({
  title,
  rows,
  account,
  selected,
  inspect,
}: {
  title: string
  rows: RecordingRow[]
  account: string
  selected: number | undefined
  inspect: (number: number) => void
}) {
  const labelId =
    rows[0]?.outcome === 'posted' ? 'posted-caption' : 'replies-caption'
  return (
    <section
      className="recording-table-region"
      aria-labelledby={labelId}
      // biome-ignore lint/a11y/noNoninteractiveTabindex: Makes the overflowing table keyboard-scrollable.
      tabIndex={0}
    >
      <table>
        <caption id={labelId}>{title}</caption>
        <thead>
          <tr>
            <th scope="col">Request</th>
            <th scope="col">Journal entry</th>
            <th scope="col">From</th>
            <th scope="col">To</th>
            <th scope="col">Amount</th>
            <th scope="col">Outcome</th>
            {account && <th scope="col">Balance after entry</th>}
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => {
            const { delivery, entries, outcome } = row
            const balance = entries.find(
              (entry) => entry.account === account,
            )?.balanceAfterCents
            return (
              <tr
                key={delivery.number}
                data-selected={delivery.number === selected}
              >
                <th scope="row">
                  <button
                    id={`recording-request-${delivery.number}`}
                    type="button"
                    className="wallet-secondary"
                    aria-label={`Inspect request ${delivery.number}`}
                    aria-current={
                      delivery.number === selected ? 'true' : undefined
                    }
                    onClick={() => inspect(delivery.number)}
                  >
                    #{delivery.number}
                  </button>
                  {delivery.number === selected && <span>Current</span>}
                </th>
                <td>
                  {entries.length
                    ? entries.map((entry) => entry.sequence).join(', ')
                    : 'No new entry'}
                </td>
                <td>{delivery.actor}</td>
                <td>{delivery.body.receiverCode}</td>
                <td>{formatCents(delivery.body.amountCents)}</td>
                <td>{labels[outcome]}</td>
                {account && (
                  <td>
                    {balance === undefined
                      ? 'No new entry'
                      : formatCents(balance)}
                  </td>
                )}
              </tr>
            )
          })}
        </tbody>
      </table>
    </section>
  )
}

/** Shows only recorded request facts, captured response fields and persisted journal entries. */
export function RecordingReceipt({
  row,
  heading,
  inspect,
  returnToRequest,
  pauseOnFocus,
}: {
  row: RecordingRow
  heading: RefObject<HTMLHeadingElement | null>
  inspect: (number: number) => void
  returnToRequest: () => void
  pauseOnFocus: () => void
}) {
  const { delivery, entries, outcome, originalNumber } = row
  return (
    <section
      className="wallet-panel recording-receipt"
      aria-labelledby="recording-receipt-title"
      onFocus={pauseOnFocus}
    >
      <h2 ref={heading} tabIndex={-1} id="recording-receipt-title">
        Request #{delivery.number}
      </h2>
      <p
        className={
          outcome === 'posted' || outcome === 'replayed'
            ? 'wallet-success'
            : 'wallet-refusal'
        }
      >
        {labels[outcome]} · HTTP {delivery.status}
      </p>
      <button
        type="button"
        className="wallet-secondary"
        onClick={returnToRequest}
      >
        Back to selected request
      </button>
      <h3>Request</h3>
      <dl className="recording-facts">
        <div>
          <dt>From</dt>
          <dd>{delivery.actor}</dd>
        </div>
        <div>
          <dt>To</dt>
          <dd>{delivery.body.receiverCode}</dd>
        </div>
        <div>
          <dt>Amount</dt>
          <dd>{formatCents(delivery.body.amountCents)}</dd>
        </div>
        <div>
          <dt>Description</dt>
          <dd>{delivery.body.description}</dd>
        </div>
        <div>
          <dt>Idempotency key</dt>
          <dd>
            <code>{delivery.key}</code>
          </dd>
        </div>
        <div>
          <dt>Start / end after launch</dt>
          <dd>
            {delivery.startedUs.toLocaleString('en-US')} /{' '}
            {delivery.endedUs.toLocaleString('en-US')} µs
          </dd>
        </div>
      </dl>
      <h3>Actual reply</h3>
      {(delivery.location || delivery.replayed) && (
        <dl className="recording-facts">
          {delivery.location && (
            <div>
              <dt>Location</dt>
              <dd>
                <code>{delivery.location}</code>
              </dd>
            </div>
          )}
          {delivery.replayed && (
            <div>
              <dt>Idempotency-Replayed</dt>
              <dd>
                <code>true</code>
              </dd>
            </div>
          )}
        </dl>
      )}
      {originalNumber !== undefined && (
        <button
          type="button"
          className="wallet-secondary"
          onClick={() => inspect(originalNumber)}
        >
          Inspect original request #{originalNumber}
        </button>
      )}
      <pre>{JSON.stringify(delivery.answer, null, 2)}</pre>
      <h3>Journal entries</h3>
      {entries.length ? (
        <ul>
          {entries.map((entry) => (
            <li key={entry.sequence}>
              #{entry.sequence} · {entry.account} ·{' '}
              {formatCents(entry.amountCents)} · balance{' '}
              {formatCents(entry.balanceAfterCents)}
            </li>
          ))}
        </ul>
      ) : (
        <p>This request created no journal entries.</p>
      )}
    </section>
  )
}
