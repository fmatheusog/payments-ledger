/** Verifies the read-only explorer with recorded data and no wallet traffic. */
import { createHash } from 'node:crypto'
import AxeBuilder from '@axe-core/playwright'
import { test as browserTest, expect, type Page } from '@playwright/test'

const recordingPath = '**/recordings/simultaneous-transfers.json'
const deployedRevision =
  process.env.LEDGER_DEMO_ORIGIN && process.env.GITHUB_SHA
const explorerPage = process.env.LEDGER_BROWSER_ORIGIN
  ? './?recording'
  : deployedRevision
    ? `./?revision=${encodeURIComponent(deployedRevision)}`
    : './'

/** Checks the actual document loaded by Chromium when CI supplies the tested digest. */
async function openExplorer(page: Page) {
  const response = await page.goto(explorerPage)
  const expectedDigest = process.env.DEMO_INDEX_SHA256
  if (expectedDigest) {
    if (!response?.ok())
      throw new Error('The published demo document did not load')
    const digest = createHash('sha256')
      .update(await response.body())
      .digest('hex')
    expect(digest).toBe(expectedDigest)
  }
}

// Block unexpected traffic before dispatch and make every explorer scenario assert the boundary.
const test = browserTest.extend<{ readOnlyTraffic: undefined }>({
  readOnlyTraffic: [
    async ({ context }, use) => {
      const blocked: string[] = []
      await context.route('**/*', async (route) => {
        const request = route.request()
        if (
          request.method() !== 'GET' ||
          /\/api(?:\/|$)/i.test(new URL(request.url()).pathname)
        ) {
          blocked.push(request.url())
          await route.abort()
          return
        }
        await route.fallback()
      })
      await use(undefined)
      expect(blocked).toEqual([])
    },
    { auto: true },
  ],
})

test('steps, changes speed and stops at the end of the selected group', async ({
  page,
}) => {
  await page.clock.install({ time: new Date('2027-01-02T12:00:00Z') })
  await openExplorer(page)
  const playback = page.getByRole('region', { name: 'Recording playback' })
  const previous = playback.getByRole('button', { name: 'Previous' })
  const next = playback.getByRole('button', { name: 'Next' })
  await expect(playback.getByText('1 of 160', { exact: true })).toBeVisible()
  await page.clock.pauseAt(new Date('2027-01-02T12:05:00Z'))
  await expect(previous).toBeDisabled()
  await next.focus()
  await page.keyboard.press('Enter')
  await expect(playback.getByText('2 of 160', { exact: true })).toBeVisible()
  await expect(next).toBeFocused()
  await previous.click()
  await expect(playback.getByText('1 of 160', { exact: true })).toBeVisible()

  await playback.getByLabel('Playback group').selectOption('replies')
  await expect(playback.getByText('1 of 40', { exact: true })).toBeVisible()
  await playback.getByLabel('Speed').selectOption('2')
  await playback.getByRole('button', { name: 'Play', exact: true }).click()
  const pause = playback.getByRole('button', { name: 'Pause' })
  await expect(pause).toBeFocused()
  await page.clock.runFor(399)
  await expect(playback.getByText('1 of 40', { exact: true })).toBeVisible()
  await page.clock.runFor(1)
  await expect(playback.getByText('2 of 40', { exact: true })).toBeVisible()
  await page.keyboard.press('Space')
  await expect(
    playback.getByRole('button', { name: 'Play', exact: true }),
  ).toBeFocused()
  await page.clock.runFor(1600)
  await expect(playback.getByText('2 of 40', { exact: true })).toBeVisible()
  await playback.getByRole('button', { name: 'Play', exact: true }).click()
  await page.getByLabel('Outcome').selectOption('replayed')
  await expect(playback.getByText('Playback paused.')).toHaveCount(1)
  const position = playback.locator('.recording-position')
  const positionAfterFilter = await position.textContent()
  await page.clock.runFor(1600)
  await expect(position).toHaveText(positionAfterFilter ?? '')
  await page.getByLabel('Outcome').selectOption('all')

  const replies = page.getByRole('table', {
    name: 'Replies without new journal entries',
  })
  await replies
    .getByRole('button', { name: /^Inspect request/ })
    .nth(38)
    .click()
  await expect(playback.getByText('39 of 40', { exact: true })).toBeVisible()
  await playback.getByRole('button', { name: 'Play', exact: true }).click()
  await page.clock.runFor(400)
  await expect(playback.getByText('40 of 40', { exact: true })).toBeVisible()
  await expect(
    playback.getByRole('button', { name: 'Play', exact: true }),
  ).toBeFocused()
  await expect(next).toBeDisabled()
  await expect(
    playback.getByText('Playback reached the end of this group.'),
  ).toHaveCount(1)
})

test('pauses playback before changing a receipt containing keyboard focus', async ({
  page,
}) => {
  await page.clock.install({ time: new Date('2027-01-02T12:00:00Z') })
  await openExplorer(page)
  const playback = page.getByRole('region', { name: 'Recording playback' })
  await playback.getByLabel('Playback group').selectOption('replies')
  const original = page.getByRole('button', {
    name: /^Inspect original request/,
  })
  await expect(original).toBeVisible()
  await page.clock.pauseAt(new Date('2027-01-02T12:05:00Z'))
  await playback.getByRole('button', { name: 'Play', exact: true }).click()
  await original.focus()
  await expect(playback.getByText('Playback paused.')).toHaveCount(1)
  await page.clock.runFor(1600)
  await expect(playback.getByText('1 of 40', { exact: true })).toBeVisible()
  await expect(original).toBeFocused()
})

