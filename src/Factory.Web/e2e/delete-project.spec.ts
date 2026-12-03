import { expect, test } from '@playwright/test'

test('a project is deleted from the factory after its name is typed', async ({ page }) => {
  await page.goto('/projects/new')
  await page.getByLabel('GitHub or Bitbucket repository URL').fill('https://github.com/acme/legacy-crm')
  await page.getByLabel('GitHub or Bitbucket repository URL').press('Enter')
  await page.getByRole('button', { name: 'Connect project' }).click()
  await expect(page).toHaveURL(/\/projects\/legacy-crm\/settings$/)
  // The check that starts on connection keeps the project until it ends.
  await expect(page.locator('#readiness .readiness-state')).toHaveClass(/ (ok|warning|failed)$/, { timeout: 15_000 })

  const card = page.locator('#delete-project')
  await card.getByRole('button', { name: 'Delete project…' }).click()
  await expect(card.getByRole('button', { name: 'Delete for good' })).toBeDisabled()
  await card.getByLabel('Type legacy-crm to confirm').fill('legacy-crm')
  await card.getByRole('button', { name: 'Delete for good' }).click()

  await expect(page).toHaveURL(/\/$/)
  await expect(page.locator('.toast.success')).toHaveText(/Project legacy-crm deleted/)
  await expect(page.getByRole('complementary', { name: 'Navigation' }).getByRole('link', { name: /legacy-crm/ })).toHaveCount(0)
})

test('a project with unfinished tasks is not deleted and the error toast is red', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const card = page.locator('#delete-project')
  await card.getByRole('button', { name: 'Delete project…' }).click()
  await card.getByLabel('Type orders-api to confirm').fill('orders-api')
  await card.getByRole('button', { name: 'Delete for good' }).click()
  await expect(page.locator('.toast.error')).toContainText('unfinished tasks')
  await expect(page).toHaveURL(/\/projects\/orders-api\/settings$/)
})
