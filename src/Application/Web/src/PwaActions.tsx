import { createSignal, onMount, onCleanup, Show } from "solid-js";
import Button from "./Button.tsx";
declare global { interface ImportMeta { readonly env: { PROD: boolean }; } }
export default function PwaActions() {
  const [install, setInstall] = createSignal<any>();
  const [waiting, setWaiting] = createSignal<ServiceWorker>();
  onMount(() => {
    const prompt = (e: Event) => { e.preventDefault(); setInstall(e); };
    const installed = () => setInstall(undefined);
    window.addEventListener("beforeinstallprompt", prompt); window.addEventListener("appinstalled", installed);
    onCleanup(() => { window.removeEventListener("beforeinstallprompt", prompt); window.removeEventListener("appinstalled", installed); });
    if (import.meta.env.PROD && "serviceWorker" in navigator && isSecureContext) {
      let alive = true;
      onCleanup(() => { alive = false; });
      void navigator.serviceWorker.register("/service-worker.js", { updateViaCache: "none" }).then(reg => {
        const check = () => { if (alive) setWaiting(navigator.serviceWorker.controller && reg.waiting?.state === "installed" ? reg.waiting : undefined); };
        check(); reg.addEventListener("updatefound", () => reg.installing?.addEventListener("statechange", check));
      }).catch(() => {});
    }
  });
  return <aside aria-label="应用安装与更新">
    <Show when={install()}><Button type="button" onClick={async () => { const event = install(); setInstall(undefined); await event.prompt(); await event.userChoice; }}>安装应用</Button></Show>
    <Show when={waiting()}><Button type="button" onClick={() => { if (confirm("刷新应用以使用新版本？请先发送或复制未保存的草稿。")) { navigator.serviceWorker.addEventListener("controllerchange", () => location.reload(), { once: true }); waiting()?.postMessage("ACTIVATE_UPDATE"); } }}>更新并刷新</Button></Show>
  </aside>;
}
