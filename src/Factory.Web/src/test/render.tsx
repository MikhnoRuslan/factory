import { render } from '@testing-library/react'
import { createMemoryRouter, RouterProvider } from 'react-router-dom'
import { ApiProvider } from '../api/ApiContext'
import { MockFactoryApi } from '../api/mock/mockApi'
import { ToastProvider } from '../components/Toast'
import { routes } from '../routes'

/** Renders the whole app at a route with a deterministic mock (no background simulation, instant agents). */
export function renderAt(path: string, api = new MockFactoryApi({ live: false, agentDelayMs: 0 })) {
  const router = createMemoryRouter(routes, { initialEntries: [path] })
  const utils = render(
    <ApiProvider api={api}>
      <ToastProvider>
        <RouterProvider router={router} />
      </ToastProvider>
    </ApiProvider>,
  )
  return { ...utils, api, router }
}
