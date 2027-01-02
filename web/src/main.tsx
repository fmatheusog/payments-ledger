/** Mounts the browser entry point and its styles. */
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './styles.css'

const root = document.getElementById('root')
if (!root) throw new Error('The page is missing its React mount point')

// Choose the read-only surface before loading the wallet's live HTTP client.
const mode = import.meta.env.MODE
const showRecording =
  mode === 'demo' || new URLSearchParams(location.search).has('recording')
const Screen = showRecording
  ? (await import('./recording/explorer.tsx')).RecordingExplorer
  : (await import('./app.tsx')).App

createRoot(root).render(
  <StrictMode>
    <Screen />
  </StrictMode>,
)
