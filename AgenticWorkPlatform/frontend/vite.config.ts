import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  server: {
    proxy: {
      '/api': 'http://localhost:5080',
      '/mcp': 'http://localhost:5080',
      '/stepflow': 'http://localhost:5080',
    },
  },
  build: {
    outDir: '../src/Hosts/AgentPlatform.ControlPlane.Api/wwwroot',
    emptyOutDir: true,
  },
})
