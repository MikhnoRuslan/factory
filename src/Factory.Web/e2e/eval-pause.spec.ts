import { expect, test } from '@playwright/test'

test('an eval run is paused, resumed and stopped from its row', async ({ page }) => {
  await page.goto('/evals')
  await page.getByRole('button', { name: 'Start run' }).click()
  const row = page.locator('tr', { hasText: 'running' }).first()
  await row.getByRole('button', { name: 'Pause' }).click()
  await expect(page.locator('.toast.success', { hasText: 'Run paused' })).toBeVisible()
  const paused = page.locator('tr', { hasText: 'paused' }).first()
  await expect(page.getByRole('button', { name: 'Run paused' })).toBeDisabled()
  await paused.getByRole('button', { name: 'Resume' }).click()
  await expect(page.locator('.toast.success', { hasText: 'Run resumed' })).toBeVisible()
  await page.locator('tr', { hasText: 'running' }).first().getByRole('button', { name: 'Stop' }).click()
  await expect(page.getByRole('button', { name: 'Start run' })).toBeEnabled()
})
