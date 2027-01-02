/** Shows whether the web app can reach the API before any wallet features are available. */
import { useEffect, useState } from 'react'
import { readApiHealth } from './health.ts'

export function App() {
  const [status, setStatus] = useState('Checking API connection…')

  useEffect(() => {
    const request = new AbortController()

    // An unmounted component no longer needs the response, including during development reloads.
    void readApiHealth(request.signal)
      .then((healthy) => {
        if (!request.signal.aborted)
          setStatus(healthy ? 'API is available.' : 'API is unavailable.')
      })
      .catch(() => {
        if (!request.signal.aborted) setStatus('API is unavailable.')
      })

    return () => request.abort()
  }, [])

  return (
    <main className="mx-auto max-w-xl p-8">
      <h1 className="text-3xl font-semibold">Payments Ledger</h1>
      <p className="mt-4" role="status">
        {status}
      </p>
    </main>
  )
}
