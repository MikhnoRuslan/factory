import { expect, test } from '@playwright/test'

test('tasks list shows 20 per page and keeps the page in the URL', async ({ page }) => {
  await page.goto('/tasks')
  const pager = page.getByRole('navigation', { name: 'Страницы: задачи' })
  await expect(pager).toContainText('1–20 из')
  await expect(page.locator('table.list tbody tr')).toHaveCount(20)
  await pager.getByRole('button', { name: 'Страница 2' }).click()
  await expect(page).toHaveURL(/page=2/)
  await expect(pager).toContainText('21–40 из')
  await expect(pager.getByRole('button', { name: 'Страница 2' })).toHaveAttribute('aria-current', 'page')
  await page.goBack()
  await expect(pager).toContainText('1–20 из')
})

test('changing a filter starts from the first page', async ({ page }) => {
  await page.goto('/tasks?page=3')
  await page.getByRole('button', { name: /Завершены/ }).click()
  await expect(page).not.toHaveURL(/page=/)
  await expect(page.getByRole('navigation', { name: 'Страницы: задачи' })).toContainText('1–20 из')
})

test('kanban columns paginate independently', async ({ page }) => {
  await page.goto('/projects/orders-api')
  const done = page.getByRole('region', { name: 'Готово' })
  await expect(done.locator('.kcard')).toHaveCount(20)
  await done.getByRole('button', { name: 'Следующая страница' }).click()
  await expect(page).toHaveURL(/donePage=2/)
  await expect(done.getByRole('navigation')).toContainText('2 / 2')
})

test('eval cases paginate and the failed-only filter resets the page', async ({ page }) => {
  await page.goto('/evals')
  const pager = page.getByRole('navigation', { name: 'Страницы: кейсы' })
  await pager.getByRole('button', { name: 'Страница 2' }).click()
  await expect(pager).toContainText('21–24 из 24')
  // The checkbox is driven by the URL, which the router updates asynchronously: click, then wait for the result.
  const onlyFailed = page.getByLabel('только непройденные')
  await onlyFailed.click()
  await expect(onlyFailed).toBeChecked()
  await expect(page).toHaveURL(/failed=1/)
  await expect(page).not.toHaveURL(/casesPage/)
  await page.goBack()
  await expect(onlyFailed).not.toBeChecked()
  await expect(pager).toContainText('21–24 из 24')
})

test('a list that fits on one page has no pager', async ({ page }) => {
  await page.goto('/inbox')
  await expect(page.getByRole('navigation', { name: /Страницы/ })).toHaveCount(0)
})
