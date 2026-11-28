import { expect, test } from '@playwright/test'

test('reviewers keep a trailing comma and can be saved without blur', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  const field = page.getByLabel('Ревьюеры PR (через запятую)')
  await field.click()
  await field.press('End')
  await field.pressSequentially(', alice')
  await expect(field).toHaveValue(/, alice$/)
  const save = page.getByRole('button', { name: 'Сохранить' })
  await expect(save).toBeEnabled()
  await save.click()
  await expect(page.getByText('Профиль сохранён')).toBeVisible()
})

test('fundamental steps are locked, optional ones toggle and reset', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  await expect(page.getByRole('switch', { name: /Implement/ })).toBeDisabled()
  await page.getByRole('switch', { name: /Critic/ }).locator('xpath=..').click() // the input is visually hidden; its label is the control
  await expect(page.getByRole('button', { name: 'Сохранить' })).toBeEnabled()
  await page.getByRole('button', { name: 'Сбросить' }).click()
  await expect(page.getByRole('button', { name: 'Сохранить' })).toBeDisabled()
})

test('profile exports as factory.yaml', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const download = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Экспорт factory.yaml' }).click()
  expect((await download).suggestedFilename()).toBe('factory.yaml')
})

test('settings draft does not leak between projects', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  await page.getByRole('switch', { name: /Critic/ }).locator('xpath=..').click() // the input is visually hidden; its label is the control
  // Client-side navigation only: a full reload would reset the in-memory mock and hide the bug.
  await page.getByRole('link', { name: /docs-portal/ }).click()
  await page.getByRole('link', { name: 'Настройки' }).click()
  await expect(page).toHaveURL(/\/projects\/docs-portal\/settings$/)
  await expect(page.getByRole('button', { name: 'Сохранить' })).toBeDisabled()
})
