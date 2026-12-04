import { expect, test } from '@playwright/test'

const stage = (page: import('@playwright/test').Page, title: string) => page.getByRole('region', { name: title, exact: true })

test('steps are grouped by stage and groups collapse and expand', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  for (const title of ['Preparation', 'Production', 'Acceptance', 'Release']) await expect(stage(page, title)).toBeVisible()
  const head = stage(page, 'Preparation').getByRole('button', { name: /Preparation/ })
  await expect(head).toHaveAttribute('aria-expanded', 'true')
  // the switch input is visually hidden; its label is what is on screen
  await expect(page.getByRole('switch', { name: 'Enable step Refinement' }).locator('xpath=..')).toBeVisible()
  await head.click()
  await expect(head).toHaveAttribute('aria-expanded', 'false')
  await expect(page.getByRole('switch', { name: 'Enable step Refinement' }).locator('xpath=..')).toBeHidden()
  await page.reload() // the collapsed group is remembered in this browser
  await expect(stage(page, 'Preparation').getByRole('button', { name: /Preparation/ })).toHaveAttribute('aria-expanded', 'false')
})

test('a step is added to the chosen stage, shows up at once, and can be deleted', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  await page.getByRole('button', { name: '+ Add step' }).click()
  const form = page.getByRole('form', { name: 'New step' })
  await form.getByRole('button', { name: 'Add step' }).click()
  await expect(form.getByText('a name is required')).toBeVisible()

  await form.getByLabel('Name').fill('license-check')
  await form.getByLabel('Type').selectOption('command')
  await form.getByLabel('Stage').selectOption('acceptance')
  await expect(form.getByLabel('After step')).toHaveValue('acceptance')
  await form.getByLabel('Command (script in .factory/hooks/)').fill('hooks/license-check.sh')
  await form.getByRole('button', { name: 'Add step' }).click()

  await expect(form).toBeHidden()
  const acceptance = stage(page, 'Acceptance')
  await expect(acceptance.getByText('license-check', { exact: true })).toBeVisible()
  await expect(acceptance.getByRole('button', { name: /Acceptance/ })).toContainText('1 custom')
  await expect(page.getByRole('button', { name: 'Save' })).toBeEnabled()

  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('profile v2')).toBeVisible()

  await acceptance.getByRole('button', { name: 'Delete step license-check' }).click()
  await expect(acceptance.getByText('license-check', { exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('profile v3')).toBeVisible()
})

test('a custom step can be edited in place and moved to another stage', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const production = stage(page, 'Production')
  await production.getByRole('button', { name: 'Edit' }).click()
  await production.getByLabel('Stage').selectOption('preparation')
  await expect(stage(page, 'Preparation').getByText('api-contract-check', { exact: true })).toBeVisible()
  await expect(production.getByText('api-contract-check', { exact: true })).toHaveCount(0)
})

test('a custom agent step chooses project skills, and a command step takes none', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const production = stage(page, 'Production')
  await production.getByRole('button', { name: 'Edit' }).click()
  const skills = production.getByRole('group', { name: 'Choose skills for api-contract-check' })
  await skills.getByRole('checkbox', { name: 'coding-standard' }).check()
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('profile v2')).toBeVisible()
  // The saved binding comes back from the API: the row lists the skill, the editor keeps it ticked.
  await expect(production.getByLabel('Skills of api-contract-check', { exact: true })).toContainText('coding-standard')
  await expect(skills.getByRole('checkbox', { name: 'coding-standard' })).toBeChecked()

  await production.getByLabel('Type').selectOption('command')
  await expect(skills).toHaveCount(0)
})

