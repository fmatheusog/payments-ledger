/** Shows the current demo actor and reads the authoritative balance from the wallet client. */
import { type FormEvent, useCallback, useEffect, useRef, useState } from 'react'
import type { CustomerChoice, SessionView } from './api/generated/types.gen.ts'
import { createHttpWalletClient } from './api/http-wallet-client.ts'
import type { WalletClient, WalletFailure } from './api/wallet-client.ts'
import { formatCents } from './money.ts'
import { StatementPanel } from './statement-panel.tsx'
import { TransferPanel } from './transfer-panel.tsx'

type Screen =
  | { kind: 'loading' }
  | { kind: 'choose'; customers: CustomerChoice[] }
  | { kind: 'wallet'; session: SessionView; balance: number | null }
  | { kind: 'unavailable' }

type Update = { screen?: Screen; notice?: string }
const liveClient = createHttpWalletClient()

/** Keeps one active task and removes the previous actor's view before recovery. */
export function App({ client = liveClient }: { client?: WalletClient }) {
  const [screen, setScreen] = useState<Screen>({ kind: 'loading' })
  const [notice, setNotice] = useState('')
  const [busy, setBusy] = useState(false)
  const [sending, setSending] = useState(false)
  const [theme, setTheme] = useState('system')
  // Changes whenever the history may have grown, even if the balance ends up with the same value.
  const [revision, setRevision] = useState(0)
  const active = useRef<AbortController | null>(null)
  const panelHeading = useRef<HTMLHeadingElement>(null)
  const displayedActor = screen.kind === 'wallet' ? screen.session.actor : null

  const run = useCallback(
    (action: (signal: AbortSignal) => Promise<Update>) => {
      if (active.current) return
      const task = new AbortController()
      active.current = task
      setBusy(true)
      setNotice('')
      void action(task.signal)
        .then((update) => {
          if (task.signal.aborted) return
          if (update.screen) setScreen(update.screen)
          setNotice(update.notice ?? '')
        })
        .catch(() => {
          if (!task.signal.aborted) {
            setScreen({ kind: 'unavailable' })
            setNotice('The wallet could not be loaded. Try again.')
          }
        })
        .finally(() => {
          if (active.current !== task) return
          active.current = null
          setBusy(false)
        })
    },
    [],
  )

  useEffect(() => {
    run((signal) => loadScreen(client, signal))
    return () => {
      active.current?.abort()
      active.current = null
    }
  }, [client, run])

  useEffect(() => {
    if (screen.kind === 'choose' || displayedActor !== null) {
      panelHeading.current?.focus()
    }
  }, [screen.kind, displayedActor])

  /** Uses the active cookie again so an obsolete actor cannot rehydrate old wallet data. */
  async function recover(signal: AbortSignal): Promise<Update> {
    if (signal.aborted) return {}
    setScreen({ kind: 'loading' })
    return restoreCurrentActor(client, signal)
  }

  /** Reloads the session when a panel learns that it belongs to someone else or has ended. */
  function recoverStale(error: WalletFailure): boolean {
    if (!isStale(error)) return false
    // The page belongs to another session, so recovery replaces whatever task is still running.
    active.current?.abort()
    active.current = null
    run(recover)
    return true
  }

  /** Reads the balance and the first statement page again, so the two never describe different moments. */
  function refreshWallet(session: SessionView) {
    setRevision((value) => value + 1)
    run((signal) => readWallet(client, session, signal, () => recover(signal)))
  }

  /** Starts a demo session using the public customer choice from the form. */
  function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const actor = new FormData(event.currentTarget).get('actor')
    if (typeof actor !== 'string' || actor.length === 0) return
    run(async (signal) => {
      const result = await client.startSession(actor, signal)
      if (!result.ok)
        return { notice: 'Could not open that account. Try again.' }
      return readWallet(client, result.value, signal, () => recover(signal))
    })
  }

  /** Asks to end only the session currently shown by this page. */
  function signOut(actor: string) {
    run(async (signal) => {
      const result = await client.endSession(actor, signal)
      if (signal.aborted) return {}
      if (!result.ok) {
        return isStale(result.error)
          ? recover(signal)
          : { notice: 'Could not sign out. Try again.' }
      }
      setScreen({ kind: 'loading' })
      return loadScreen(client, signal)
    })
  }

  return (
    <main className="wallet" data-theme={theme}>
      <div className="wallet-shell">
        <header className="wallet-header">
          <h1>Payments Ledger</h1>
          <a className="wallet-nav" href="?recording">
            Explore the recorded run
          </a>
          <p>Local demo with fictional accounts.</p>
          <label className="inline-flex items-center gap-2">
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
        <p className="wallet-status" role="status">
          {notice || (busy ? 'Loading…' : '')}
        </p>
        {screen.kind === 'choose' && (
          <section className="wallet-panel" aria-labelledby="choose-customer">
            <h2 id="choose-customer" ref={panelHeading} tabIndex={-1}>
              Choose a demo account
            </h2>
            {screen.customers.length === 0 && (
              <p>No demo customers are available.</p>
            )}
            <form onSubmit={signIn}>
              <label htmlFor="actor">Account</label>
              <select
                id="actor"
                name="actor"
                defaultValue=""
                required
                disabled={busy}
              >
                <option value="" disabled>
                  Select an account
                </option>
                {screen.customers.map((customer) => (
                  <option key={customer.code} value={customer.code}>
                    {customer.name}
                  </option>
                ))}
                <option value="operator">Operator</option>
              </select>
              <button type="submit" disabled={busy}>
                Open wallet
              </button>
            </form>
          </section>
        )}
        {screen.kind === 'wallet' && (
          <div className="grid items-start gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(0,3fr)]">
            <section className="wallet-panel" aria-labelledby="wallet-actor">
              <h2 id="wallet-actor" ref={panelHeading} tabIndex={-1}>
                {screen.session.name}
              </h2>
              {screen.session.role === 'customer' ? (
                <>
                  <p>Available balance</p>
                  {screen.balance === null ? (
                    <p>Balance unavailable.</p>
                  ) : (
                    <p className="wallet-balance">
                      {formatCents(screen.balance)}
                    </p>
                  )}
                  <button
                    type="button"
                    disabled={busy || sending}
                    onClick={() => refreshWallet(screen.session)}
                  >
                    Refresh balance
                  </button>
                </>
              ) : (
                <p>The operator session has no customer wallet.</p>
              )}
              <button
                className="wallet-secondary"
                type="button"
                disabled={busy || sending}
                onClick={() => signOut(screen.session.actor)}
              >
                Sign out
              </button>
            </section>
            {screen.session.role === 'customer' && (
              <TransferPanel
                key={screen.session.actor}
                actor={screen.session.actor}
                client={client}
                disabled={busy}
                pending={sending}
                onPending={setSending}
                onConfirmed={() => setRevision((value) => value + 1)}
                onPosted={(balance) =>
                  setScreen((current) =>
                    current.kind === 'wallet' &&
                    current.session.actor === screen.session.actor
                      ? { ...current, balance }
                      : current,
                  )
                }
                recoverActor={recoverStale}
              />
            )}
          </div>
        )}
        {screen.kind === 'wallet' && screen.session.role === 'customer' && (
          <StatementPanel
            key={screen.session.actor}
            actor={screen.session.actor}
            client={client}
            revision={revision}
            disabled={busy || sending}
            onRefresh={() => refreshWallet(screen.session)}
            recoverActor={recoverStale}
          />
        )}
        {screen.kind === 'unavailable' && (
          <button
            type="button"
            disabled={busy}
            onClick={() => run((signal) => loadScreen(client, signal))}
          >
            Try again
          </button>
        )}
      </div>
    </main>
  )
}

