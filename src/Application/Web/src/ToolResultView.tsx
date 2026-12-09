import { createSignal } from "solid-js";
import Button from "./Button.tsx";
import { json } from "./api.ts";
export default function ToolResultView(props: { session: string; run: string; reference: string }) {
  const [page, setPage] = createSignal<any>();
  const [offset, setOffset] = createSignal(0);
  const [busy, setBusy] = createSignal(false);
  const [error, setError] = createSignal("");
  async function load(start: number) {
    setBusy(true); setError("");
    try { setPage(await json(`/sessions/${encodeURIComponent(props.session)}/runs/${encodeURIComponent(props.run)}/tools/${encodeURIComponent(props.reference)}/result?offset=${start}`)); setOffset(start); }
    catch (e: any) { setError(e.message); }
    finally { setBusy(false); }
  }
  return <details><summary>分页读取完整结果</summary>
    <label>字符偏移 <input type="number" min="0" value={offset()} onInput={e => setOffset(e.currentTarget.valueAsNumber)} /></label>
    <Button disabled={busy() || !Number.isInteger(offset()) || offset() < 0} onClick={() => load(offset())}>读取</Button>
    <Button disabled={busy() || page()?.nextOffset == null} onClick={() => load(page().nextOffset)}>下一页</Button>
    <p role="alert">{error()}</p><p>总字符数：{page()?.totalCharacters ?? "—"}</p><pre>{page()?.text}</pre>
  </details>;
}
