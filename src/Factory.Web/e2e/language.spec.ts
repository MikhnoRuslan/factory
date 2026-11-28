import { expect, test } from '@playwright/test'

test('the interface is English by default and the language choice survives a reload', async ({ page }) => {
  await page.goto('/')
  await expect(page.locator('html')).toHaveAttribute('lang', 'en')
  await expect(page.getByRole('link', { name: 'Dashboard' })).toBeVisible()

  await page.getByRole('combobox', { name: 'Language' }).selectOption('ru')
  await expect(page.getByRole('link', { name: 'Дашборд' })).toBeVisible()
  await expect(page.getByText(/^Ждёт меня · \d+$/)).toBeVisible()
  await expect(page.locator('html')).toHaveAttribute('lang', 'ru')

  await page.reload()
  await expect(page.getByRole('link', { name: 'Дашборд' })).toBeVisible()
  await page.getByRole('combobox', { name: 'Язык' }).selectOption('en')
  await expect(page.getByRole('link', { name: 'Dashboard' })).toBeVisible()
})

test('API errors follow the current language', async ({ page }) => {
  await page.goto('/projects/new')
  const url = page.getByLabel('GitHub or Bitbucket repository URL')
  await url.fill('https://gitlab.com/acme/crm')
  await url.press('Enter')
  await expect(page.getByRole('alert')).toContainText('GitHub or Bitbucket repository URL')
  await page.getByRole('combobox', { name: 'Language' }).selectOption('ru')
  await expect(page.getByRole('alert')).toContainText('Нужна ссылка на репозиторий')
})
