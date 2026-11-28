import { expect, test } from '@playwright/test'

test('answering agent questions in Inbox moves the task on', async ({ page }) => {
  await page.goto('/inbox?task=M-58')
  const send = page.getByRole('button', { name: 'Отправить ответы' })
  await expect(send).toBeDisabled()
  const answers = page.getByPlaceholder('Ваш ответ')
  await answers.nth(0).fill('ISO 8601')
  await answers.nth(1).fill('Да, фильтр нужен')
  await send.click()
  await expect(page.locator('.inbox-item', { hasText: 'M-58' })).toHaveCount(0)
})

test('Inbox Back restores both the filter and the selected task', async ({ page }) => {
  await page.goto('/inbox?task=M-58')
  await expect(page.locator('.split-detail h1')).toContainText('M-58')
  await page.getByRole('tab', { name: /Планы/ }).click()
  await page.locator('.inbox-item', { hasText: 'M-61' }).click()
  await expect(page.locator('.split-detail h1')).toContainText('M-61')
  await page.goBack()
  await page.goBack()
  await expect(page.locator('.split-detail h1')).toContainText('M-58')
  await expect(page.getByRole('tab', { name: /Все/ })).toHaveAttribute('aria-selected', 'true')
})

test('Inbox forms do not carry answers from one task to another', async ({ page }) => {
  await page.goto('/inbox?task=M-58')
  await page.getByPlaceholder('Ваш ответ').first().fill('черновик для M-58')
  await page.locator('.inbox-item', { hasText: 'M-61' }).click()
  await page.locator('.inbox-item', { hasText: 'M-58' }).click()
  await expect(page.getByPlaceholder('Ваш ответ').first()).toHaveValue('')
})

test('STOP: a round must be chosen before taking it', async ({ page }) => {
  await page.goto('/tasks/PAY-142/decision')
  await expect(page.getByRole('button', { name: 'Выберите раунд выше' })).toBeDisabled()
  await page.getByRole('radio', { name: /Раунд 2/ }).click()
  await page.getByRole('button', { name: 'Взять раунд 2' }).click()
  await expect(page.getByText(/Взят раунд 2/).first()).toBeVisible()
})

test('creating a task opens it with refinement running', async ({ page }) => {
  await page.goto('/tasks/new?project=docs-portal')
  await page.getByLabel('Название').fill('Поиск по документации')
  await page.getByLabel('Что нужно сделать').fill('Полнотекстовый поиск по страницам документации с подсветкой.')
  await page.getByRole('button', { name: 'Создать задачу' }).click()
  await expect(page).toHaveURL(/\/tasks\/M-\d+$/)
  await expect(page.getByRole('heading', { level: 1 })).toContainText('Поиск по документации')
  await expect(page.getByText('Refinement').first()).toBeVisible()
})

test('new task form ignores an unknown project in the URL', async ({ page }) => {
  await page.goto('/tasks/new?project=nope')
  await expect(page.getByLabel('Проект')).not.toHaveValue('nope')
})

test('evals: starting a run disables the button', async ({ page }) => {
  await page.goto('/evals')
  await page.getByRole('button', { name: 'Запустить прогон' }).click()
  await expect(page.getByRole('button', { name: 'Прогон идёт…' })).toBeDisabled()
})
