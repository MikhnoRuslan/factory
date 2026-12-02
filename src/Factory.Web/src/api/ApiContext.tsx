import { useEffect, useState, type ReactNode } from 'react'
import { ApiContext } from './context'
import type { FactoryApi } from './types'

export function ApiProvider({ api, children }: { api: FactoryApi; children: ReactNode }) {
  const [version, setVersion] = useState(0)
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined
    const unsubscribe = api.subscribe((event) => {
      // A log line changes nothing but the log, which its task page appends itself (useTaskLogs): reloading every
      // query for each line would flood the API while an agent works.
      if (event.type === 'log_line' || timer) return
      // Batch bursts of events (the mock emits several per tick) into one re-render.
      timer = setTimeout(() => {
        timer = undefined
        setVersion((v) => v + 1)
      }, 50)
    })
    return () => {
      unsubscribe()
      clearTimeout(timer)
    }
  }, [api])
  return <ApiContext.Provider value={{ api, version }}>{children}</ApiContext.Provider>
}
