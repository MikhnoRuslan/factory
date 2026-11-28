import { expect, test } from '@playwright/test'

test('dashboard shows STOP first and opens the decision screen', async ({ page }) => {
  await page.goto('/')
  await expect(page.getByText(/^Ждёт меня · \d+$/)).toBeVisible()
  const first = page.locator('.wcard').first()
  await expect(first).toHaveClass(/stop/)
  await expect(first).toContainText('PAY-142')
  await first.getByRole('button', { name: 'Разобрать' }).click()
  await expect(page).toHaveURL(/\/tasks\/PAY-142\/decision$/)
  await expect(page.getByRole('radiogroup', { name: 'Раунды' })).toBeVisible()
})

test('sidebar badge equals the number of Inbox items', async ({ page }) => {
  await page.goto('/inbox')
  const count = (await page.getByRole('tab', { name: /Все/ }).locator('.count').textContent())?.trim()
  await expect(page.locator('.badge-waiting')).toHaveText(count!)
})

test('search finds a task with the keyboard', async ({ page }) => {
  await page.goto('/')
  await page.keyboard.press('Control+k')
  const box = page.getByRole('combobox', { name: 'Поиск задачи' })
  await expect(box).toBeFocused()
  await box.fill('валют')
  await expect(box).toHaveAttribute('aria-expanded', 'true')
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(/\/tasks\/GH-298$/)
  await expect(page.getByRole('heading', { level: 1 })).toContainText('Кэширование справочника валют')
})

test('hotkeys navigate between pages', async ({ page }) => {
  await page.goto('/')
  await expect(page.getByText(/^Ждёт меня/)).toBeVisible()
  await page.keyboard.press('g')
  await page.keyboard.press('i')
  await expect(page).toHaveURL(/\/inbox$/)
  await page.keyboard.press('c')
  await expect(page).toHaveURL(/\/tasks\/new$/)
})

test('theme choice survives a reload', async ({ page }) => {
  await page.goto('/')
  const before = await page.locator('html').getAttribute('data-theme')
  await page.getByRole('button', { name: 'Сменить тему' }).click()
  await expect(page.locator('html')).not.toHaveAttribute('data-theme', before ?? '')
  const after = await page.locator('html').getAttribute('data-theme')
  await page.reload()
  await expect(page.locator('html')).toHaveAttribute('data-theme', after!)
})

test('unknown route shows not found', async ({ page }) => {
  await page.goto('/no-such-page')
  await expect(page.getByText(/не найден/i).first()).toBeVisible()
})
