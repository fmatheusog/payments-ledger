/** Displays Brazilian reais from exact integer cents, without dividing or rounding money. */
export function formatCents(cents: number): string {
  if (!Number.isSafeInteger(cents))
    throw new RangeError('Expected exact integer cents')
  const digits = String(cents).replace('-', '').padStart(3, '0')
  const whole = digits.slice(0, -2).replace(/\B(?=(\d{3})+(?!\d))/g, '.')
  const sign = cents < 0 ? '−' : ''
  return `${sign}R$\u00a0${whole},${digits.slice(-2)}`
}