test('acceptance shows the gates of the diagram: tests can be disabled, security is mandatory', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const acceptance = stage(page, 'Acceptance')
  const tests = acceptance.getByRole('group', { name: '1 · Tests' })
  const security = acceptance.getByRole('group', { name: '2 · Security' })
  for (const gate of ['Unit tests', 'Integration tests', 'Property tests', 'Mutation testing', 'New-line coverage', 'Linters and types']) {
    await expect(tests.getByRole('switch', { name: `Enable gate ${gate}` })).toBeEnabled()
  }
  for (const gate of ['SAST', 'Dependency scan (SCA)', 'Secrets', 'Security review', 'Project policies']) {
    await expect(security.getByRole('switch', { name: `Enable gate ${gate}` })).toBeDisabled()
  }
  await expect(acceptance.getByRole('group', { name: '3 · Verdict' })).toContainText('up to 3 times')

  // the mutation threshold sits on its gate and is disabled together with it
  const mutation = tests.getByLabel('Mutation score, % (changed lines)')
  await expect(mutation).toHaveValue('50')
  await tests.getByRole('switch', { name: 'Enable gate Mutation testing' }).locator('xpath=..').click()
  await expect(mutation).toBeDisabled()
  await expect(acceptance.getByRole('button', { name: /Acceptance/ })).toContainText('gates on: 10 of 12') // property is off by default
  await expect(security.getByLabel('Model: Security review')).toHaveValue('gpt-6.2-sol')
})

test('security gates explain themselves and show their last check (T-039)', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const security = stage(page, 'Acceptance').getByRole('group', { name: '2 · Security' })
  const sast = security.getByRole('group', { name: 'SAST', exact: true })
  await expect(sast).toContainText('Semgrep: vulnerable code patterns')
  await expect(sast).toContainText('High-severity findings on lines the task added')
  await expect(sast.locator('.gate-check.ok')).toContainText('semgrep/semgrep is pulled')
  await expect(security.getByRole('group', { name: 'Dependency scan (SCA)' }).locator('.gate-check.warning')).toBeVisible()
  await expect(security.getByRole('group', { name: 'Security review' })).toContainText('not part of the readiness check')
})

test('forbidden paths are edited in the policies gate; none at all is warned about', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  const policies = stage(page, 'Acceptance').getByRole('group', { name: 'Project policies' })
  const save = page.getByRole('button', { name: 'Save' })
  const warning = policies.getByText(/No forbidden paths: the policies gate guards no path/)
  await expect(warning).toBeVisible()
  await expect(policies).toContainText('No forbidden paths in the profile')

  await policies.getByRole('button', { name: 'Add path' }).click()
  const first = policies.getByLabel('Forbidden path 1')
  await expect(first).toBeFocused()
  await expect(policies.getByText('enter a path or remove the line')).toBeVisible()
  await expect(save).toBeDisabled()
  await first.fill('infra/prod/**')
  await policies.getByRole('button', { name: 'Add path' }).click()
  await policies.getByLabel('Forbidden path 2').fill('infra/prod/**')
  await expect(policies.getByText('“infra/prod/**” is already in the list')).toBeVisible()
  await policies.getByRole('button', { name: 'Remove forbidden path 2' }).click()
  await expect(policies.getByRole('button', { name: 'Add path' })).toBeFocused()
  await expect(warning).toHaveCount(0)
  await expect(policies).toContainText('1 forbidden path')

  await save.click()
  await expect(page.getByText('Profile saved')).toBeVisible()
  await expect(policies.getByLabel('Forbidden path 1')).toHaveValue('infra/prod/**')
})

test('release holds the merge policy and reviewers', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  const release = stage(page, 'Release')
  await expect(release.getByText('Outcome: merged, or the PR waits for human review')).toBeVisible()
  await release.getByText('Auto-merge', { exact: true }).click()
  await expect(release.getByRole('radio', { name: 'Auto-merge' })).toBeChecked()
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('Profile saved')).toBeVisible()
})

