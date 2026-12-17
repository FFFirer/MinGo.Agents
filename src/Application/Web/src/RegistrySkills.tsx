import { createSignal, For, onCleanup, onMount, Show } from "solid-js";
import { json } from "./api.ts";
import Button from "./Button.tsx";
import { skillErrorMessage } from "./skills.ts";

type Registry = { id: string; name: string; capabilities: { search: boolean; detail: boolean } };
type Result = { id: string; name: string; source: string; installs: number };
type Detail = { id: string; source: string; slug: string; installs: number; url: string };

export default function RegistrySkills() {
  const [registries, setRegistries] = createSignal<Registry[]>([]);
  const [registry, setRegistry] = createSignal("");
  const [query, setQuery] = createSignal("");
  const [items, setItems] = createSignal<Result[]>([]);
  const [detail, setDetail] = createSignal<Detail>();
  const [error, setError] = createSignal("");
  const [loading, setLoading] = createSignal(false);
  const lifetime = new AbortController();
  let pending: AbortController | undefined;
  onCleanup(() => { lifetime.abort(); pending?.abort(); });
  onMount(async () => {
    try {
      const data: Registry[] = await json("/skill-registries", "GET", undefined, lifetime.signal);
      if (!lifetime.signal.aborted) { setRegistries(data.filter(x => x.capabilities.search)); setRegistry(data.find(x => x.capabilities.search)?.id ?? ""); }
    } catch (cause) { if (!lifetime.signal.aborted) setError(skillErrorMessage(cause)); }
  });
  async function search(event: SubmitEvent) {
    event.preventDefault(); pending?.abort(); const request = pending = new AbortController();
    setLoading(true); setError(""); setItems([]); setDetail(undefined);
    try {
      const data: { items: Result[] } = await json(`/skill-registries/${encodeURIComponent(registry())}/search?q=${encodeURIComponent(query())}`, "GET", undefined, request.signal);
      if (!request.signal.aborted) setItems(data.items);
    } catch (cause) { if (!request.signal.aborted) setError(skillErrorMessage(cause)); }
    finally { if (!request.signal.aborted) setLoading(false); }
  }
  async function open(item: Result) {
    pending?.abort(); const request = pending = new AbortController(); setError(""); setDetail(undefined); setLoading(true);
    try {
      const data: Detail = await json(`/skill-registries/${encodeURIComponent(registry())}/items?itemId=${encodeURIComponent(item.id)}`, "GET", undefined, request.signal);
      if (!request.signal.aborted) setDetail(data);
    } catch (cause) { if (!request.signal.aborted) setError(skillErrorMessage(cause)); }
    finally { if (!request.signal.aborted) setLoading(false); }
  }
  function safeUrl(value: string) { try { const url = new URL(value); return url.protocol === "https:" || url.protocol === "http:" ? url.href : undefined; } catch { return undefined; } }
  return <section aria-label="远程技能目录">
    <h2>远程技能目录</h2>
    <Show when={registries().length} fallback={<p>没有配置可搜索的远程目录。</p>}>
      <form onSubmit={search}>
        <label>目录 <select value={registry()} onChange={e => { pending?.abort(); setLoading(false); setRegistry(e.currentTarget.value); setItems([]); setDetail(undefined); }}><For each={registries()}>{r => <option value={r.id}>{r.name}</option>}</For></select></label>
        <label>搜索技能 <input value={query()} onInput={e => setQuery(e.currentTarget.value)} required /></label>
        <Button type="submit" disabled={loading()}>搜索</Button>
      </form>
      <Show when={loading()}><p role="status">正在加载…</p></Show>
      <ul><For each={items()}>{item => <li><Button type="button" onClick={() => void open(item)}>{item.name}</Button> <span>{item.source} · {item.installs} 次安装</span></li>}</For></ul>
      <Show when={detail()}>{d => <div><p>{d().source} / {d().slug}</p><Show when={safeUrl(d().url)}>{url => <a href={url()} target="_blank" rel="noopener noreferrer">查看来源</a>}</Show><p>远程结果仅供发现，请通过来源查看详情。</p></div>}</Show>
    </Show>
    <Show when={error()}><p role="alert">{error()}</p></Show>
  </section>;
}
