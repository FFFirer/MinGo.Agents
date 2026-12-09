import { readdir, readFile, writeFile } from "node:fs/promises";
import { createHash } from "node:crypto";
import { resolve } from "node:path";
export function pwaBuild() {
  let output;
  return { name: "mingo-pwa", apply: "build", configResolved(config) { output = resolve(config.root, config.build.outDir); }, async closeBundle() {
    const entries = (await readdir(output, { recursive: true })).filter(file => /\.(?:html|js|css|svg|webmanifest)$/.test(file) && file !== "service-worker.js").sort();
    const hash = createHash("sha256"); for (const file of entries) hash.update(await readFile(resolve(output, file)));
    const version = hash.digest("hex").slice(0, 16);
    await writeFile(resolve(output, "service-worker.js"), `const CACHE='mingo-shell-${version}';const FILES=${JSON.stringify(entries.map(f => "/" + f.replaceAll("\\", "/")))};
self.addEventListener('install',event=>event.waitUntil(caches.open(CACHE).then(cache=>cache.addAll(FILES))));
self.addEventListener('message',event=>{if(event.data==='ACTIVATE_UPDATE')self.skipWaiting()});
self.addEventListener('activate',event=>event.waitUntil(caches.keys().then(keys=>Promise.all(keys.filter(key=>key.startsWith('mingo-shell-')&&key!==CACHE).map(key=>caches.delete(key)))).then(()=>self.clients.claim())));
self.addEventListener('fetch',event=>{const u=new URL(event.request.url);if(event.request.method!=='GET'||u.origin!==self.location.origin||u.pathname.startsWith('/api/'))return;if(event.request.mode==='navigate'){event.respondWith(fetch(event.request).catch(()=>caches.open(CACHE).then(cache=>cache.match('/index.html'))));return}if(FILES.includes(u.pathname))event.respondWith(caches.open(CACHE).then(cache=>cache.match(u.pathname)).then(cached=>cached||fetch(event.request)))});`);
  } };
}
