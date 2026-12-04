import { defineConfig } from "vite";
import { svelte } from "@sveltejs/vite-plugin-svelte";
import tailwindcss from "@tailwindcss/vite";

import { appShell } from "./pwa.js";

const proxy = {
  "/api": { target: process.env.MINGO_API_ORIGIN ?? "http://127.0.0.1:5080" }
};

export default defineConfig({
  plugins: [tailwindcss(), svelte(), appShell()],
  server: { host: "127.0.0.1", proxy },
  preview: { host: "127.0.0.1", proxy }
});
