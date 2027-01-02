/** Mounts the browser entry point and its styles. */
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { App } from './app.tsx'
import './styles.css'

const root = document.getElementById('root')
if (!root) throw new Error('The page is missing its React mount point')

createRoot(root).render(
  <StrictMode>
    <App />
  </StrictMode>,
)
