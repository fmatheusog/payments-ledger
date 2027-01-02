/** Loses an actual committed response before testing same-tab wallet recovery. */
import AxeBuilder from '@axe-core/playwright'
import { expect, type Page, test } from '@playwright/test'

const transferPath = '/api/v1/transfers'

type Attempt = { key: string; actor: string; body: string }
type Receipt = { id: string; entry: { amountCents: number } }

/** Opens a fictional customer and reads the balance from the current server session. */
async function openWallet(page: Page, actor: string) {
  await page.goto('/')
  await page.getByLabel('Account', { exact: true }).selectOption(actor)
  await page.getByRole('button', { name: 'Open wallet' }).click()
  await expect(page.getByLabel('Recipient')).toBeVisible()
  return readBalance(page, actor)
}

/** Measures the real account state independently of the transfer receipt. */
async function readBalance(page: Page, actor: string): Promise<number> {
  const response = await page.request.get('/api/v1/account', {
    headers: { 'Expected-Actor': actor },
  })
  expect(response.ok()).toBe(true)
  const { balanceCents } = (await response.json()) as { balanceCents: number }
  expect(Number.isSafeInteger(balanceCents)).toBe(true)
  return balanceCents
}

/** Confirms the fields shown on the review as a normal wallet customer. */
async function reviewTransfer(
  page: Page,
  receiver: string,
  description: string,
) {
  await page.getByLabel('Recipient').selectOption(receiver)
  await page.getByLabel('Amount in reais').fill('12,50')
  await page.getByLabel('Description').fill(description)
  await page.getByRole('button', { name: 'Review transfer' }).click()
  await expect(
    page.getByRole('heading', { name: 'Review transfer' }),
  ).toBeFocused()
}

/** Confirms the current review after any test setup has completed. */
async function confirmTransfer(page: Page) {
  await page.getByRole('button', { name: 'Confirm transfer' }).click()
}

/** Records only operation fields. The first request commits normally before its response is broken. */
async function loseResponse(
  page: Page,
  allowReplay: () => boolean = () => true,
) {
  const attempts: Attempt[] = []
  const receipts: Receipt[] = []
  const markers: Array<string | undefined> = []
  await page.route(transferPath, async (route) => {
    const request = route.request()
    expect(request.method()).toBe('POST')
    const headers = request.headers()
    attempts.push({
      key: headers['idempotency-key'] ?? '',
      actor: headers['expected-actor'] ?? '',
      body: request.postData() ?? '',
    })

    if (attempts.length === 1 || allowReplay()) {
      const upstream = await route.fetch({ maxRedirects: 0, maxRetries: 0 })
      try {
        expect(upstream.status()).toBe(201)
        receipts.push((await upstream.json()) as Receipt)
        markers.push(upstream.headers()['idempotency-replayed'])
        if (attempts.length > 1) {
          await route.fulfill({ response: upstream })
          return
        }
      } finally {
        await upstream.dispose()
      }
    }

    // Nothing from the first committed response reaches the app. Disallowed retries never reach the API.
    await route.abort('connectionreset')
  })
  return { attempts, receipts, markers }
}

/** Confirms real replay, unchanged intent, and exactly one debit in the customer's current balance. */
async function expectOneTransfer(
  page: Page,
  proof: Awaited<ReturnType<typeof loseResponse>>,
  actor: string,
  opening: number,
) {
  await expect(
    page.getByRole('heading', { name: 'Transfer confirmed' }),
  ).toBeFocused()
  expect(proof.receipts).toHaveLength(2)
  expect(proof.receipts[0]?.entry.amountCents).toBe(-1250)
  expect(proof.receipts[0]?.id).toBeTruthy()
  expect(proof.receipts[1]).toEqual(proof.receipts[0])
  expect(proof.markers).toEqual([undefined, 'true'])
  const original = proof.attempts[0]
  expect(original?.actor).toBe(actor)
  expect(original?.key).toMatch(/^[0-9a-f]{8}-[0-9a-f-]{27}$/i)
  expect(
    proof.attempts.every(
      (attempt) => JSON.stringify(attempt) === JSON.stringify(original),
    ),
  ).toBe(true)
  await expect(page.getByText(proof.receipts[0]?.id ?? '')).toBeVisible()
  expect(await readBalance(page, actor)).toBe(opening - 1250)
}

test('recovers a committed transfer on the same page after a dropped response', async ({
  page,
}) => {
  await page.addInitScript(() => {
    const keys: string[] = []
    const randomUUID = crypto.randomUUID.bind(crypto)
    Object.defineProperty(window, 'walletTestKeys', { value: keys })
    crypto.randomUUID = () => {
      const key = randomUUID()
      keys.push(key)
      return key
    }
  })
  const opening = await openWallet(page, 'dante')
  const proof = await loseResponse(page)
  await reviewTransfer(page, 'eva', 'Synthetic first review')
  await page.getByRole('button', { name: 'Edit transfer' }).click()
  await reviewTransfer(page, 'eva', 'Synthetic same-page recovery')
  await confirmTransfer(page)
  await expectOneTransfer(page, proof, 'dante', opening)
  expect(proof.attempts).toHaveLength(2)
  const keys = await page.evaluate(
    () => (window as Window & { walletTestKeys?: string[] }).walletTestKeys,
  )
  expect(new Set(keys).size).toBe(2)
  expect(proof.attempts[0]?.key).toBe(keys?.[1])
})

