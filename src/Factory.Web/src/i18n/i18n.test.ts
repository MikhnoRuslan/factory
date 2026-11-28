import { describe, expect, it } from 'vitest'
import { FactoryApiError } from '../api/errors'
import { formatAgo, formatAgoPhrase, formatDuration } from '../domain/format'
import i18n, { errorText, validationText } from '.'
import { en } from './locales/en'
import { ru } from './locales/ru'

/** Flattens nested messages into dotted keys. */
function keys(obj: object, prefix = ''): string[] {
  return Object.entries(obj).flatMap(([k, v]) => (typeof v === 'string' ? [`${prefix}${k}`] : keys(v as object, `${prefix}${k}.`)))
}
const value = (obj: object, key: string) => key.split('.').reduce<unknown>((o, k) => (o as Record<string, unknown>)?.[k], obj)
// Plural suffixes differ per language, so compare base keys.
const base = (k: string) => k.replace(/_(zero|one|two|few|many|other)$/, '')

describe('dictionaries', () => {
  it('Russian has every English key and no empty strings', () => {
    const ruKeys = new Set(keys(ru).map(base))
    expect(keys(en).map(base).filter((k) => !ruKeys.has(k))).toEqual([])
    expect(keys(ru).filter((k) => !String(value(ru, k)).trim())).toEqual([])
  })

  it('English has no Cyrillic text left', () => {
    expect(keys(en).filter((k) => /[А-Яа-яЁё]/.test(String(value(en, k))))).toEqual([])
  })

  it('Russian has every plural form its plural rules need', () => {
    const categories = new Intl.PluralRules('ru').resolvedOptions().pluralCategories
    const plurals = [...new Set(keys(en).filter((k) => /_(one|other)$/.test(k)).map(base))]
    const missing = plurals.flatMap((k) => categories.map((c) => `${k}_${c}`)).filter((k) => typeof value(ru, k) !== 'string')
    expect(missing).toEqual([])
  })

  it('every Russian variant keeps the placeholders of English', () => {
    const vars = (s: unknown) => [...String(s).matchAll(/\{\{(\w+)\}\}/g)].map((m) => m[1]).sort().join(',')
    const enVars = new Map(keys(en).map((k) => [base(k), vars(value(en, k))]))
    const mismatched = keys(ru).filter((k) => enVars.has(base(k)) && enVars.get(base(k)) !== vars(value(ru, k)))
    expect(mismatched).toEqual([])
  })

  it('interpolation placeholders match between languages', () => {
    const vars = (s: unknown) => [...String(s).matchAll(/\{\{(\w+)\}\}/g)].map((m) => m[1]).sort().join(',')
    const mismatched = keys(en).filter((k) => {
      const ruValue = value(ru, k) ?? value(ru, `${base(k)}_other`)
      return ruValue !== undefined && vars(value(en, k)) !== vars(ruValue)
    })
    expect(mismatched).toEqual([])
  })
})

describe('language switch', () => {
  it('formats time in the current language with plural rules', async () => {
    const now = Date.now()
    expect(formatAgoPhrase(now - 5 * 60_000, now)).toBe('5 min ago')
    expect(formatDuration(2 * 3600_000 + 5 * 60_000)).toBe('2h 5m')
    await i18n.changeLanguage('ru')
    expect(formatAgoPhrase(now - 5 * 60_000, now)).toBe('5 мин назад')
    expect(formatAgo(now - 3 * 24 * 3600_000, now)).toBe('3 дн')
    expect(document.documentElement.lang).toBe('ru')
  })

  it('renders API and validation errors from codes', async () => {
    expect(errorText(new FactoryApiError('project_exists', { name: 'crm' }))).toBe('Project crm already exists')
    expect(validationText({ path: 'thresholds.mutation', code: 'range', params: { min: 0, max: 100 } })).toBe('must be between 0 and 100')
    await i18n.changeLanguage('ru')
    expect(errorText(new FactoryApiError('project_exists', { name: 'crm' }))).toBe('Проект crm уже есть')
    expect(errorText(new Error('boom'))).toBe('Что-то пошло не так: boom')
  })
})
