import { createEffect, createSignal, Show } from "solid-js";
import Button from "./Button.tsx";
import { json } from "./api.ts";
export default function ContextSettings(props: { session: any; model: any; disabled: boolean; onSaved: (session: any) => void }) {
  const [window, setWindow] = createSignal(32768);
  const [output, setOutput] = createSignal(4096);
  const [saving, setSaving] = createSignal(false);
  const [feedback, setFeedback] = createSignal("");
  createEffect(() => {
    setWindow(props.session?.contextLimits?.windowTokens ?? props.model?.contextWindow ?? 32768);
    setOutput(props.session?.contextLimits?.reservedOutputTokens ?? props.model?.maxOutputTokens ?? 4096);
    setFeedback("");
  });
  async function save(reset: boolean) {
    const id = props.session.id;
    setSaving(true); setFeedback("");
    try {
      const session = await json(`/sessions/${encodeURIComponent(id)}/configuration`, "PATCH", reset ? { contextTokens: null } : { contextTokens: window(), outputTokens: output() });
      if (props.session?.id === id) { props.onSaved(session); setFeedback("预算已保存，下次运行生效。"); }
    } catch (e: any) { if (props.session?.id === id) setFeedback(e.message); }
    finally { setSaving(false); }
  }
  return <Show when={props.session}><details onKeyDown={e => { if (e.key === "Enter" && e.target instanceof HTMLInputElement) e.preventDefault(); }}><summary>上下文预算</summary>
    <p>{props.model?.contextWindow ? `模型配置上限 ${props.model.contextWindow} tokens` : "最大值未知，应用默认 32K（32768 tokens）"}</p>
    <label>总 Token 预算 <input type="number" min="1024" step="1" value={window()} disabled={props.disabled || saving()} onInput={e => setWindow(e.currentTarget.valueAsNumber)} /></label>
    <label>输出预留 <input type="number" min="1" step="1" value={output()} disabled={props.disabled || saving()} onInput={e => setOutput(e.currentTarget.valueAsNumber)} /></label>
    <Button type="button" disabled={props.disabled || saving() || !Number.isInteger(window()) || !Number.isInteger(output()) || output() < 1 || output() >= window()} onClick={() => save(false)}>保存预算</Button>
    <Button type="button" disabled={props.disabled || saving()} onClick={() => save(true)}>使用模型默认</Button>
    <p role="status">{feedback()}</p>
  </details></Show>;
}
