import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it } from 'vitest'
import { renderAt } from '../test/render'

describe('Dashboard', () => {
  it('shows what waits for me, STOP first', async () => {
    renderAt('/')
    expect(await screen.findByText('Ждёт меня · 4')).toBeInTheDocument()
    const cards = document.querySelectorAll('.wcard')
    expect(cards[0]).toHaveClass('stop')
    expect(within(cards[0] as HTMLElement).getByText(/PAY-142/)).toBeInTheDocument()
  })

  it('lists running and queued tasks', async () => {
    renderAt('/')
    expect(await screen.findByText('Пагинация в списке счетов')).toBeInTheDocument()
    expect(screen.getByText('Удалить устаревший эндпоинт /v1/export')).toBeInTheDocument()
  })
})

describe('Inbox', () => {
  it('answers agent questions and the task moves on', async () => {
    const user = userEvent.setup()
    const { api } = renderAt('/inbox?task=M-58')
    const send = await screen.findByRole('button', { name: 'Отправить ответы' })
    expect(send).toBeDisabled()
    const boxes = screen.getAllByPlaceholderText('Ваш ответ')
    await user.type(boxes[0]!, 'ISO 8601')
    await user.type(boxes[1]!, 'Да, фильтр нужен')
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
    expect(await screen.findByRole('button', { name: 'Выберите раунд выше' })).toBeDisabled()
    await user.click(screen.getByRole('radio', { name: /Раунд 2/ }))
    await user.click(screen.getByRole('button', { name: 'Взять раунд 2' }))
    await waitFor(async () => expect((await api.getTask('PAY-142'))?.status).toBe('running'))
  })
})

describe('Project settings', () => {
  it('fundamental steps cannot be switched off, optional ones can', async () => {
    renderAt('/projects/orders-api/settings')
    expect(await screen.findByRole('switch', { name: 'Включить шаг Implement' })).toBeDisabled()
    expect(screen.getByRole('switch', { name: 'Включить шаг Critic' })).toBeEnabled()
  })

  it('shows validation errors and blocks saving', async () => {
    const user = userEvent.setup()
    renderAt('/projects/orders-api/settings')
    const field = await screen.findByLabelText('Покрытие новых строк, %')
    await user.clear(field)
    await user.type(field, '150')
    expect(await screen.findAllByText('должно быть от 0 до 100')).not.toHaveLength(0)
    expect(screen.getByRole('button', { name: 'Сохранить' })).toBeDisabled()
  })
})

describe('New task', () => {
  it('validates input and creates a task', async () => {
    const user = userEvent.setup()
    const { router } = renderAt('/tasks/new')
    await user.click(await screen.findByRole('button', { name: 'Создать задачу' }))
    expect(screen.getByText('Название — минимум 5 символов')).toBeInTheDocument()
    await user.type(screen.getByLabelText('Название'), 'Экспорт отчётов в PDF')
    await user.type(screen.getByLabelText('Что нужно сделать'), 'Нужна выгрузка отчётов в PDF с логотипом')
    await user.click(screen.getByRole('button', { name: 'Создать задачу' }))
    await waitFor(() => expect(router.state.location.pathname).toMatch(/^\/tasks\/M-\d+$/))
  })
})
