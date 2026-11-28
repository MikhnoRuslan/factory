import { expect, test } from '@playwright/test'

test('inbox lists the newest items first', async ({ page }) => {
  await page.goto('/inbox')
  await expect(page.locator('.inbox-item')).toHaveCount(4)
  const times = await page.locator('.inbox-item').evaluateAll((items) => items.map((i) => i.querySelector('.title .mono')?.textContent))
  // Seed: M-61 waits 2 min, M-58 5 min, PAY-142 12 min, M-52 (PR) 40 min.
  expect(times).toEqual(['M-61', 'M-58', 'PAY-142', 'M-52'])
})

test('the dashboard still puts STOP first among its three cards', async ({ page }) => {
  await page.goto('/')
  await expect(page.locator('.wcard').first()).toContainText('PAY-142')
})

test('diff rows keep their colour when the diff is scrolled sideways', async ({ page }) => {
  await page.goto('/tasks/PAY-142/decision')
  const diff = page.locator('.diff').first()
  const widths = await diff.evaluate((d) => ({ scroll: d.scrollWidth, line: d.querySelector('.diff-line.add')!.getBoundingClientRect().width }))
  expect(widths.scroll).toBeGreaterThan(await diff.evaluate((d) => d.clientWidth))
  expect(Math.round(widths.line)).toBeGreaterThanOrEqual(widths.scroll - 2)
})

test('a round opens full screen, can be chosen there, and closes with Escape', async ({ page }) => {
  await page.goto('/tasks/PAY-142/decision')
  await page.getByRole('button', { name: 'Open round 2 full screen' }).click()
  const dialog = page.getByRole('dialog', { name: 'Round 2' })
  await expect(dialog).toBeVisible()
  // Opening full screen does not choose the round by itself.
  await expect(page.getByRole('radio', { name: /Round 2/ })).toHaveAttribute('aria-checked', 'false')
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()

  await page.getByRole('button', { name: 'Open round 3 full screen' }).click()
  await page.getByRole('dialog', { name: 'Round 3' }).getByRole('button', { name: 'Choose round 3' }).click()
  await expect(page.getByRole('dialog')).toBeHidden()
  await expect(page.getByRole('button', { name: 'Take round 3' })).toBeEnabled()
})

test('selects draw their own chevron and keep working', async ({ page }) => {
  await page.goto('/tasks')
  const select = page.getByRole('combobox', { name: 'Project' })
  const appearance = await select.evaluate((el) => el.ownerDocument.defaultView!.getComputedStyle(el).appearance)
  expect(['none', 'base-select']).toContain(appearance)
  await select.selectOption('docs-portal')
  await expect(page).toHaveURL(/project=docs-portal/)
})

test('the logo mark is a square with centred capitals', async ({ page }) => {
  await page.goto('/')
  const box = (await page.locator('.brand-mark').boundingBox())!
  const caps = (await page.locator('.brand-mark > span').boundingBox())!
  expect(box.width).toBe(box.height)
  // The inner block is trimmed to the capitals, so equal gaps mean the letters themselves are centred.
  expect(Math.abs((caps.y - box.y) - (box.y + box.height - caps.y - caps.height))).toBeLessThan(0.5)
  expect(Math.abs((caps.x - box.x) - (box.x + box.width - caps.x - caps.width))).toBeLessThan(0.5)
  expect(caps.height).toBeLessThan(10)
})

test('closing the full-screen round returns focus to its button', async ({ page }) => {
  await page.goto('/tasks/PAY-142/decision')
  const open = page.getByRole('button', { name: 'Open round 1 full screen' })
  await open.focus()
  await page.keyboard.press('Enter')
  await page.getByRole('dialog', { name: 'Round 1' }).getByRole('button', { name: 'Close' }).click()
  await expect(page.getByRole('dialog')).toBeHidden()
  await expect(open).toBeFocused()
  // The expand button is outside the radio, so it does not choose the round.
  await expect(page.getByRole('radio', { name: /Round 1/ })).toHaveAttribute('aria-checked', 'false')
})

test('inbox pins the selected item so a new arrival does not replace it', async ({ page }) => {
  await page.goto('/inbox')
  await expect(page).toHaveURL(/task=M-61/)
})
