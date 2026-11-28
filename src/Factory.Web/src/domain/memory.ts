import { createElement, Fragment, type ReactNode } from 'react'
import type { Evidence, MemoryFact, MemoryFactStatus, MemoryFactType, MemoryEvent, MemorySource, StaleReason } from '../api/types'
import i18n from '../i18n'

export const FACT_TYPES: MemoryFactType[] = ['convention', 'command', 'pitfall', 'flaky_test', 'decision', 'overview']
export const FACT_STATUSES: MemoryFactStatus[] = ['conflict', 'active', 'stale', 'retired']
export const FACT_MAX = 600

/** Facts that wait for a human: conflicts and lint flags. Grounded facts without a conflict never do. */
export function needsReview(fact: MemoryFact) {
  return fact.status === 'conflict' || fact.status === 'stale'
}

export function factTypeLabel(type: MemoryFactType): string {
  return i18n.t(`memory.types.${type}`)
}

export function sourceText(source: MemorySource): string {
  switch (source.kind) {
    case 'agent': return i18n.t('memory.source.agent', { step: source.step === 'custom' ? i18n.t('memory.customStep') : i18n.t(`stepName.${source.step}`), task: source.taskId })
    case 'pr_review': return i18n.t('memory.source.pr_review', { author: source.author, task: source.taskId })
    case 'human_answer':
    case 'human_decision':
    case 'acceptance': return i18n.t(`memory.source.${source.kind}`, { task: source.taskId })
    case 'manual':
    case 'repo': return i18n.t(`memory.source.${source.kind}`)
  }
}

export function sourceTask(source: MemorySource): string | undefined {
  return 'taskId' in source ? source.taskId : undefined
}

export function staleText(reason: StaleReason): string {
  switch (reason.code) {
    case 'path_deleted': return i18n.t('memory.stale.path_deleted', { path: reason.path })
    case 'files_changed': return i18n.t('memory.stale.files_changed', { count: reason.count })
    case 'contradiction': return i18n.t('memory.stale.contradiction', { task: reason.taskId, note: reason.note })
    case 'conflicts_with':
    case 'duplicate_of': return i18n.t(`memory.stale.${reason.code}`, { fact: reason.factId })
    case 'unused': return i18n.t('memory.stale.unused', { days: reason.days })
  }
}

export function eventText(e: MemoryEvent): string {
  if (e.kind === 'lint') return i18n.t('memory.log.events.lint', { checked: e.counts?.checked ?? 0, flagged: e.counts?.flagged ?? 0 })
  if (e.kind === 'resolved' && e.resolution) return `${i18n.t('memory.log.events.resolved')}: ${i18n.t(`memory.log.resolution.${e.resolution}`)}`
  return i18n.t(`memory.log.events.${e.kind}`)
}

/** Evidence as one line: its kind and reference, e.g. “code · src/x.cs:12”. */
export function evidenceText(e: Evidence): string {
  return `${i18n.t(`memory.evidence.kinds.${e.kind}`)} · ${e.ref}`
}

/** Free text from the fact form into evidence: an URL or ticket key is a ticket, a path is a doc. */
export function parseEvidence(value: string): Evidence[] {
  const ref = value.trim()
  if (!ref) return []
  return [{ kind: /^https?:\/\/|^[A-Z][A-Z0-9]+-\d+$/.test(ref) ? 'ticket' : 'doc', ref }]
}

/** Link to a fact on the memory page: its status tab, filtered by its id. */
export function factLink(projectId: string, fact: Pick<MemoryFact, 'id' | 'status'>): string {
  return `/projects/${projectId}/memory?view=${fact.status}&q=${encodeURIComponent(fact.id)}`
}

/** Comma-separated globs from the form into a clean list. */
export function parseScope(value: string): string[] {
  return value.split(',').map((s) => s.trim()).filter(Boolean)
}

/** Case-insensitive match on id, text, area and paths. */
export function factMatches(fact: MemoryFact, query: string): boolean {
  if (!query) return true
  const q = query.toLowerCase()
  return [fact.id, fact.text, fact.area, ...fact.scope].some((s) => s.toLowerCase().includes(q))
}

/** Fact text with `inline code` rendered as <code>; everything else stays plain text (no HTML from data). */
export function factText(text: string): ReactNode {
  const parts = text.split(/(`[^`]+`)/g)
  return createElement(Fragment, null, ...parts.map((p, i) =>
    p.startsWith('`') && p.endsWith('`') && p.length > 1 ? createElement('code', { key: i }, p.slice(1, -1)) : p))
}
