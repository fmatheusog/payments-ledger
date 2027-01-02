/** Reads the health endpoint through the same origin as the browser app. */
export async function readApiHealth(signal: AbortSignal): Promise<boolean> {
  const response = await fetch('/api/v1/health', { signal })
  if (!response.ok) return false

  const health: unknown = await response.json()
  return (
    typeof health === 'object' &&
    health !== null &&
    'status' in health &&
    health.status === 'ok'
  )
}
