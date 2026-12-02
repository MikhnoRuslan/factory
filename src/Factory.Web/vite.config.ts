/// <reference types="vitest/config" />
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react()],
  // `npm run dev:api` talks to the Factory API (./factory.ps1 up, port 5180) through this proxy, the live hub included.
  server: {
    proxy: {
      '/api': { target: 'http://127.0.0.1:5180', ws: true },
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    css: false,
    include: ['src/**/*.test.{ts,tsx}'],
  },
})
