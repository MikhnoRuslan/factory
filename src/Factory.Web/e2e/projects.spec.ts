import { expect, test } from '@playwright/test'

const repoField = (page: import('@playwright/test').Page) => page.getByLabel('GitHub or Bitbucket repository URL')

test('connecting a repository with .factory/ imports its profile', async ({ page }) => {
  await page.goto('/')
  await page.getByRole('link', { name: 'Connect project' }).first().click()
  await expect(page).toHaveURL(/\/projects\/new$/)
  await repoField(page).fill('https://github.com/acme/crm')
  await page.getByRole('button', { name: 'Check' }).click()
  await expect(page.getByText('factory.yaml')).toBeVisible()
  await expect(page.getByRole('radio', { name: /Import/ })).toBeChecked()
  await page.getByRole('radio', { name: 'Color #1e9bb8' }).locator('xpath=..').click() // the native radio is visually hidden; its swatch label is the control
  await expect(page.getByRole('radio', { name: 'Color #1e9bb8' })).toBeChecked()
  await page.getByRole('button', { name: 'Connect project' }).click()
  await expect(page).toHaveURL(/\/projects\/crm$/)
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('crm')
  await expect(page.getByRole('complementary', { name: 'Navigation' }).getByRole('link', { name: /crm/ })).toBeVisible()
})

test('a repository without .factory/ gets the default profile and opens settings', async ({ page }) => {
  await page.goto('/projects/new')
  await repoField(page).fill('https://github.com/acme/legacy-crm')
  await repoField(page).press('Enter')
  await expect(page.getByRole('radio', { name: /Import/ })).toBeDisabled()
  await expect(page.getByRole('radio', { name: /default profile/ })).toBeChecked()
  await page.getByRole('button', { name: 'Connect project' }).click()
  await expect(page).toHaveURL(/\/projects\/legacy-crm\/settings$/)
  await expect(page.getByText('Project legacy-crm connected')).toBeVisible()
})

test('errors: foreign host, unreachable and already connected repositories', async ({ page }) => {
  await page.goto('/projects/new')
  for (const [url, message] of [
    ['https://gitlab.com/acme/crm', /GitHub or Bitbucket/],
    ['https://github.com/acme/private-crm', /no access/],
    ['https://github.com/acme/orders-api', /already connected/],
  ] as const) {
    await repoField(page).fill(url)
    await page.getByRole('button', { name: 'Check' }).click()
    await expect(page.getByRole('alert')).toHaveText(message)
    await expect(page.getByRole('button', { name: 'Connect project' })).toHaveCount(0)
  }
})

test('an invalid project name blocks connecting', async ({ page }) => {
  await page.goto('/projects/new')
  await repoField(page).fill('https://github.com/acme/crm')
  await repoField(page).press('Enter')
  await page.getByLabel('Project name').fill('a')
  await expect(page.getByRole('button', { name: 'Connect project' })).toBeDisabled()
})
