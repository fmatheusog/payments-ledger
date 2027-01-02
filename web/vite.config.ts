/** Builds the React app and mirrors the API's same-origin paths in local development. */
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig(({ mode }) => ({
  // Pages serves the same recording below the repository path, with a separate output directory.
  base: mode === 'demo' ? '/payments-ledger/' : '/',
  build: { outDir: mode === 'demo' ? 'dist-demo' : 'dist' },
  plugins: [react(), tailwindcss()],
  server: {
    host: '127.0.0.1',
    port: 4230,
    strictPort: true,
    proxy: { '/api': 'http://127.0.0.1:4231' },
  },
}))
