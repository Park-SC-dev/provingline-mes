import path from 'node:path'
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// The screens read Plant.Api over /api. In development Vite forwards it (in the demo, Ops.Console does); set PLANT_API_URL to point at another API.
const api = process.env.PLANT_API_URL ?? 'http://127.0.0.1:5180'
// The on-call service (src/OnCall) answers /api/oncall; it must come before /api, since the first matching prefix wins.
const oncall = process.env.ONCALL_URL ?? 'http://127.0.0.1:5186'
const proxy = { '/api/oncall': oncall, '/api': api }

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: { alias: { '@': path.resolve(__dirname, './src') } },
  server: { port: 5173, proxy },
  preview: { port: 4173, proxy },
})
