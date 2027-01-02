/** Keeps unformatted integer cents exact at the browser display boundary. */
import { expect, it } from 'vitest'
import { formatCents, parseTransferCents } from './money.ts'

it.each([
  [0, 'R$\u00a00,00'],
  [1, 'R$\u00a00,01'],
  [123456, 'R$\u00a01.234,56'],
  [-1250, '−R$\u00a012,50'],
  [Number.MAX_SAFE_INTEGER, 'R$\u00a090.071.992.547.409,91'],
])('formats %d cents', (cents, expected) => {
  expect(formatCents(cents)).toBe(expected)
})

it.each([
  ['0,01', 1],
  ['12.5', 1250],
  ['0012,05', 1205],
  ['1000000,00', 100000000],
  ['1000000,01', null],
  ['1e2', null],
  ['0', null],
  ['1,234', null],
  ['1.234,56', null],
  ['-1', null],
])('parses transfer amount %s as exact cents', (input, expected) => {
  expect(parseTransferCents(input)).toBe(expected)
})
