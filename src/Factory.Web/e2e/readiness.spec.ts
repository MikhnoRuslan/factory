import { expect, test } from '@playwright/test'

test('a red readiness check warns on the project page and links to its output', async ({ page }) => {
  await page.goto('/projects/docs-portal')
  await expect(page.getByText('The readiness check found what will not work')).toBeVisible()
  await page.getByRole('link', { name: 'Open the check' }).click()
  await expect(page).toHaveURL(/\/projects\/docs-portal\/settings#readiness$/)
  const card = page.locator('#readiness')
  await expect(card.getByText('Not ready')).toBeVisible()
  await card.getByRole('button', { name: 'Output' }).click()
  await expect(card.locator('.readiness-output')).toContainText('Missing script')
})

test('the fix of an item saves a new profile version and checks again', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const card = page.locator('#readiness')
  // Folded by default: the head keeps the state, the items open on a click.
  await expect(card.locator('.readiness-row')).toHaveCount(0)
  await card.getByRole('button', { name: /Readiness check/ }).click()
  await expect(card.locator('.readiness-row.warning', { hasText: 'Unit' })).toBeVisible()
  await card.getByRole('button', { name: 'Fix' }).click()
  // The new check fills in group by group: one is being checked, the previous items are gone.
  await expect(card.locator('.readiness-group[aria-busy="true"]')).toHaveCount(1)
  await expect(page.getByText('profile v2')).toBeVisible({ timeout: 15_000 })
  await expect(card.locator('.readiness-row.ok', { hasText: 'Unit' })).toBeVisible({ timeout: 15_000 })
  await expect(card.getByRole('button', { name: 'Fix' })).toHaveCount(0)
})

test('a red check does not keep a task from being created', async ({ page }) => {
  await page.goto('/tasks/new?project=docs-portal')
  await expect(page.getByText('The readiness check found what will not work')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Create task' })).toBeEnabled()
})
