import i18n from 'i18next'
import { initReactI18next } from 'react-i18next'
import { FactoryApiError } from '../api/errors'
import type { ProfileValidationError } from '../api/types'
import { en } from './locales/en'
import { ru } from './locales/ru'

/**
 * Supported interface languages. Adding one: create `locales/<code>/` typed with `Messages<...>`
 * against English (the compiler lists every missing key), register it below and in `resources`.
 */
export const LANGUAGES = [
  { code: 'en', label: 'English' },
  { code: 'ru', label: 'Русский' },
] as const

export type Language = (typeof LANGUAGES)[number]['code']

export const DEFAULT_LANGUAGE: Language = 'en'
const STORAGE_KEY = 'df.language'

const resources = { en: { translation: en }, ru: { translation: ru } } as const

function isLanguage(value: unknown): value is Language {
  return LANGUAGES.some((l) => l.code === value)
}

function storedLanguage(): Language {
  try {
    const value = localStorage.getItem(STORAGE_KEY)
    if (isLanguage(value)) return value
  } catch {
    // Storage may be blocked (private mode); the default language is fine then.
  }
  return DEFAULT_LANGUAGE
}

void i18n.use(initReactI18next).init({
  resources,
  lng: storedLanguage(),
  fallbackLng: DEFAULT_LANGUAGE,
  supportedLngs: LANGUAGES.map((l) => l.code),
  interpolation: { escapeValue: false }, // React escapes already
  initAsync: false, // resources are bundled, so the first render already has strings
})

const syncDocument = (lng: string) => { document.documentElement.lang = lng }
syncDocument(i18n.language)
i18n.on('languageChanged', (lng) => {
  syncDocument(lng)
  try { localStorage.setItem(STORAGE_KEY, lng) } catch { /* see storedLanguage */ }
})

export function setLanguage(language: Language) {
  void i18n.changeLanguage(language)
}

/** Locale for Intl formatting (dates, numbers) in the current language. */
export function currentLocale(): string {
  return i18n.language === 'ru' ? 'ru-RU' : 'en-US'
}

/** Text of an API failure in the current language. */
export function errorText(error: unknown): string {
  if (error instanceof FactoryApiError) return i18n.t(`errors.${error.code}`, error.params)
  return i18n.t('errors.unknown', { message: error instanceof Error ? error.message : String(error) })
}

/** Text of a profile validation error in the current language. */
export function validationText(error: ProfileValidationError): string {
  return i18n.t(`validation.${error.code}`, error.params ?? {})
}

export default i18n
