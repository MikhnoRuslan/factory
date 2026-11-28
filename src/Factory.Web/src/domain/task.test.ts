import { describe, expect, it } from 'vitest'
import type { Task } from '../api/types'
import { inboxItems, pipelineSegments, waitingLink } from './task'

const base: Task = {
  id: 'T-1', title: 't', description: '', projectId: 'p', source: 'github', status: 'running',
  createdAt: 0, updatedAt: 0, criticRound: 1, fixCount: 0,
  steps: [
    { id: 'a', kind: 'refinement', name: 'Refinement', executor: 'claude', state: 'done', tokens: 1 },
    { id: 'b', kind: 'planning', name: 'Planning', executor: 'claude', state: 'done', tokens: 1 },
    { id: 'c', kind: 'implement', name: 'Implement', executor: 'claude', state: 'running', tokens: 1 },
  ],
}

describe('pipelineSegments', () => {
  it('marks plan approval as skipped for tasks from trackers', () => {
    const states = pipelineSegments(base).map((s) => s.state)
    expect(states).toEqual(['done', 'done', 'skipped', 'running', 'todo', 'todo', 'todo', 'todo'])
  })

  it('keeps plan approval as todo for manual tasks', () => {
    expect(pipelineSegments({ ...base, source: 'manual' })[2]?.state).toBe('todo')
  })

  it('shows a failed judge inside the critic segment', () => {
    const t: Task = { ...base, steps: [...base.steps, { id: 'd', kind: 'judge', name: 'Judge', executor: 'codex', state: 'failed', tokens: 1 }] }
    expect(pipelineSegments(t)[5]?.state).toBe('failed')
  })
})

describe('waiting helpers', () => {
  const waiting = (id: string, kind: 'stop' | 'answers', since: number): Task => ({ ...base, id, status: 'waiting_human', waiting: { kind, since, summary: '' } })

  it('lists the newest first, PR reviews included', () => {
    const pr: Task = { ...base, id: 'p', status: 'done', outcome: 'pr_open', updatedAt: 7 }
    const sorted = inboxItems([waiting('a', 'answers', 5), waiting('b', 'stop', 3), waiting('c', 'answers', 9), pr])
    expect(sorted.map((t) => t.id)).toEqual(['c', 'p', 'a', 'b'])
  })

  it('links STOP to the decision screen and the rest to Inbox', () => {
    expect(waitingLink(waiting('x', 'stop', 1))).toBe('/tasks/x/decision')
    expect(waitingLink(waiting('y', 'answers', 1))).toBe('/inbox?task=y')
  })
})
