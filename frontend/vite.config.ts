import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

// `npm run dev` uses the API of the running stack. `secure: false` applies to this local proxy only:
// Node does not know the generated CA. The session cookie needs https or localhost, which this is.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    port: 5173,
    proxy: { "/api": { target: "https://localhost:3443", secure: false } },
  },
});
