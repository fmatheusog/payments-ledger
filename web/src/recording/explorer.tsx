// Hosts the same read-only recording UI in the wallet and the static build.
import { useEffect, useRef, useState } from 'react'
import {
  buildRecordingGroups,
  filterRecordingGroups,
  type Outcome,
  parseRecording,
  type Recording,
} from './model.ts'
import { PlaybackControls } from './playback.tsx'
import { RecordingReceipt, RecordingTable } from './views.tsx'
import './recording.css'

const repository = 'https://github.com/fmatheusog/payments-ledger'
const recordingUrl = `${import.meta.env.BASE_URL}recordings/simultaneous-transfers.json`
const outcomeOptions: [Outcome, string][] = [
  ['all', 'All outcomes'],
  ['posted', 'Posted'],
  ['replayed', 'Replayed'],
  ['idempotency_key_reused', 'Conflicting key'],
  ['insufficient_funds', 'Insufficient funds'],
]
type Load =
  | { status: 'loading' | 'unavailable' | 'invalid' }
  | { status: 'ready'; recording: Recording }

/** Loads only a published file, with a permanent notice even when the file is unavailable. */
export function RecordingExplorer() {
  const [state, setState] = useState<Load>({ status: 'loading' })
  const [attempt, setAttempt] = useState(0)
  const [theme, setTheme] = useState('system')
  const pageHeading = useRef<HTMLHeadingElement>(null)
  const demo = import.meta.env.MODE === 'demo'
  const recording = state.status === 'ready' ? state.recording : null

  useEffect(() => {
    const load = new AbortController()
    void readRecording(load.signal, attempt > 0).then((result) => {
      if (!load.signal.aborted) setState(result)
    })
    return () => load.abort()
  }, [attempt])

  /** Retries the file instead of restoring a session or replaying any recorded HTTP writes. */
  function retry() {
    // The Retry control disappears while loading. Keep a stable focus target in the page.
    pageHeading.current?.focus()
    setState({ status: 'loading' })
    setAttempt((previous) => previous + 1)
  }

  return (
    <main className="wallet recording" data-theme={theme}>
      <div className="wallet-shell recording-shell">
        <header className="wallet-header recording-header">
          <div>
            {demo ? <p>Payments Ledger</p> : <a href="./">Back to wallet</a>}
            <h1 ref={pageHeading} tabIndex={-1}>
              Recorded concurrency explorer
            </h1>
          </div>
          <label>
            Theme
            <select
              value={theme}
              onChange={(event) => setTheme(event.currentTarget.value)}
            >
              <option value="system">System</option>
              <option value="light">Light</option>
              <option value="dark">Dark</option>
            </select>
          </label>
        </header>
        <section
          className="wallet-panel recording-notice"
          aria-label="Recording provenance"
        >
          <h2>Recorded demo · Read only</h2>
          <p>
            Explore fictional accounts from a real run. Run the wallet locally
            to send a transfer.
          </p>
          <dl className="recording-facts">
            {recording && (
              <>
                <div>
                  <dt>Recorded on</dt>
                  <dd>
                    <time dateTime={recording.capturedAtUtc}>
                      {formatCaptureTime(recording.capturedAtUtc)}
                    </time>
                  </dd>
                </div>
                <div>
                  <dt>Source commit</dt>
                  <dd>
                    <a href={`${repository}/commit/${recording.commit}`}>
                      <code>{recording.commit}</code>
                    </a>
                  </dd>
                </div>
              </>
            )}
            <div>
              <dt>Verification</dt>
              <dd>
                <a href={`${repository}/actions/workflows/ci.yml`}>CI runs</a> ·{' '}
                <a
                  href={`${repository}/blob/main/tests/Unit/RecordingValidatorTests.cs`}
                >
                  Recording tests
                </a>
              </dd>
            </div>
            <div>
              <dt>Local wallet</dt>
              <dd>
                <a href={`${repository}#run-the-wallet-locally`}>
                  Setup instructions
                </a>
              </dd>
            </div>
          </dl>
        </section>
        {state.status === 'loading' && <p role="status">Loading recording…</p>}
        {state.status === 'unavailable' && (
          <div className="wallet-panel recording-state">
            <p role="status">Couldn’t load the recording.</p>
            <button type="button" onClick={retry}>
              Retry
            </button>
          </div>
        )}
        {state.status === 'invalid' && (
          <p role="status">This recording couldn’t be verified.</p>
        )}
        {recording && <RecordedRequests recording={recording} />}
      </div>
    </main>
  )
}

/** Fetches anonymous static data and distinguishes an invalid artifact from a failed request. */
async function readRecording(
  signal: AbortSignal,
  retry: boolean,
): Promise<Load> {
  let response: Response
  try {
    response = await fetch(recordingUrl, {
      signal,
      credentials: 'omit',
      cache: retry ? 'reload' : 'default',
    })
    if (!response.ok) return { status: 'unavailable' }
  } catch {
    return { status: 'unavailable' }
  }
  try {
    const recording = parseRecording(await response.json())
    return recording ? { status: 'ready', recording } : { status: 'invalid' }
  } catch {
    return { status: 'invalid' }
  }
}

