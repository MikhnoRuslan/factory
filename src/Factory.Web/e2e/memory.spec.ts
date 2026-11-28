import { expect, test, type Page } from '@playwright/test'

const fact = (page: Page, id: string) => page.getByRole('article', { name: id, exact: true })
const tab = (page: Page, name: RegExp) => page.getByRole('tab', { name })

test('memory opens on conflicts; using the new fact retires the one it contradicts', async ({ page }) => {
  await page.goto('/projects/orders-api')
  await expect(page.getByRole('link', { name: /^Memory/ })).toContainText('3') // 1 conflict + 2 flags
  await page.getByRole('link', { name: /^Memory/ }).click()
  await expect(tab(page, /Conflicts/)).toHaveAttribute('aria-selected', 'true')

  const card = fact(page, 'MF-30')
  const block = card.getByRole('region', { name: 'Contradicts MF-27' })
  await expect(block).toContainText('Current · MF-27')
  await expect(block).toContainText('Cache entries live for 5 minutes by default.')
  await expect(block).toContainText('New · MF-30')
  await expect(card).toContainText('code · src/Currencies/CurrencyCacheOptions.cs:9')
  await block.getByRole('button', { name: 'Use the new one' }).click()
  await expect(page.getByText('MF-30 applied, MF-27 retired')).toBeVisible()
  await expect(tab(page, /Conflicts/)).toContainText('0')

  // In-app navigation: a reload would restart the in-memory mock.
  await tab(page, /Retired/).click()
  await expect(fact(page, 'MF-27')).toBeVisible()
  await tab(page, /Active/).click()
  await page.getByLabel('Search text, id, path').fill('MF-30')
  await expect(fact(page, 'MF-30')).toContainText('replaces MF-27')
})

test('both facts can stay when they are both true', async ({ page }) => {
  await page.goto('/projects/billing-service/memory')
  const block = fact(page, 'MB-6').getByRole('region', { name: 'Contradicts MB-3' })
  await expect(block).toContainText('cursor paging was rejected')
  await block.getByRole('button', { name: 'Both are true' }).click()
  await expect(page.getByText('MB-6 applied next to MB-3')).toBeVisible()
  await expect(tab(page, /Conflicts/)).toContainText('0')
})

test('a fact is added by hand with validation and evidence, edited, and shows up in the log', async ({ page }) => {
  await page.goto('/projects/docs-portal/memory')
  await page.getByRole('button', { name: '+ Fact' }).click()
  const form = page.getByRole('form', { name: 'New fact' })
  await form.getByRole('button', { name: 'Save' }).click()
  await expect(form.getByText('the fact text is required')).toBeVisible()
  await expect(form.getByText('an area is required')).toBeVisible()

  await form.getByLabel('Type').selectOption('pitfall')
  await form.getByLabel('Area').fill('Search')
  await form.getByLabel('Fact', { exact: true }).fill('The search index is rebuilt only by `npm run index`; editing docs does not update it.')
  await form.getByLabel('Paths (globs, comma-separated)').fill('docs/**, scripts/index.mjs')
  await form.getByLabel('Add a source (optional)').fill('docs/search.md')
  await form.getByRole('button', { name: 'Save' }).click()

  await expect(form).toBeHidden()
  await expect(tab(page, /Active/)).toHaveAttribute('aria-selected', 'true')
  const added = page.getByRole('article').filter({ hasText: 'search index is rebuilt' })
  await expect(added.locator('.fact-text code')).toHaveText('npm run index')
  await expect(added.getByText('docs/**', { exact: true })).toBeVisible()
  await expect(added).toContainText('human · added by hand')
  await expect(added).toContainText('doc · docs/search.md')

  await added.getByRole('button', { name: 'Edit' }).click()
  const edit = page.getByRole('form', { name: /^Edit MD-/ })
  await edit.getByLabel('Fact', { exact: true }).fill('The search index is rebuilt by `npm run index` and in CI.')
  await edit.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByRole('article').filter({ hasText: 'and in CI' })).toBeVisible()

  await tab(page, /Log/).click()
  await expect(page.getByRole('row').nth(1)).toContainText('edited')
  await expect(page.getByRole('row').nth(2)).toContainText('added by hand')
})

