import { defineConfig } from "vite";
import solid from "vite-plugin-solid";
import tailwind from "@tailwindcss/vite";
import { pwaBuild } from "./pwa-build.js";
const proxy = {
  "/api": { target: process.env.MINGO_API_ORIGIN ?? "http://127.0.0.1:5080" },
};
export default defineConfig({
  plugins: [solid(), tailwind(), pwaBuild()],
  server: { host: "127.0.0.1", port: 5173, proxy },
  preview: { host: "127.0.0.1", proxy },
});