test('inspects real postings, receipts and replays without calling the API', async ({
  page,
}) => {
  await openExplorer(page)
  await expect(
    page.getByRole('heading', { name: 'Recorded demo · Read only' }),
  ).toBeVisible()
  await expect(page.getByRole('link', { name: 'Back to wallet' })).toHaveCount(
    process.env.LEDGER_BROWSER_ORIGIN ? 1 : 0,
  )
  await expect(page.getByRole('status')).toHaveText(
    '200 of 200 recorded requests',
  )
  const source = page.getByRole('link', { name: /^[0-9a-f]{40}$/ })
  await expect(source).toHaveAttribute(
    'href',
    /github\.com\/fmatheusog\/payments-ledger\/commit\/[0-9a-f]{40}$/,
  )

  const posted = page.getByRole('table', {
    name: 'Posted transfers',
    exact: true,
  })
  await expect(posted.getByRole('row')).toHaveCount(161)
  const replies = page.getByRole('table', {
    name: 'Replies without new journal entries',
  })
  await expect(replies.getByRole('row')).toHaveCount(41)
  const row = posted.getByRole('button', { name: /^Inspect request / }).nth(1)
  const label = await row.getAttribute('aria-label')
  const receipt = page.getByRole('heading', {
    name: `Request #${label?.split(' ').at(-1)}`,
    exact: true,
  })
  await row.focus()
  await page.keyboard.press('Enter')
  await expect(receipt).toBeFocused()
  await page.getByRole('button', { name: 'Back to selected request' }).click()
  await expect(row).toBeFocused()

  await page.getByLabel('Outcome').selectOption('replayed')
  await expect(replies.getByRole('row')).toHaveCount(11)
  await expect(
    page.getByText('This request created no journal entries.'),
  ).toBeVisible()
  await page.getByRole('button', { name: /^Inspect original request/ }).click()
  await expect(posted.locator('button[aria-current="true"]')).toHaveCount(1)
  await page.getByLabel('Account').focus()
  await page.getByLabel('Account').selectOption('bento')
  await expect(
    posted.getByRole('columnheader', { name: 'Balance after entry' }),
  ).toBeVisible()
  await expect(page.getByLabel('Account')).toBeFocused()
})

test('distinguishes unavailable and invalid files and allows an explicit retry', async ({
  page,
}) => {
  let unavailable = true
  await page.route(recordingPath, (route) =>
    unavailable
      ? route.fulfill({ status: 503 })
      : route.fulfill({ json: { version: 0 } }),
  )
  await openExplorer(page)
  await expect(page.getByRole('status')).toHaveText(
    'Couldn’t load the recording.',
  )
  unavailable = false
  await page.getByRole('button', { name: 'Retry' }).click()
  await expect(page.getByRole('status')).toHaveText(
    'This recording couldn’t be verified.',
  )
  await expect(
    page.getByRole('heading', { name: 'Recorded concurrency explorer' }),
  ).toBeFocused()
  await expect(page.getByRole('table')).toHaveCount(0)
  await expect(
    page.getByRole('heading', { name: 'Recorded demo · Read only' }),
  ).toBeVisible()
})

for (const width of [360, 768, 1440]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`recording content reflows with no axe violations at ${width}px in ${theme}`, async ({
      page,
    }, info) => {
      await page.setViewportSize({ width, height: 960 })
      await page.emulateMedia({ colorScheme: theme, reducedMotion: 'reduce' })
      await openExplorer(page)
      await expect(page.getByRole('status')).toHaveText(
        '200 of 200 recorded requests',
      )
      expect(
        await page
          .locator('html')
          .evaluate((root) => root.scrollWidth <= root.clientWidth),
      ).toBe(true)
      const { violations } = await new AxeBuilder({ page })
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
        .analyze()
      expect(
        violations.map(({ id, nodes }) => ({
          id,
          targets: nodes.map(({ target }) => target),
        })),
      ).toEqual([])
      await page.screenshot({
        path: info.outputPath(`recording-${width}-${theme}.png`),
      })
      if (width === 360) {
        const skip = page.getByRole('link', {
          name: 'Skip to recorded requests',
        })
        await skip.focus()
        await page.keyboard.press('Enter')
        await expect(page.locator('#recording-requests')).toBeFocused()
        const scroller = page.getByRole('region', { name: 'Posted transfers' })
        await scroller.focus()
        await page.keyboard.press('ArrowRight')
        await expect
          .poll(() => scroller.evaluate((region) => region.scrollLeft))
          .toBeGreaterThan(0)
        await page.screenshot({
          path: info.outputPath(`recording-table-${theme}.png`),
        })
        await page.setViewportSize({ width: 320, height: 960 })
        await page.addStyleTag({ content: 'html { font-size: 200%; }' })
        expect(
          await page
            .locator('html')
            .evaluate((root) => root.scrollWidth <= root.clientWidth),
        ).toBe(true)
      }
    })
  }
}
