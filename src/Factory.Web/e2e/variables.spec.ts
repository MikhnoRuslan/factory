import { expect, test } from '@playwright/test'

test('project variables are saved, a secret is never shown again and a reserved name is refused', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  await page.getByRole('tab', { name: 'Environment variables' }).click()
  await expect(page).toHaveURL(/tab=variables/)

  await page.getByRole('button', { name: '+ Add variable' }).click()
  await page.getByLabel('Name').fill('ConnectionStrings__Default')
  await page.getByLabel('Value of ConnectionStrings__Default').fill('Host=db;Password=hunter22')
  await page.getByLabel('ConnectionStrings__Default is a secret').check()
  // A secret is kept from agents until it is ticked for them on purpose.
  await expect(page.getByLabel('Agents get ConnectionStrings__Default')).not.toBeChecked()
  await page.getByRole('button', { name: 'Save' }).click()

  await expect(page.locator('.toast.success')).toHaveText(/Variables saved/)
  const value = page.getByLabel('Value of ConnectionStrings__Default')
  await expect(value).toHaveValue('')
  await expect(value).toHaveAttribute('placeholder', 'saved; empty keeps it')

  await page.getByRole('button', { name: '+ Add variable' }).click()
  await page.getByLabel('Name').nth(1).fill('PATH')
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByRole('alert')).toHaveText('PATH is set by the factory itself')
})
