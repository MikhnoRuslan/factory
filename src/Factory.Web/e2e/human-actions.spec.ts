import { expect, test } from '@playwright/test'

test('answering agent questions in Inbox moves the task on', async ({ page }) => {
  await page.goto('/inbox?task=M-58')
  const send = page.getByRole('button', { name: 'Send answers' })
  await expect(send).toBeDisabled()
  const answers = page.getByPlaceholder('Your answer')
  await answers.nth(0).fill('ISO 8601')
  await answers.nth(1).fill('Yes, a status filter is needed')
  await send.click()
  await expect(page.locator('.inbox-item', { hasText: 'M-58' })).toHaveCount(0)
})

test('Inbox Back restores both the filter and the selected task', async ({ page }) => {
  await page.goto('/inbox?task=M-58')
  await expect(page.locator('.split-detail h1')).toContainText('M-58')
  await page.getByRole('tab', { name: /Plans/ }).click()
  await page.locator('.inbox-item', { hasText: 'M-61' }).click()
  await expect(page.locator('.split-detail h1')).toContainText('M-61')
  await page.goBack()
  await page.goBack()
  await expect(page.locator('.split-detail h1')).toContainText('M-58')
  await expect(page.getByRole('tab', { name: /^All/ })).toHaveAttribute('aria-selected', 'true')
})

test('Inbox forms do not carry answers from one task to another', async ({ page }) => {
  await page.goto('/inbox?task=M-58')
  await page.getByPlaceholder('Your answer').first().fill('draft for M-58')
  await page.locator('.inbox-item', { hasText: 'M-61' }).click()
  await page.locator('.inbox-item', { hasText: 'M-58' }).click()
  await expect(page.getByPlaceholder('Your answer').first()).toHaveValue('')
})

test('STOP: a round must be chosen before taking it', async ({ page }) => {
  await page.goto('/tasks/PAY-142/decision')
  await expect(page.getByRole('button', { name: 'Choose a round above' })).toBeDisabled()
  await page.getByRole('radio', { name: /Round 2/ }).click()
  await page.getByRole('button', { name: 'Take round 2' }).click()
  await expect(page.getByText(/Took round 2/).first()).toBeVisible()
})

test('creating a task opens it with refinement running', async ({ page }) => {
  await page.goto('/tasks/new?project=docs-portal')
  await page.getByLabel('Title').fill('Documentation search')
  await page.getByLabel('What needs to be done').fill('Full-text search across documentation pages with highlighting.')
  await page.getByRole('button', { name: 'Create task' }).click()
  await expect(page).toHaveURL(/\/tasks\/M-\d+$/)
  await expect(page.getByRole('heading', { level: 1 })).toContainText('Documentation search')
  await expect(page.getByText('Refinement').first()).toBeVisible()
})

test('new task names its branch: an invalid or taken name is refused, a valid one shows on the task page', async ({ page }) => {
  await page.goto('/tasks/new?project=docs-portal')
  await page.getByLabel('Title').fill('Documentation search')
  await page.getByLabel('What needs to be done').fill('Full-text search across documentation pages with highlighting.')
  const branch = page.getByLabel('Branch (optional)')
  await branch.fill('feature/a..b')
  await page.getByRole('button', { name: 'Create task' }).click()
  await expect(page.getByText('“feature/a..b” is not a valid branch name')).toBeVisible()

  await branch.fill('feature/docs-search')
  await page.getByRole('button', { name: 'Create task' }).click()
  await expect(page).toHaveURL(/\/tasks\/M-\d+$/)
  await expect(page.getByText('feature/docs-search', { exact: true })).toBeVisible()

  // The mock is in memory: a second task with the same branch is made inside the app, not after a reload.
  await page.getByRole('button', { name: /\+ New task/ }).click()
  await page.getByLabel('Project', { exact: true }).selectOption('docs-portal')
  await page.getByLabel('Title').fill('Documentation search again')
  await page.getByLabel('What needs to be done').fill('Full-text search across documentation pages with highlighting.')
  await page.getByLabel('Branch (optional)').fill('feature/docs-search')
  await page.getByRole('button', { name: 'Create task' }).click()
  await expect(page.getByText('Branch “feature/docs-search” already belongs to an unfinished task of this project')).toBeVisible()
})

test('new task form ignores an unknown project in the URL', async ({ page }) => {
  await page.goto('/tasks/new?project=nope')
  await expect(page.getByLabel('Project', { exact: true })).not.toHaveValue('nope')
})

test('evals: starting a run disables the button', async ({ page }) => {
  await page.goto('/evals')
  await page.getByRole('button', { name: 'Start run' }).click()
  await expect(page.getByRole('button', { name: 'Run in progress…' })).toBeDisabled()
})