test('restores the same transfer after a reload only for its original customer', async ({
  page,
  baseURL,
}) => {
  const opening = await openWallet(page, 'gabi')
  let allowReplay = false
  const proof = await loseResponse(page, () => allowReplay)
  await reviewTransfer(page, 'hugo', 'Synthetic reload recovery')
  await confirmTransfer(page)
  await expect(
    page.getByRole('button', { name: 'Retry transfer' }),
  ).toBeEnabled()
  expect(proof.attempts).toHaveLength(2)
  expect(proof.receipts).toHaveLength(1)

  // A second tab changes the shared cookie. The pending transfer stays isolated in its original tab.
  const other = await page.context().newPage()
  try {
    const response = await other.request.post('/api/v1/session', {
      data: { actor: 'felix' },
      headers: { Origin: baseURL ?? '' },
    })
    expect(response.ok()).toBe(true)
    await page.reload()
    await expect(
      page.getByRole('heading', { name: 'Félix do Lago' }),
    ).toBeVisible()
    await expect(
      page.getByRole('button', { name: 'Review transfer' }),
    ).toBeVisible()
    expect(proof.attempts).toHaveLength(2)
    await expect(page.getByText('Synthetic reload recovery')).not.toBeVisible()

    const originalActor = await other.request.post('/api/v1/session', {
      data: { actor: 'gabi' },
      headers: { Origin: baseURL ?? '' },
    })
    expect(originalActor.ok()).toBe(true)
  } finally {
    await other.close()
  }

  allowReplay = true
  await page.reload()
  await expectOneTransfer(page, proof, 'gabi', opening)
  expect(proof.attempts).toHaveLength(3)
})

test('blocks the first transfer when the tab cannot save it', async ({
  page,
}) => {
  const opening = await openWallet(page, 'cora')
  await reviewTransfer(page, 'bento', 'Synthetic blocked storage')
  await page.evaluate(() => {
    Object.defineProperty(window, 'sessionStorage', {
      get() {
        throw new DOMException('Synthetic blocked storage', 'SecurityError')
      },
    })
  })
  let posted = false
  await page.route(transferPath, async (route) => {
    posted = true
    await route.abort()
  })
  await confirmTransfer(page)
  await expect(page.getByRole('alert')).toContainText(
    'This tab could not save the transfer',
  )
  expect(posted).toBe(false)
  expect(await readBalance(page, 'cora')).toBe(opening)
})

test('focuses a manual retry mismatch and keeps it stopped after reload', async ({
  page,
}, testInfo) => {
  const opening = await openWallet(page, 'felix')
  let posts = 0
  await page.route(transferPath, async (route) => {
    posts += 1
    if (posts === 2 || posts > 3) {
      await route.abort()
      return
    }

    const upstream = await route.fetch({ maxRedirects: 0, maxRetries: 0 })
    try {
      expect(upstream.status()).toBe(201)
      if (posts === 1) {
        await route.abort('connectionreset')
        return
      }

      expect(upstream.headers()['idempotency-replayed']).toBe('true')
      const receipt = (await upstream.json()) as Receipt
      const headers = { ...upstream.headers() }
      delete headers['content-length']
      await route.fulfill({
        response: upstream,
        headers,
        json: { ...receipt, description: 'Synthetic inconsistent receipt' },
      })
    } finally {
      await upstream.dispose()
    }
  })

  await reviewTransfer(page, 'eva', 'Synthetic receipt check')
  await confirmTransfer(page)
  const retry = page.getByRole('button', { name: 'Retry transfer' })
  await expect(retry).toBeEnabled()
  await retry.click()
  const outcome = page.getByRole('heading', {
    name: 'Transfer outcome unknown',
  })
  await expect(outcome).toBeFocused()
  await expect(
    page.getByText(/receipt differs from the saved transfer/i),
  ).toBeVisible()
  await page.reload()
  await expect(
    page.getByText(/receipt differs from the saved transfer/i),
  ).toBeVisible()
  await expect(retry).toHaveCount(0)
  expect(posts).toBe(3)
  expect(await readBalance(page, 'felix')).toBe(opening - 1250)

  // Check the recovered warning in both themes and the viewport sizes used by the wallet design.
  for (const colorScheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme })
    for (const width of [360, 768, 1440]) {
      await page.setViewportSize({ width, height: 850 })
      expect(
        await page.evaluate(
          () => document.documentElement.scrollWidth <= innerWidth,
        ),
      ).toBe(true)
      const { violations } = await new AxeBuilder({ page })
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
        .analyze()
      expect(violations.map(({ id }) => id)).toEqual([])
      if (process.env.LEDGER_CAPTURE_RECOVERY === '1') {
        await page.screenshot({
          path: testInfo.outputPath(`recovery-${colorScheme}-${width}.png`),
        })
      }
    }
  }
  expect(posts).toBe(3)
})
