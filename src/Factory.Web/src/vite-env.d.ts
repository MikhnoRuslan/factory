/// <reference types="vite/client" />

interface ImportMetaEnv {
  /** `http`: the real Factory API under /api; anything else: the in-memory mock. */
  readonly VITE_FACTORY_API?: string
}

interface ImportMeta {
  readonly env: ImportMetaEnv
}
