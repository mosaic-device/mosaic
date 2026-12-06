import { fileURLToPath, URL } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: { alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) } },
  server: {
    // The server's dev Origin check allows only http://localhost:5173, so fail
    // instead of moving to another port when 5173 is taken.
    strictPort: true,
    // The exact IPv4 address: Node may resolve `localhost` to IPv6 first, which on macOS
    // can reach another program on the port.
    proxy: {
      '/api': { target: 'http://127.0.0.1:5080', changeOrigin: true },
      '/ws': { target: 'http://127.0.0.1:5080', changeOrigin: true, ws: true },
    },
  },
})
