import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// The API compares where a change comes from with the address the browser used, so leave that address alone.
const api = { target: 'http://localhost:8080', changeOrigin: false }

export default defineConfig({
  plugins: [react()],
  // three.js alone is over the default 500 kB warning.
  build: { chunkSizeWarningLimit: 1200 },
  server: { proxy: { '/api': api, '/sign-in': api, '/sign-out': api, '/signin-oidc': api } },
})
