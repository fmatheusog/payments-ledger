/** Reads a real statement through the wallet while new transfers and a session change happen around it. */
import AxeBuilder from '@axe-core/playwright'
import { expect, type Page, test } from '@playwright/test'

/** Posts one real transfer with the page's own session cookie. */
async function transfer(page: Page, origin: string, description: string) {
  const response = await page.request.post('/api/v1/transfers', {
    headers: {
      Origin: origin,
      'Expected-Actor': 'gabi',
      'Idempotency-Key': crypto.randomUUID(),
    },
    data: { receiverCode: 'hugo', amountCents: 100, description },
  })
  expect(response.status()).toBe(201)
}

/** Fails on any automated WCAG violation in what is currently rendered. */
async function expectNoViolations(page: Page) {
  const { violations } = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
    .analyze()
  expect(
    violations.map(({ id, nodes }) => ({
      id,
      targets: nodes.map(({ target }) => target),
    })),
  ).toEqual([])
}

// These two customers are not used by the other wallet tests, whose opening balances stay untouched.
test('explains a balance line by line across pages and drops it when the session changes', async ({
  page,
  baseURL,
}, testInfo) => {
  const origin = new URL(baseURL ?? '').origin
  await page.goto('/')
  await page.getByLabel('Account', { exact: true }).selectOption('gabi')
  await page.getByRole('button', { name: 'Open wallet' }).click()
  await expect(page.getByLabel('Recipient')).toBeVisible()
  for (let index = 1; index <= 24; index++)
    await transfer(page, origin, `Statement line ${index}`)
  await page.reload()

  const statement = page.getByRole('region', { name: 'Statement' })
  const lines = statement.getByRole('listitem')
  await expect(lines).toHaveCount(20)
  // The newest line explains the balance shown above it.
  await expect(page.locator('.wallet-balance')).toHaveText(/336,00/)
  await expect(lines.first()).toContainText('Balance R$ 336,00')
  await expect(lines.first()).toContainText('Hugo da Lua')

  // A posting after the first page was read must not shift the older one.
  await transfer(page, origin, 'Arrived between pages')
  const older = statement.getByRole('button', { name: 'Show older entries' })
  await older.focus()
  await page.keyboard.press('Enter')
  await expect(lines).toHaveCount(25)
  await expect(older).toHaveCount(0)
  await expect(
    statement.getByRole('heading', { name: 'Statement' }),
  ).toBeFocused()
  await expect(statement.getByText('Arrived between pages')).toHaveCount(0)
  await expect(
    statement.getByText('Statement line 5', { exact: true }),
  ).toHaveCount(1)
  await expect(lines.last()).toContainText('Payment provider (fictional)')
  await expect(lines.last()).toContainText('+R$ 360,00')

  await lines
    .first()
    .getByRole('button', { name: /^Show transaction/ })
    .click()
  const detail = lines.first().locator('dl')
  await expect(detail).toContainText('Statement line 24')
  await expect(detail).toContainText('R$ 336,00')
  // Hugo's balance after receiving this transfer is 564,00 and never reaches the payer.
  await expect(detail).not.toContainText('564,00')

  for (const colorScheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme })
    for (const width of [360, 768, 1440]) {
      await page.setViewportSize({ width, height: 900 })
      await expectNoViolations(page)
      await page.screenshot({
        path: testInfo.outputPath(`statement-${colorScheme}-${width}.png`),
        fullPage: false,
        clip: await statementTop(page, width),
      })
    }
  }
  await page.setViewportSize({ width: 320, height: 900 })
  expect(
    await page.evaluate(
      () => document.documentElement.scrollWidth <= window.innerWidth,
    ),
  ).toBe(true)

  // Another tab signs in as a different customer; the next read must not mix the two histories.
  const switched = await page.request.post('/api/v1/session', {
    headers: { Origin: origin },
    data: { actor: 'hugo' },
  })
  expect(switched.ok()).toBe(true)
  await lines
    .nth(1)
    .getByRole('button', { name: /^Show transaction/ })
    .click()
  await expect(page.getByRole('heading', { name: 'Hugo da Lua' })).toBeVisible()
  await expect(page.getByText('Another tab changed the session.')).toBeVisible()
  await expect(statement.getByText('Gabi do Farol').first()).toBeVisible()
  await expect(lines.first()).toContainText('Balance R$ 565,00')
})

/** Frames the statement heading and first lines, so each capture stays readable. */
async function statementTop(page: Page, width: number) {
  const region = page.getByRole('region', { name: 'Statement' })
  await region.evaluate((element) => element.scrollIntoView({ block: 'start' }))
  const box = await region.boundingBox()
  if (!box) throw new Error('The statement is not visible')
  return {
    x: 0,
    y: Math.max(box.y, 0),
    width,
    height: Math.min(box.height, 600),
  }
}
