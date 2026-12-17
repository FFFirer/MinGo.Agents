import { createSignal, For, onCleanup, Show } from "solid-js";
import { json } from "./api.ts";
import Button from "./Button.tsx";
import PackageVersions from "./PackageVersions.tsx";
import { skillErrorMessage } from "./skills.ts";

type Preview = { previewToken: string; expiresAt: string; packageId: string; version: string; digest: string; name: string; description: string; text: string; files: { path: string; length: number; digest: string }[]; sourceUrl: string };
export default function GitHubSkillPreview(props: { onChanged?: () => void }) {
  const [repo, setRepo] = createSignal("");
  const [revision, setRevision] = createSignal("");
  const [path, setPath] = createSignal("");
  const [preview, setPreview] = createSignal<Preview>();
  const [installed, setInstalled] = createSignal<{ id: string }>();
  const [error, setError] = createSignal("");
  const [loading, setLoading] = createSignal(false);
  let pending: AbortController | undefined;
  onCleanup(() => pending?.abort());
  async function submit(event: SubmitEvent) {
    event.preventDefault(); pending?.abort(); const request = pending = new AbortController();
    setLoading(true); setError(""); setPreview(undefined); setInstalled(undefined);
    try {
      const value: Preview = await json("/skill-registry-previews", "POST", { registryId: "github", itemId: repo(), revision: revision(), skillPath: path() }, request.signal);
      if (!request.signal.aborted) setPreview(value);
    } catch (cause) { if (!request.signal.aborted) setError(skillErrorMessage(cause)); }
    finally { if (!request.signal.aborted) setLoading(false); }
  }
  return <section aria-label="GitHub 技能预览">
    <h2>GitHub 技能预览</h2>
    <p>仅可预览服务器允许的仓库。请输入完整提交 SHA。</p>
    <form onSubmit={submit}>
      <label>仓库（owner/repo） <input required value={repo()} onInput={e => setRepo(e.currentTarget.value)} /></label>
      <label>提交 SHA <input required pattern="[0-9a-fA-F]{40}" value={revision()} onInput={e => setRevision(e.currentTarget.value)} /></label>
      <label>技能子目录（根目录留空） <input value={path()} onInput={e => setPath(e.currentTarget.value)} /></label>
      <Button type="submit" disabled={loading()}>预览 GitHub 技能</Button>
    </form>
    <Show when={loading()}><p role="status">正在预览…</p></Show>
    <Show when={error()}><p role="alert">{error()}</p></Show>
    <Show when={preview()}>{p => <div>
      <h3>{p().name}</h3><p>{p().description}</p><p>版本：{p().version}</p><p>摘要：{p().digest}</p>
      <p>预览有效期至：{p().expiresAt}</p><pre aria-label="技能正文">{p().text}</pre>
      <h4>文件清单</h4><ul><For each={p().files}>{file => <li>{file.path}（{file.length} 字节，{file.digest}）</li>}</For></ul>
      <Button type="button" disabled={loading() || !!installed()} onClick={async () => { setLoading(true); setError(""); try { setInstalled(await json("/skill-packages", "POST", { previewToken: p().previewToken })); props.onChanged?.(); } catch (e) { setError(skillErrorMessage(e)); } finally { setLoading(false); } }}>安装预览版本</Button>
      <Show when={installed()}>{item => <PackageVersions id={item().id} onChanged={props.onChanged} />}</Show>
    </div>}</Show>
  </section>;
}
