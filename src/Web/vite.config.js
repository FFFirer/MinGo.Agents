import { defineConfig } from "vite";

const proxy = {
  "/api": { target: process.env.MINGO_API_ORIGIN ?? "http://127.0.0.1:5080" }
};

export default defineConfig({
  esbuild: { jsx: "automatic", jsxImportSource: "preact" },
  server: { host: "127.0.0.1", proxy },
  preview: { host: "127.0.0.1", proxy }
});