/** Shows the actual capture timestamp consistently for visitors in different time zones. */
function formatCaptureTime(value: string) {
  const format = new Intl.DateTimeFormat('en-GB', {
    dateStyle: 'medium',
    timeStyle: 'medium',
    timeZone: 'UTC',
  })
  return `${format.format(new Date(value))} UTC`
}

/** Keeps the inspected row visible after filtering and moves focus only on explicit inspection. */
function RecordedRequests({ recording }: { recording: Recording }) {
  const [account, setAccount] = useState('')
  const [outcome, setOutcome] = useState<Outcome>('all')
  const [selectedNumber, setSelectedNumber] = useState<number>()
  const [playing, setPlaying] = useState(false)
  const heading = useRef<HTMLHeadingElement>(null)
  const accountSelect = useRef<HTMLSelectElement>(null)
  const inspectRequested = useRef(false)
  const allGroups = buildRecordingGroups(recording)
  const groups = filterRecordingGroups(allGroups, account, outcome)
  const rows = [...groups.posted, ...groups.replies]
  const selected =
    rows.find((row) => row.delivery.number === selectedNumber) ?? rows[0]
  const number = selected?.delivery.number

  useEffect(() => {
    if (number !== undefined && inspectRequested.current) {
      inspectRequested.current = false
      heading.current?.focus()
    }
  }, [number])

  /** Keeps an explicit selection available when a replay links outside of the active filters. */
  function inspect(next: number) {
    setPlaying(false)
    if (number === next) {
      heading.current?.focus()
      return
    }
    if (!rows.some((row) => row.delivery.number === next)) {
      setAccount('')
      setOutcome('all')
    }
    inspectRequested.current = true
    setSelectedNumber(next)
  }

  /** Restores the same row control after keyboard or pointer inspection. */
  function returnToRequest() {
    setPlaying(false)
    document.getElementById(`recording-request-${number}`)?.focus()
  }

  /** Keeps the selected row if visible; otherwise stays with the current group when it has matches. */
  function changeFilters(nextAccount: string, nextOutcome: Outcome) {
    const matches = filterRecordingGroups(allGroups, nextAccount, nextOutcome)
    const visible = [...matches.posted, ...matches.replies]
    const preferred =
      selected?.outcome === 'posted' ? matches.posted : matches.replies
    if (!visible.some((row) => row.delivery.number === number)) {
      setSelectedNumber((preferred[0] ?? visible[0])?.delivery.number)
    }
    setPlaying(false)
    setAccount(nextAccount)
    setOutcome(nextOutcome)
  }

  /** Restores all results and puts focus on a filter that remains available. */
  function clearFilters() {
    accountSelect.current?.focus()
    changeFilters('', 'all')
  }

  return (
    <>
      <div className="recording-filters">
        <label>
          Account
          <select
            ref={accountSelect}
            value={account}
            onChange={(event) =>
              changeFilters(event.currentTarget.value, outcome)
            }
          >
            <option value="">All accounts</option>
            {recording.accounts.map((item) => (
              <option key={item.code} value={item.code}>
                {item.name}
              </option>
            ))}
          </select>
        </label>
        <label>
          Outcome
          <select
            value={outcome}
            onChange={(event) => {
              const next = outcomeOptions.find(
                ([key]) => key === event.currentTarget.value,
              )
              if (next) changeFilters(account, next[0])
            }}
          >
            {outcomeOptions.map(([key, label]) => (
              <option key={key} value={key}>
                {label}
              </option>
            ))}
          </select>
        </label>
      </div>
      <p role="status" className="wallet-status">
        {rows.length} of {recording.deliveries.length} recorded requests
      </p>
      {selected ? (
        <>
          <PlaybackControls
            groups={groups}
            selected={selected}
            playing={playing}
            setPlaying={setPlaying}
            select={setSelectedNumber}
          />
          <a href="#recording-requests">Skip to recorded requests</a>
          <div className="recording-grid">
            <RecordingReceipt
              row={selected}
              heading={heading}
              inspect={inspect}
              returnToRequest={returnToRequest}
              pauseOnFocus={() => setPlaying(false)}
            />
            <div
              id="recording-requests"
              className="recording-requests"
              tabIndex={-1}
            >
              <h2>Recorded requests</h2>
              {groups.posted.length > 0 && (
                <RecordingTable
                  title="Posted transfers"
                  rows={groups.posted}
                  account={account}
                  selected={number}
                  inspect={inspect}
                />
              )}
              {groups.replies.length > 0 && (
                <RecordingTable
                  title="Replies without new journal entries"
                  rows={groups.replies}
                  account={account}
                  selected={number}
                  inspect={inspect}
                />
              )}
            </div>
          </div>
        </>
      ) : (
        <div className="wallet-panel recording-state">
          <p>
            {recording.deliveries.length > 0
              ? 'No requests match these filters.'
              : 'This recording contains no requests.'}
          </p>
          {recording.deliveries.length > 0 && (
            <button type="button" onClick={clearFilters}>
              Clear filters
            </button>
          )}
        </div>
      )}
    </>
  )
}