/** Restores the current identity or loads the public customer choices for a signed-out visitor. */
async function loadScreen(
  client: WalletClient,
  signal: AbortSignal,
  allowRecovery = true,
): Promise<Update> {
  const session = await client.readSession(signal)
  if (!session.ok)
    return {
      screen: { kind: 'unavailable' },
      notice: 'Could not load the wallet session.',
    }
  if (session.value)
    return readWallet(
      client,
      session.value,
      signal,
      allowRecovery ? () => restoreCurrentActor(client, signal) : undefined,
    )
  const customers = await client.listCustomers(signal)
  return customers.ok
    ? { screen: { kind: 'choose', customers: customers.value } }
    : {
        screen: { kind: 'unavailable' },
        notice: 'Could not load the demo customers.',
      }
}

/** Recovers once without letting repeated actor changes create a retry loop. */
async function restoreCurrentActor(
  client: WalletClient,
  signal: AbortSignal,
): Promise<Update> {
  const update = await loadScreen(client, signal, false)
  return {
    ...update,
    notice:
      update.notice ??
      (update.screen?.kind === 'choose'
        ? 'The demo session ended. Choose an account.'
        : 'Another tab changed the session. Showing the current account.'),
  }
}

/** Loads the server-side balance for one actor, or triggers session recovery on a stale response. */
async function readWallet(
  client: WalletClient,
  session: SessionView,
  signal: AbortSignal,
  recover?: () => Promise<Update>,
): Promise<Update> {
  if (session.role === 'operator')
    return { screen: { kind: 'wallet', session, balance: null } }
  const result = await client.readBalance(session.actor, signal)
  if (!result.ok && isStale(result.error)) {
    return (
      recover?.() ?? {
        screen: { kind: 'unavailable' },
        notice: 'The demo session changed. Try again.',
      }
    )
  }
  return result.ok
    ? {
        screen: { kind: 'wallet', session, balance: result.value.balanceCents },
      }
    : {
        screen: { kind: 'wallet', session, balance: null },
        notice: 'Could not load the balance.',
      }
}

/** Treats a changed actor or an expired cookie as a reason to reload the session. */
function isStale(failure: WalletFailure): boolean {
  return (
    failure.kind === 'http' &&
    ((failure.status === 409 && failure.code === 'session_changed') ||
      (failure.status === 401 && failure.code === 'session_required'))
  )
}
