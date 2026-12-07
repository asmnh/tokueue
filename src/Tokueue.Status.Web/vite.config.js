import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

export default defineConfig({
  base: '/status/',
  plugins: [vue()],
  build: { emptyOutDir: true, license: { fileName: 'THIRD-PARTY-NOTICES.txt' } },
  server: {
    proxy: {
      '/api/status': process.env.TOKUEUE_STATUS_API_ORIGIN ?? 'http://127.0.0.1:5080',
    },
  },
})
