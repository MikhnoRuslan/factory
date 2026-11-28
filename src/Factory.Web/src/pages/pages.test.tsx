import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'
import { renderAt } from '../test/render'

describe('Dashboard', () => {
  it('shows what waits for me, STOP first', async () => {
    renderAt('/')
    expect(await screen.findByText('Waiting for me · 4')).toBeInTheDocument()
    const cards = document.querySelectorAll('.wcard')
    expect(cards[0]).toHaveClass('stop')
    expect(within(cards[0] as HTMLElement).getByText(/PAY-142/)).toBeInTheDocument()
  })

  it('lists running and queued tasks', async () => {
    renderAt('/')
    expect(await screen.findByText('Pagination in the invoice list')).toBeInTheDocument()
    expect(screen.getByText('Remove the deprecated /v1/export endpoint')).toBeInTheDocument()
  })
})

describe('Inbox', () => {
  it('answers agent questions and the task moves on', async () => {
    const user = userEvent.setup()
    const { api } = renderAt('/inbox?task=M-58')
    const send = await screen.findByRole('button', { name: 'Send answers' })
    expect(send).toBeDisabled()
    const boxes = screen.getAllByPlaceholderText('Your answer')
    await user.type(boxes[0]!, 'ISO 8601')
    await user.type(boxes[1]!, 'Yes, a status filter is needed')
    await user.click(send)
    await waitFor(async () => {
      const t = await api.getTask('M-58')
      expect(t?.steps.find((s) => s.kind === 'refinement')?.state).toBe('done')
      // orders-api may have no free slot, so the task either plans right away or waits in the queue.
      expect(['running', 'queued']).toContain(t?.status)
      expect(t?.waiting).toBeUndefined()
    })
  })
})

describe('Decision (STOP)', () => {
  it('requires choosing a round before taking it', async () => {
    const user = userEvent.setup()
    const { api } = renderAt('/tasks/PAY-142/decision')
    expect(await screen.findByRole('button', { name: 'Choose a round above' })).toBeDisabled()
    await user.click(screen.getByRole('radio', { name: /Round 2/ }))
    await user.click(screen.getByRole('button', { name: 'Take round 2' }))
    await waitFor(async () => expect((await api.getTask('PAY-142'))?.status).toBe('running'))
  })
})

describe('Project settings', () => {
  it('fundamental steps cannot be switched off, optional ones can', async () => {
    renderAt('/projects/orders-api/settings')
    expect(await screen.findByRole('switch', { name: 'Enable step Implement' })).toBeDisabled()
    expect(screen.getByRole('switch', { name: 'Enable step Critic' })).toBeEnabled()
  })

  it('shows validation errors and blocks saving', async () => {
    const user = userEvent.setup()
    renderAt('/projects/orders-api/settings')
    const field = await screen.findByLabelText('New-line coverage, %')
    await user.clear(field)
    await user.type(field, '150')
    expect(await screen.findAllByText('must be between 0 and 100', { exact: false })).not.toHaveLength(0)
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
  })
})

describe('New task', () => {
  it('validates input and creates a task', async () => {
    const user = userEvent.setup()
    const { router } = renderAt('/tasks/new')
    await user.click(await screen.findByRole('button', { name: 'Create task' }))
    expect(screen.getByText('Title: at least 5 characters')).toBeInTheDocument()
    await user.type(screen.getByLabelText('Title'), 'Export reports to PDF')
    await user.type(screen.getByLabelText('What needs to be done'), 'Reports should be exported to PDF with the company logo')
    await user.click(screen.getByRole('button', { name: 'Create task' }))
    await waitFor(() => expect(router.state.location.pathname).toMatch(/^\/tasks\/M-\d+$/))
  })
})

describe('Language', () => {
  it('switches the interface to Russian and back without reloading', async () => {
    const user = userEvent.setup()
    renderAt('/')
    expect(await screen.findByText('Waiting for me · 4')).toBeInTheDocument()
    await user.selectOptions(screen.getByRole('combobox', { name: 'Language' }), 'ru')
    expect(await screen.findByText('Ждёт меня · 4')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Дашборд/ })).toBeInTheDocument()
    expect(document.documentElement.lang).toBe('ru')
    await user.selectOptions(screen.getByRole('combobox', { name: 'Язык' }), 'en')
    expect(await screen.findByText('Waiting for me · 4')).toBeInTheDocument()
  })
})