test('the log shows guesses that were dropped and evidence merged into a fact', async ({ page }) => {
  await page.goto('/projects/orders-api/memory?view=log')
  await expect(page.getByRole('row').filter({ hasText: 'Integration tests are likely faster with --no-build.' })).toContainText('dropped, no evidence')
  await expect(page.getByRole('row').filter({ hasText: 'evidence added from task' })).toContainText('MF-1')
})

test('flagged facts show why and can be confirmed', async ({ page }) => {
  await page.goto('/projects/orders-api/memory?view=stale')
  await expect(fact(page, 'MF-9')).toContainText('An agent in M-55 reported that the code says otherwise')
  await expect(fact(page, 'MF-28')).toContainText('The path scripts/gen-client.ps1 no longer exists')
  await fact(page, 'MF-28').getByRole('button', { name: 'Still true' }).click()
  await expect(fact(page, 'MF-28')).toBeHidden()
  await expect(tab(page, /Flagged/)).toContainText('1')
})

test('the task page shows what its steps were given, what it learned and which guesses it dropped', async ({ page }) => {
  await page.goto('/tasks/GH-298')
  const card = page.locator('.card').filter({ has: page.getByText('Given to steps') })
  await expect(card).toContainText('Given to steps · 6')
  await expect(card.getByRole('listitem').filter({ has: page.getByRole('link', { name: 'MF-1', exact: true }) })).toContainText('cited')
  await expect(card).toContainText('Learned by this task · 4')
  await expect(card.getByRole('listitem').filter({ has: page.getByRole('link', { name: 'MF-30', exact: true }) })).toContainText('Conflict')
  await expect(card).toContainText('Dropped as guesses · 1')
  await expect(card).toContainText('The build probably also needs Node for front-end assets.')
  await card.getByRole('link', { name: 'MF-30' }).click()
  await expect(page).toHaveURL(/\/projects\/orders-api\/memory\?view=conflict&q=MF-30/)
  await expect(fact(page, 'MF-30')).toBeVisible()
})

test('inbox lists projects whose memory waits for a human', async ({ page }) => {
  await page.goto('/inbox')
  const block = page.getByRole('region', { name: 'Memory to review' })
  await expect(block).toContainText('orders-api: 3 facts')
  await expect(block).toContainText('billing-service: 1 fact')
  await block.getByRole('link', { name: 'docs-portal: 1 fact' }).click()
  // docs-portal has no conflicts, only a lint flag, so the flagged tab opens.
  await expect(tab(page, /Flagged/)).toHaveAttribute('aria-selected', 'true')
  await expect(fact(page, 'MD-4')).toContainText('No step was given this fact for 190 days')
})

test('memory settings are part of the profile', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  await expect(page.getByText('Facts with evidence and no conflict apply on their own.')).toBeVisible()
  await page.getByLabel('Context budget, tokens').fill('100')
  await expect(page.getByRole('alert')).toContainText('memory.budgetTokens')
  await expect(page.getByRole('button', { name: 'Save' })).toBeDisabled()
  await page.getByLabel('Context budget, tokens').fill('4000')
  await page.getByLabel('Lint', { exact: true }).selectOption('weekly')
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('profile v2')).toBeVisible()
  await page.getByRole('link', { name: 'Open memory' }).click()
  await expect(page.getByText('budget 4000 tokens · lint weekly')).toBeVisible()
})

test('memory speaks the interface language', async ({ page }) => {
  await page.goto('/projects/orders-api/memory')
  await page.getByRole('combobox', { name: 'Language' }).selectOption('ru')
  await expect(tab(page, /Противоречия/)).toHaveAttribute('aria-selected', 'true')
  const block = fact(page, 'MF-30').getByRole('region', { name: 'Противоречит MF-27' })
  await expect(block.getByRole('button', { name: 'Оставить MF-27' })).toBeVisible()
  await expect(fact(page, 'MF-30')).toContainText('Основано на')
  await page.getByRole('combobox', { name: 'Язык' }).selectOption('en')
})
