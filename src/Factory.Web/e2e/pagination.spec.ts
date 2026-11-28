import { expect, test } from '@playwright/test'

test('tasks list shows 20 per page and keeps the page in the URL', async ({ page }) => {
  await page.goto('/tasks')
  const pager = page.getByRole('navigation', { name: 'Pages: tasks' })
  await expect(pager).toContainText('1–20 of')
  await expect(page.locator('table.list tbody tr')).toHaveCount(20)
  await pager.getByRole('button', { name: 'Page 2' }).click()
  await expect(page).toHaveURL(/page=2/)
  await expect(pager).toContainText('21–40 of')
  await expect(pager.getByRole('button', { name: 'Page 2' })).toHaveAttribute('aria-current', 'page')
  await page.goBack()
  await expect(pager).toContainText('1–20 of')
})

test('changing a filter starts from the first page', async ({ page }) => {
  await page.goto('/tasks?page=3')
  await page.getByRole('button', { name: /Finished/ }).click()
  await expect(page).not.toHaveURL(/page=/)
  await expect(page.getByRole('navigation', { name: 'Pages: tasks' })).toContainText('1–20 of')
})

test('kanban columns paginate independently', async ({ page }) => {
  await page.goto('/projects/orders-api')
  const done = page.getByRole('region', { name: 'Done' })
  await expect(done.locator('.kcard')).toHaveCount(20)
  await done.getByRole('button', { name: 'Next page' }).click()
  await expect(page).toHaveURL(/donePage=2/)
  await expect(done.getByRole('navigation')).toContainText('2 / 2')
})

test('eval cases paginate and the failed-only filter resets the page', async ({ page }) => {
  await page.goto('/evals')
  const pager = page.getByRole('navigation', { name: 'Pages: cases' })
  await pager.getByRole('button', { name: 'Page 2' }).click()
  await expect(pager).toContainText('21–24 of 24')
  // The checkbox is driven by the URL, which the router updates asynchronously: click, then wait for the result.
  const onlyFailed = page.getByLabel('failed only')
  await onlyFailed.click()
  await expect(onlyFailed).toBeChecked()
  await expect(page).toHaveURL(/failed=1/)
  await expect(page).not.toHaveURL(/casesPage/)
  await page.goBack()
  await expect(onlyFailed).not.toBeChecked()
  await expect(pager).toContainText('21–24 of 24')
})

test('a list that fits on one page has no pager', async ({ page }) => {
  await page.goto('/inbox')
  await expect(page.locator('.inbox-item').first()).toBeVisible() // data loaded, not the loading screen
  await expect(page.getByRole('navigation', { name: /Pages/ })).toHaveCount(0)
})
