/** Displays Brazilian reais from exact integer cents, without dividing or rounding money. */
export function formatCents(cents: number): string {
  if (!Number.isSafeInteger(cents))
    throw new RangeError('Expected exact integer cents')
  const digits = String(cents).replace('-', '').padStart(3, '0')
  const whole = digits.slice(0, -2).replace(/\B(?=(\d{3})+(?!\d))/g, '.')
  const sign = cents < 0 ? '−' : ''
  return `${sign}R$\u00a0${whole},${digits.slice(-2)}`
}

/** Converts a plain decimal string to the API's whole cents without floating-point arithmetic. */
export function parseTransferCents(input: string): number | null {
  const match = /^(\d+)(?:[.,](\d{1,2}))?$/.exec(input.trim())
  if (!match?.[1]) return null

  const fraction = match[2] ?? ''
  const digits = `${match[1]}${fraction.padEnd(2, '0')}`.replace(/^0+/, '')
  // Validate the cent string before converting it to a safe JSON integer.
  if (
    digits.length === 0 ||
    digits.length > 9 ||
    (digits.length === 9 && digits > '100000000')
  ) {
    return null
  }
  return Number(digits)
}
