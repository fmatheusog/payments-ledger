/** Keeps unformatted integer cents exact at the browser display boundary. */
import { expect, it } from 'vitest'
import { formatCents } from './money.ts'

it.each([
  [0, 'R$\u00a00,00'],
  [1, 'R$\u00a00,01'],
  [123456, 'R$\u00a01.234,56'],
  [-1250, '−R$\u00a012,50'],
  [Number.MAX_SAFE_INTEGER, 'R$\u00a090.071.992.547.409,91'],
])('formats %d cents', (cents, expected) => {
  expect(formatCents(cents)).toBe(expected)
})
