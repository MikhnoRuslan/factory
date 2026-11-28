import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type { FactoryApi, LiveEvent } from './types'

export interface ApiContextValue {
  api: FactoryApi
  /** Increments on every batch of live events; queries refetch when it changes. */
  version: number
}

export const ApiContext = createContext<ApiContextValue | null>(null)

function useApiContext(): ApiContextValue {
  const ctx = useContext(ApiContext)
  if (!ctx) throw new Error('Factory API hooks must be used inside ApiProvider')
  return ctx
}

export function useApi(): FactoryApi {
  return useApiContext().api
}

/** Keeps the latest value in a ref without writing to it during render. */
function useLatest<T>(value: T) {
  const ref = useRef(value)
  useLayoutEffect(() => { ref.current = value })
  return ref
}

export interface QueryState<T> {
  data: T | undefined
  error: Error | undefined
  loading: boolean
  reload: () => void
}

/** Loads data and reloads it on live updates. Keeps the previous data while reloading. */
export function useQuery<T>(load: (api: FactoryApi) => Promise<T>, deps: unknown[] = []): QueryState<T> {
  const { api, version } = useApiContext()
  const [state, setState] = useState<{ data?: T; error?: Error; loading: boolean }>({ loading: true })
  const [nonce, setNonce] = useState(0)
  const loadRef = useLatest(load)

  useEffect(() => {
    let cancelled = false
    loadRef.current(api).then(
      (data) => { if (!cancelled) setState({ data, loading: false }) },
      (error: unknown) => { if (!cancelled) setState((s) => ({ ...s, error: error instanceof Error ? error : new Error(String(error)), loading: false })) },
    )
    return () => { cancelled = true }
    // `deps` are the caller's query keys, spread on purpose.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [api, version, nonce, loadRef, ...deps])

  const reload = useCallback(() => setNonce((n) => n + 1), [])
  return { data: state.data, error: state.error, loading: state.loading, reload }
}

/** Subscribes to raw live events. */
export function useLiveEvents(handler: (e: LiveEvent) => void) {
  const api = useApi()
  const ref = useLatest(handler)
  useEffect(() => api.subscribe((e) => ref.current(e)), [api, ref])
}

export { useLatest }
