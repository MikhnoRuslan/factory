import type { RiskLevel, RiskReason, TaskRisk } from '../api/types'

const ORDER: Record<RiskLevel, number> = { low: 0, medium: 1, high: 2 }
const SIZES = ['trivial', 'lite', 'full'] as const

/** The higher of two levels. */
export function maxRisk(a: RiskLevel, b: RiskLevel): RiskLevel {
  return ORDER[a] >= ORDER[b] ? a : b
}

/**
 * The task's risk after a new assessment, as the factory keeps it (T-041): the highest level and size so far, the
 * latest counts, every reason seen once.
 */
export function combineRisk(earlier: TaskRisk | undefined, latest: TaskRisk): TaskRisk {
  if (!earlier) return latest
  const reasons: RiskReason[] = []
  for (const r of [...earlier.reasons, ...latest.reasons]) {
    const same = reasons.find((x) => x.code === r.code && (x.path ?? null) === (r.path ?? null) && (x.rule ?? null) === (r.rule ?? null))
    if (!same) reasons.push(r)
    else same.level = maxRisk(same.level, r.level)
  }
  reasons.sort((a, b) => ORDER[b.level] - ORDER[a.level] || a.code.localeCompare(b.code))
  return {
    level: maxRisk(earlier.level, latest.level),
    size: SIZES[Math.max(SIZES.indexOf(earlier.size), SIZES.indexOf(latest.size))]!,
    lines: latest.lines,
    files: latest.files,
    reasons,
  }
}

/** The factory merges on its own only below high risk (T-041): a high-risk pull request waits for a person. */
export function mergesItself(mergePolicy: 'pr_only' | 'auto_merge', risk: TaskRisk | undefined): boolean {
  return mergePolicy === 'auto_merge' && risk?.level !== 'high'
}
