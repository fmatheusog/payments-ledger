/** Exercises a first transfer through the production wallet, API and disposable PostgreSQL. */
import AxeBuilder from '@axe-core/playwright'
import { expect, test } from '@playwright/test'

test('logs in, reviews and posts a transfer in the wallet', async ({
  page,
}) => {
  await page.setViewportSize({ width: 360, height: 850 })
  await page.emulateMedia({ colorScheme: 'dark' })
  await page.goto('/')
  await expect(
    page.getByText('Local demo with fictional accounts.'),
  ).toBeVisible()
  await page.getByLabel('Account', { exact: true }).selectOption('alba')
  await page.getByRole('button', { name: 'Open wallet' }).click()
  await expect(
    page.getByRole('heading', { name: 'Alba da Nuvem' }),
  ).toBeVisible()
  await expect(page.locator('.wallet-balance')).toHaveText(/500,00/)
  await page.getByLabel('Recipient').selectOption('bento')
  await page.getByLabel('Amount in reais').fill('12,50')
  await page.getByLabel('Description').fill('Synthetic browser transfer')
  await page.getByRole('button', { name: 'Review transfer' }).click()
  await expect(
    page.getByRole('heading', { name: 'Review transfer' }),
  ).toBeFocused()
  await page.getByRole('button', { name: 'Confirm transfer' }).click()
  await expect(
    page.getByRole('heading', { name: 'Transfer confirmed' }),
  ).toBeFocused()
  await expect(page.locator('.wallet-balance')).toHaveText(/487,50/)

  const { violations } = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
    .analyze()
  expect(
    violations.map(({ id, nodes }) => ({
      id,
      targets: nodes.map(({ target }) => target),
    })),
  ).toEqual([])
})
