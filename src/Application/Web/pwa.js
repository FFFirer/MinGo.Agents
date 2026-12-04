import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";

export function appShell() {
  return {
    name: "mingo-app-shell",
    apply: "build",
    enforce: "post",
    generateBundle(_options, bundle) {
      const paths = ["/index.html", "/manifest.webmanifest", "/app-icon.svg",
        ...Object.keys(bundle).filter(path => path.startsWith("assets/")).map(path => "/" + path)];
      const worker = readFileSync(new URL("./service-worker.js", import.meta.url), "utf8");
      const version = createHash("sha256").update(worker).update(JSON.stringify(paths))
        .update(String(bundle["index.html"]?.source ?? "")).digest("hex").slice(0, 16);
      this.emitFile({
        type: "asset",
        fileName: "sw.js",
        source: 'const CACHE = "mingo-shell-' + version + '";\nconst SHELL = ' + JSON.stringify(paths) + ';\n' + worker
      });
    }
  };
}
