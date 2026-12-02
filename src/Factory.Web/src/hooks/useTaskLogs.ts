import { useState } from 'react'
import { useLiveEvents, useQuery } from '../api/context'
import type { LogLine, TaskId } from '../api/types'

/**
 * A task's agent log: loaded once (and again when the task changes), then extended by the live `log_line` events of
 * that task. Lines are kept in id order without duplicates, whichever of the two brought them first.
 */
export function useTaskLogs(id: TaskId) {
  const loaded = useQuery((a) => a.getLogs(id), [id])
  const [live, setLive] = useState<{ id: TaskId; lines: LogLine[] }>({ id, lines: [] })
  useLiveEvents((event) => {
    if (event.type !== 'log_line' || event.taskId !== id) return
    setLive((current) => ({ id, lines: [...(current.id === id ? current.lines : []), event.line] }))
  })

  const byId = new Map<number, LogLine>()
  for (const line of [...(loaded.data ?? []), ...(live.id === id ? live.lines : [])]) byId.set(line.id, line)
  const lines = [...byId.values()].sort((a, b) => a.id - b.id)
  return { ...loaded, data: loaded.data || lines.length > 0 ? lines : undefined }
}
