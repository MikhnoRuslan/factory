import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './i18n'
import { App } from './App'
import { HttpFactoryApi } from './api/http/httpApi'
import { MockFactoryApi } from './api/mock/mockApi'
import './styles/base.css'
import './styles/components.css'

// The real Factory API (`npm run dev:api`, or a build with VITE_FACTORY_API=http) or the in-memory mock of the same
// contract (the default: `npm run dev`, tests and e2e).
const api = import.meta.env.VITE_FACTORY_API === 'http' ? new HttpFactoryApi() : new MockFactoryApi()

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App api={api} />
  </StrictMode>,
)
