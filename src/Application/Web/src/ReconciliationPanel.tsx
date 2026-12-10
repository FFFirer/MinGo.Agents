import { createEffect, createMemo, createSignal, For, onCleanup, Show, untrack } from "solid-js";
import Button from "./Button.tsx";
import ReconciliationHistory from "./ReconciliationHistory.tsx";
import { json } from "./api.ts";

interface Draft { applied: string; evidence: string; result: string; request?: Record<string, unknown> }
export default function ReconciliationPanel(p: {
  sessionId: string | null; run: any; busy: boolean; drafts: Record<string, Draft>;
  onBusy: (busy: boolean) => void; onSaved: (session: any) => void;
}) {
  const [recovery, setRecovery] = createSignal<any>();
  const [loading, setLoading] = createSignal(false);
  const [saving, setSaving] = createSignal(false);
  const [error, setError] = createSignal("");
  const [status, setStatus] = createSignal("");
  const [edit, setEdit] = createSignal(0);
  let generation = 0;
  let disposed = false;
  const key = createMemo(() => `${p.sessionId ?? ""}/${p.run?.id ?? ""}/${p.run?.revision ?? ""}`);
  async function refresh() {
    const id = p.sessionId, runId = p.run?.id, ticket = ++generation;
    setRecovery(undefined);
    if (!id || !runId || p.run?.status !== "needs_reconciliation") { setLoading(false); return; }
    setLoading(true);
    try {
      const value = await json(`/sessions/${encodeURIComponent(id)}/runs/${encodeURIComponent(runId)}/recovery`);
      if (!disposed && ticket === generation && id === p.sessionId && runId === p.run?.id) setRecovery(value);
    } catch (e) {
      if (!disposed && ticket === generation) setError(e instanceof Error ? e.message : "读取核对操作失败。");
    } finally { if (!disposed && ticket === generation) setLoading(false); }
  }
  createEffect(() => { key(); setError(""); setStatus(""); untrack(() => { void refresh(); }); });
  onCleanup(() => { disposed = true; ++generation; });
  function draft(operationId: string): Draft {
    edit();
    return p.drafts[operationId] ??= { applied: "", evidence: "", result: "" };
  }
  function change(operationId: string, field: "applied" | "evidence" | "result", value: string) {
    const valueDraft = draft(operationId);
    valueDraft[field] = value;
    delete valueDraft.request;
    setEdit(value => value + 1);
  }
  async function save(event: SubmitEvent, operation: any) {
    event.preventDefault();
    if (p.busy || saving() || !recovery()?.canReconcile || !operation.canReconcile) return;
    const value = draft(operation.tool.operationId);
    if (!value.applied || !value.evidence.trim() || value.applied === "applied" && !value.result.trim()) {
      setError("请选择核对结论并填写依据；已生效时还需填写结果。"); return;
    }
    const id = p.sessionId!, runId = p.run.id;
    const onBusy = p.onBusy, onSaved = p.onSaved;
    const stillHere = () => !disposed && id === p.sessionId && runId === p.run?.id;
    const request = value.request ??= {
      id: crypto.randomUUID(), revision: recovery().revision, operationId: operation.tool.operationId,
      argumentsHash: operation.tool.argumentsHash, applied: value.applied === "applied",
      evidence: value.evidence, result: value.applied === "applied" ? value.result : null,
    };
    setSaving(true); setError(""); setStatus(""); onBusy(true);
    try {
      const session = await json(`/sessions/${encodeURIComponent(id)}/runs/${encodeURIComponent(runId)}/reconcile`, "POST", request);
      onSaved(session);
      if (stillHere()) { setStatus("核对记录已保存。全部核对完成后，可继续原运行。"); delete value.request; }
    } catch (e: any) {
      if (e.status === 409) {
        delete value.request;
        try { onSaved(await json(`/sessions/${encodeURIComponent(id)}`)); } catch { /* Keep inputs when refresh fails. */ }
        if (stillHere()) { setError("运行状态已变化，已尝试刷新。请检查当前记录后重新确认；填写内容已保留。"); void refresh(); }
      } else if (stillHere()) setError(e instanceof TypeError ? "连接中断，尚无法确认保存结果。填写内容已保留，可安全重试。"
        : e instanceof Error ? e.message : "核对保存失败，填写内容已保留，可重试。");
    } finally {
      if (!disposed) setSaving(false);
      onBusy(false);
    }
  }
  return <Show when={p.run?.status === "needs_reconciliation" || p.run?.reconciliations?.length}>
    <section class="reconciliation-panel" aria-label="工具结果核对" aria-busy={loading() || saving()}>
      <Show when={p.run?.status === "needs_reconciliation"}>
        <h2>核对未知工具结果</h2>
        <p>请根据外部记录确认实际影响，并填写核对依据。保存核对不会重新执行工具；全部核对完成后再继续原运行。</p>
        <Show when={loading()}><p role="status">正在读取待核对操作…</p></Show>
        <For each={recovery()?.unknownOperations}>{operation => <form onSubmit={event => void save(event, operation)}
          data-operation-id={operation.tool.operationId}>
          <h3>{operation.tool.call.name}</h3><pre>{operation.tool.call.arguments}</pre>
          <Show when={!operation.canReconcile}><p>{operation.unavailableReason}</p></Show>
          <fieldset disabled={p.busy || saving() || !operation.canReconcile || !recovery()?.canReconcile}>
            <label>核对结论<select aria-label="核对结论" value={draft(operation.tool.operationId).applied}
              onChange={event => change(operation.tool.operationId, "applied", event.currentTarget.value)} required>
              <option value="">请选择</option><option value="applied">已生效</option><option value="not_applied">未生效</option>
            </select></label>
            <label>核对依据<textarea aria-label="核对依据" required maxLength={16000} rows={3}
              value={draft(operation.tool.operationId).evidence}
              onInput={event => change(operation.tool.operationId, "evidence", event.currentTarget.value)} /></label>
            <Show when={draft(operation.tool.operationId).applied === "applied"}>
              <label>已核对的结果<textarea aria-label="已核对的结果" required maxLength={128000} rows={3}
                value={draft(operation.tool.operationId).result}
                onInput={event => change(operation.tool.operationId, "result", event.currentTarget.value)} /></label>
            </Show>
            <Button type="submit">{saving() ? "正在保存…" : "保存核对记录"}</Button>
          </fieldset>
          <details><summary>操作标识与版本</summary><p>{operation.tool.operationId}</p>
            <p>参数摘要：{operation.tool.argumentsHash ?? "未提供"}</p><p>运行版本：{recovery()?.revision}</p></details>
        </form>}</For>
        <Button type="button" disabled={loading() || saving()} onClick={() => void refresh()}>刷新待核对操作</Button>
      </Show>
      <p role="status">{status()}</p><Show when={error()}><p role="alert">{error()}</p></Show>
      <ReconciliationHistory records={p.run?.reconciliations} />
    </section>
  </Show>;
}
