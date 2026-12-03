import { expect, test } from '@playwright/test'

test('a skill exported from one project is imported into another and bound to a step', async ({ page }) => {
  // orders-api keeps its coding-standard skill (SKILL.md, a reference, a script) in the factory.
  await page.goto('/projects/orders-api/settings')
  await page.getByRole('tab', { name: 'Skills and files' }).click()
  await expect(page).toHaveURL(/tab=files/)
  const download = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Download zip' }).click()
  const zip = await (await download).path()

  // Client-side navigation only: a reload would reset the in-memory mock.
  await page.getByRole('link', { name: /docs-portal/ }).click()
  await page.getByRole('link', { name: 'Settings', exact: true }).click()
  await page.getByRole('tab', { name: 'Skills and files' }).click()
  await page.getByLabel('Import zip').setInputFiles(zip)
  await expect(page.getByText('Import preview')).toBeVisible()
  await expect(page.getByText('.factory/skills/coding-standard/scripts/check-style.sh').first()).toBeVisible()
  await page.getByRole('button', { name: 'Apply import' }).click()
  await expect(page.getByText('Files imported as version 1')).toBeVisible()

  const steps = page.getByRole('group', { name: 'Steps: coding-standard' })
  await steps.getByLabel('Critic').check()
  await expect(page.getByText('Steps of coding-standard saved', { exact: false })).toBeVisible()
  await expect(steps.getByLabel('Critic')).toBeChecked()
})

test('the source switch says where steps read their files from', async ({ page }) => {
  await page.goto('/projects/orders-api/settings?tab=files')
  await expect(page.getByRole('radio', { name: 'Factory' })).toHaveAttribute('aria-checked', 'true')
  await page.getByRole('radio', { name: 'Repository' }).click()
  await expect(page.getByText('Files now come from: Repository')).toBeVisible()
  await expect(page.getByRole('radio', { name: 'Repository' })).toHaveAttribute('aria-checked', 'true')
})
