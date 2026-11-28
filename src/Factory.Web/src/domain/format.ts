import i18n, { currentLocale } from '../i18n'

export function formatTokens(n: number): string {
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(n >= 10_000_000 ? 0 : 1)}M`
  if (n >= 1000) return `${(n / 1000).toFixed(n >= 100_000 ? 0 : 1)}k`
  return String(n)
}

export function formatDuration(ms: number): string {
  const total = Math.max(0, Math.floor(ms / 1000))
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = total % 60
  if (h > 0) return i18n.t('format.duration', { h, m })
  return `${m}:${String(s).padStart(2, '0')}`
}

export function formatAgo(at: number, now = Date.now()): string {
  const min = Math.floor((now - at) / 60_000)
  if (min < 1) return i18n.t('format.justNow')
  if (min < 60) return i18n.t('format.minutes', { count: min })
  const h = Math.floor(min / 60)
  if (h < 24) return i18n.t('format.hours', { count: h })
  return i18n.t('format.days', { count: Math.floor(h / 24) })
}

/** "5 min ago"; "just now" stays as is. */
export function formatAgoPhrase(at: number, now = Date.now()): string {
  const time = formatAgo(at, now)
  return now - at < 60_000 ? time : i18n.t('format.ago', { time })
}

export function formatTime(at: number): string {
  return new Date(at).toLocaleTimeString(currentLocale(), { hour: '2-digit', minute: '2-digit', second: '2-digit' })
}

export function formatPercent(v: number, digits = 0): string {
  return `${(v * 100).toFixed(digits)}%`
}
