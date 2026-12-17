import { createSignal, For, Show } from "solid-js";
import { json, request } from "./api.ts";
import Button from "./Button.tsx";
import { skillErrorMessage } from "./skills.ts";
type Package = { id: string; activeDigest: string; activeVersion: string; revision: string; enabled: boolean; versions: { version: string; digest: string; name: string; files: { path: string; digest: string }[] }[] };
function changes(current: Package["versions"][number], candidate: Package["versions"][number]) {
  const before = new Map(current.files.map(f => [f.path, f.digest]));
  const after = new Map(candidate.files.map(f => [f.path, f.digest]));
  return {
    added: candidate.files.filter(f => !before.has(f.path)).map(f => f.path),
    modified: candidate.files.filter(f => before.has(f.path) && before.get(f.path) !== f.digest).map(f => f.path),
    removed: current.files.filter(f => !after.has(f.path)).map(f => f.path),
  };
}
export default function PackageVersions(props: { id: string; initial?: Package; onChanged?: () => void }) {
  const [pkg, setPkg] = createSignal<Package | undefined>(props.initial);
  const [error, setError] = createSignal("");
  const [busy, setBusy] = createSignal(false);
  async function run(action: () => Promise<Package | undefined>) {
    setBusy(true); setError("");
    try { setPkg(await action()); } catch (e) { setError(skillErrorMessage(e)); } finally { setBusy(false); }
  }
  const base = () => `/skill-packages/${encodeURIComponent(props.id)}`;
  return <section aria-label="包版本管理">
    <Button type="button" disabled={busy()} onClick={() => void run(() => json(base()))}>查看版本</Button>
    <Show when={error()}><p role="alert">{error()}</p></Show>
    <Show when={pkg()}>{p => <div><p>{p().enabled ? "已启用" : "未启用"}</p>
      <For each={p().versions}>{v => <div><p>{v.name} · {v.version} · {v.digest}{v.digest === p().activeDigest && v.version === p().activeVersion ? "（当前版本）" : ""}</p>
        <ul><For each={v.files}>{f => <li>{f.path} · {f.digest}</li>}</For></ul>
        <Show when={v.digest !== p().activeDigest || v.version !== p().activeVersion}>
          <Show when={p().versions.find(x => x.digest === p().activeDigest && x.version === p().activeVersion)} fallback={<p role="alert">无法找到当前版本，不能比较或切换。</p>}>{current => {
            const diff = () => changes(current(), v);
            return <div><p>从 {current().version}（{current().digest}）切换到 {v.version}（{v.digest}）</p>
              <For each={[["新增", diff().added], ["修改", diff().modified], ["删除", diff().removed]] as [string, string[]][]}>{([label, paths]) => <div><p>{label} {paths.length} 个文件</p><ul><For each={paths}>{path => <li>{path}</li>}</For></ul></div>}</For>
              <Button type="button" disabled={busy()} onClick={() => { if (window.confirm(`确认从 ${current().version} 切换到 ${v.version}？`)) void run(async () => { const result = await json(base() + "/active", "PUT", { digest: v.digest, version: v.version, expectedDigest: p().activeDigest, expectedRevision: p().revision }); props.onChanged?.(); return result; }); }}>切换到此版本</Button>
            </div>;
          }}</Show>
        </Show>
      </div>}</For>
      <Button type="button" disabled={busy()} onClick={() => { if (window.confirm("确认卸载此技能包？")) void run(async () => { await request(base() + `?digest=${encodeURIComponent(p().activeDigest)}&revision=${encodeURIComponent(p().revision)}`, "DELETE"); props.onChanged?.(); return undefined; }); }}>卸载技能包</Button>
    </div>}</Show>
  </section>;
}
