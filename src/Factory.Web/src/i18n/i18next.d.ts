import 'i18next'
import type { en } from './locales/en'

// Typed keys: `t('nav.inbox')` compiles, a misspelt key does not. English is the source of truth.
declare module 'i18next' {
  interface CustomTypeOptions {
    defaultNS: 'translation'
    resources: { translation: typeof en }
  }
}
