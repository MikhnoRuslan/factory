import { expect, test } from '@playwright/test'

test('a new run lists every case with its criteria and the one it is on', async ({ page }) => {
  await page.goto('/evals')
  await page.getByRole('button', { name: 'Start run' }).click()
  const pager = page.getByRole('navigation', { name: 'Pages: cases' })
  await expect(pager).toContainText('of 24')
  await expect(page.locator('tr', { hasText: 'running…' })).toHaveCount(1)
  await expect(page.locator('tr', { hasText: 'waiting' }).first()).toBeVisible()
  await expect(page.locator('tr', { hasText: 'hidden tests' }).first()).toBeVisible()
})

test('one case of a done run is run again on its own', async ({ page }) => {
  await page.goto('/evals')
  await page.getByRole('button', { name: 'Rerun bugfix-001' }).click()
  await expect(page.locator('.toast.success', { hasText: 'bugfix-001 is queued to run again' })).toBeVisible()
  await expect(page.locator('tr', { hasText: 'bugfix-001' })).toContainText('attempt 2')
  // The run gets its status back once the case ended.
  await expect(page.getByRole('button', { name: 'Start run' })).toBeEnabled({ timeout: 15_000 })
  await expect(page.locator('tr', { hasText: 'bugfix-001' })).toContainText('passed')
})
