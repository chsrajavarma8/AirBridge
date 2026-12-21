import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';

// Built into dist/, which the Windows app copies to wwwroot and serves on the LAN.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  base: '/',
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    target: 'safari15',
    assetsDir: 'assets',
    sourcemap: false,
  },
  worker: { format: 'es' },
  server: {
    // Dev only: proxy to a running AirBridge desktop app.
    proxy: { '/api': 'http://127.0.0.1:8765', '/ws': { target: 'ws://127.0.0.1:8765', ws: true }, '/legal': 'http://127.0.0.1:8765' },
  },
});