test('hovering a step explains what it does; custom steps use their description or a default', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  // anywhere on the row, here on its empty middle part, not only on the step name
  const planning = page.locator('.step-row', { hasText: 'Planning' })
  await planning.hover({ position: { x: 300, y: 12 } })
  await expect(page.getByRole('tooltip', { name: /Claude drafts the implementation plan/ })).toBeVisible()

  await page.getByRole('button', { name: '+ Add step' }).click()
  const form = page.getByRole('form', { name: 'New step' })
  await form.getByLabel('Name').fill('changelog')
  await form.getByLabel('Type').selectOption('command')
  await form.getByLabel('Command (script in .factory/hooks/)').fill('hooks/changelog.sh')
  await form.getByRole('button', { name: 'Add step' }).click()
  await page.locator('.step-row', { hasText: 'changelog' }).hover({ position: { x: 300, y: 12 } })
  await expect(page.getByRole('tooltip', { name: 'Custom project step: runs a project script.' })).toBeVisible()

  await page.getByRole('button', { name: '+ Add step' }).click()
  await form.getByLabel('Name').fill('docs-sync')
  await form.getByLabel('Description (optional)').fill('Regenerates the API reference')
  await form.getByLabel('Prompt (file in .factory/prompts/)').fill('prompts/docs.md')
  await form.getByRole('button', { name: 'Add step' }).click()
  await page.locator('.step-row', { hasText: 'docs-sync' }).hover({ position: { x: 300, y: 12 } })
  await expect(page.getByRole('tooltip', { name: 'Regenerates the API reference' })).toBeVisible()
})

test('row tooltips open with the keyboard and close with Escape', async ({ page }) => {
  // On the task page every step row is focusable: focusing the row shows what the step does.
  await page.goto('/tasks/GH-298')
  const row = page.locator('.tl-item', { hasText: 'Refinement' })
  await row.focus()
  const tip = page.getByRole('tooltip', { name: /Reads the task and the code/ })
  await expect(tip).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(tip).toBeHidden()
})

test('Publish PR is optional; when off, the release settings are disabled', async ({ page }) => {
  await page.goto('/projects/docs-portal/settings')
  const release = stage(page, 'Release')
  const publish = release.getByRole('switch', { name: 'Enable step Publish PR' })
  await expect(publish).toBeEnabled()
  await publish.locator('xpath=..').click()
  await expect(release.getByText(/Publish PR is off/)).toBeVisible()
  await expect(release.getByLabel('PR reviewers (comma-separated)')).toBeDisabled()
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('Profile saved')).toBeVisible()
})

test('the row tooltip follows the cursor and flips at the bottom edge', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const row = page.locator('.step-row', { hasText: 'Write tests' })
  const box = (await row.boundingBox())!
  const at = { x: box.x + 300, y: box.y + box.height / 2 }
  await page.mouse.move(at.x - 20, at.y)
  await page.mouse.move(at.x, at.y, { steps: 3 })
  const bubble = page.getByRole('tooltip', { name: 'Writes tests for the changed code.' })
  await expect(bubble).toBeVisible()
  const b = (await bubble.boundingBox())!
  expect(Math.abs(b.x - at.x)).toBeLessThan(8) // starts at the cursor
  expect(b.y - at.y).toBeGreaterThan(0) // just below it
  expect(b.y - at.y).toBeLessThan(30)

  // near the bottom of the screen it opens above the cursor
  await page.setViewportSize({ width: 1440, height: Math.round(at.y + 60) })
  await page.mouse.move(at.x + 10, at.y, { steps: 2 })
  const up = page.getByRole('tooltip', { name: 'Writes tests for the changed code.' })
  await expect(up).toBeVisible()
  await expect.poll(async () => (await up.boundingBox())!.y + (await up.boundingBox())!.height).toBeLessThan(at.y)
})

test('hovering a control in the row (dropdown, switch, button) shows no tooltip', async ({ page }) => {
  await page.goto('/projects/orders-api/settings')
  const row = page.locator('.step-row', { hasText: 'Write tests' })
  const tip = page.getByRole('tooltip', { name: 'Writes tests for the changed code.' })
  await row.getByRole('combobox', { name: 'Model: Write tests' }).hover()
  await page.waitForTimeout(500)
  await expect(tip).toBeHidden()
  await row.getByRole('switch', { name: 'Enable step Write tests' }).locator('xpath=..').hover()
  await page.waitForTimeout(500)
  await expect(tip).toBeHidden()
  const box = (await row.boundingBox())!
  await page.mouse.move(box.x + 300, box.y + box.height / 2, { steps: 3 }) // empty part of the row
  await expect(tip).toBeVisible()
  await page.locator('.custom-row').getByRole('button', { name: 'Edit' }).hover()
  await page.waitForTimeout(500)
  await expect(page.getByRole('tooltip', { name: /Custom project step/ })).toBeHidden()
})
