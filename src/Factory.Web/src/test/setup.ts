import '@testing-library/jest-dom/vitest'
import { cleanup } from '@testing-library/react'
import { afterEach } from 'vitest'
import i18n from '../i18n'

// Vitest runs without globals, so Testing Library cannot register its automatic cleanup.
afterEach(() => cleanup())
// Tests assert English strings; a test that switches language must not leak it into the next one.
afterEach(() => i18n.changeLanguage('en'))
