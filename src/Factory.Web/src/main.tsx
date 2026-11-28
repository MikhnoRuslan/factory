import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './i18n'
import { App } from './App'
import { MockFactoryApi } from './api/mock/mockApi'
import './styles/base.css'
import './styles/components.css'

// Until the real Factory API exists (T-021), the UI runs on the in-memory mock of the same contract.
const api = new MockFactoryApi()

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App api={api} />
  </StrictMode>,
)
