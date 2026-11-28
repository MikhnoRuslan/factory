import { createBrowserRouter, RouterProvider } from 'react-router-dom'
import { ApiProvider } from './api/ApiContext'
import type { FactoryApi } from './api/types'
import { ToastProvider } from './components/Toast'
import { routes } from './routes'

const router = createBrowserRouter(routes)

export function App({ api }: { api: FactoryApi }) {
  return (
    <ApiProvider api={api}>
      <ToastProvider>
        <RouterProvider router={router} />
      </ToastProvider>
    </ApiProvider>
  )
}
