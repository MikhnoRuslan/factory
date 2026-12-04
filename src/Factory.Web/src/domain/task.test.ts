import { describe, expect, it } from 'vitest'
import type { Task } from '../api/types'
import { inboxItems, pipelineSegments, stopLabel, stopText, taskKey, waitingLink } from './task'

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

  it('shows the security review inside acceptance, failed when it blocked the change', () => {
    const review = (verdict: string): Task => ({
      ...base,
      steps: [
        ...base.steps,
        { id: 'e', kind: 'acceptance', name: 'Acceptance', executor: 'tool', state: 'done', verdict: 'pass', tokens: 0 },
        { id: 'f', kind: 'security_review', name: 'Security review', executor: 'codex', state: 'done', verdict, tokens: 1 },
      ],
    })
    expect(pipelineSegments(review('pass'))[6]).toMatchObject({ kind: 'acceptance', state: 'done' })
    expect(pipelineSegments(review('fail'))[6]).toMatchObject({ kind: 'acceptance', state: 'failed' })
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

describe('stop helpers', () => {
  it('words a STOP from its code and keeps the engine message only where it adds something', () => {
    const judged: Task = { ...base, status: 'waiting_human', criticRound: 4, stopCode: 'judge_undecided', stopReason: 'judge could not decide' }
    const failed: Task = { ...base, status: 'stopped', stopCode: 'step_failed', stopReason: 'implement failed 3 times: timeout' }

    expect(stopText(judged)).toEqual({ title: 'The critic rejected all 4 rounds and the judge could not choose one', detail: undefined })
    expect(stopText(failed)).toEqual({ title: 'A step kept failing', detail: 'implement failed 3 times: timeout' })
    expect(stopLabel(judged)).toBe('STOP · judge')
  })

  it('keeps the reason of a refused task and of a fix that needs a person', () => {
    const refused: Task = { ...base, status: 'waiting_human', stopCode: 'task_blocked', stopReason: 'refinement refused the task: it contradicts itself' }
    const decision: Task = { ...base, status: 'waiting_human', stopCode: 'needs_human', stopReason: 'implementation needs a human decision: pick the rounding' }

    expect(stopText(refused)).toEqual({ title: 'The factory refused the task as written', detail: 'refinement refused the task: it contradicts itself' })
    expect(stopText(decision).detail).toBe('implementation needs a human decision: pick the rounding')
    expect(stopLabel(refused)).toBe('STOP · refused')
  })

  it('shows the text of a stop that has no code', () => {
    expect(stopText({ ...base, stopReason: 'cancelled by a human' })).toEqual({ title: 'cancelled by a human' })
  })
})

describe('taskKey', () => {
  it('shows a Jira issue by its key, not its browse URL', () => {
    expect(taskKey({ id: '7', externalRef: 'https://acme.atlassian.net/browse/ORD-7' })).toBe('ORD-7')
  })

  it('keeps other references and numbers tasks without one', () => {
    expect(taskKey({ id: '7', externalRef: 'acme/orders-api#12' })).toBe('acme/orders-api#12')
    expect(taskKey({ id: '7' })).toBe('#7')
  })
})
