import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    proxy: {
      // Single source of truth for dev backend port is UWatchTube:HttpPort (appsettings.json, default 8080).
      // Override with VITE_BACKEND_URL env var if backend runs elsewhere; fallback keeps proxy/backend in agreement.
      '/api': process.env.VITE_BACKEND_URL ?? 'http://localhost:8080',
    },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test-setup.ts'],
    globals: true,
  } as any,
});
