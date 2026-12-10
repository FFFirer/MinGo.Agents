import { createEffect, createSignal, Show } from "solid-js";
import Button from "./Button.tsx";
import { json } from "./api.ts";

export default function RemoteAgentPanel(p: { session: any; backend: any; loading: boolean; onSession: (session: any) => void }) {
  const [draft, setDraft] = createSignal("");
  const [busy, setBusy] = createSignal(false);
  const [error, setError] = createSignal("");
  const [evidence, setEvidence] = createSignal("");
  const [outcome, setOutcome] = createSignal("completed");
  const [output, setOutput] = createSignal("");
  const key = () => p.session?.id ?? `new:${p.backend?.id}`;
  let generation = 0;
  let adoptedId: string | null = null;
  createEffect(() => {
    const current = key();
    if (adoptedId === current) { adoptedId = null; return; }
    generation++; setDraft(""); setError(""); setEvidence(""); setOutput(""); setBusy(false);
  });
  const run = () => p.session?.runs?.at(-1);
  const remote = () => run()?.remote;
  const caps = () => p.backend?.capabilities ?? {};
  const pending = () => run() && !["completed", "failed", "cancelled"].includes(run().status);
  const stateName = () => remote()?.resolution ? remote().resolution.outcome === "completed" ? "人工核对已完成" : "人工核对未生效，已结束跟进" : ({ running: "执行中", pending_confirmation: "结果未确认，需要查询或人工核对", paused: "已暂停",
    waiting_for_human: "等待远端审批", needs_reconciliation: "等待远端核对", completed: "已完成", cancelled: "已取消", failed: "失败" })[remote()?.state] ?? remote()?.state;

  async function perform(action: (session: any, changed: (value: any) => void) => Promise<any>) {
    if (busy() || p.loading) return;
    const ticket = generation, session = p.session, changed = p.onSession;
    setBusy(true); setError("");
    try { const value = await action(session, changed); if (value) changed(value); }
    catch (failure) { if (ticket === generation) setError(failure instanceof Error ? failure.message : "操作失败，请刷新状态核对。"); }
    finally { if (ticket === generation) setBusy(false); }
  }
  function refresh() {
    const currentRun = run();
    void perform(session => currentRun
      ? json(`/sessions/${session.id}/remote/runs/${currentRun.id}/refresh`, "POST")
      : json(`/sessions/${session.id}`));
  }
  function command(kind: string, approved?: boolean) {
    const current = run(), details = remote();
    const operation = { id: crypto.randomUUID(), kind, revision: details.revision, decisionId: kind === "decision" ? details.approvalId : null,
      approved: approved ?? null, outcome: kind === "reconcile" ? outcome() : null, evidence: kind === "reconcile" ? evidence() : null,
      output: kind === "reconcile" ? output() || null : null };
    void perform(session => json(`/sessions/${session.id}/remote/runs/${current.id}/commands`, "POST", { operation, revision: session.revision }));
  }
  async function send(event: SubmitEvent) {
    event.preventDefault();
    const prompt = draft().trim(), backendId = p.backend?.id, ticket = generation;
    if (!prompt || pending() || !backendId) return;
    await perform(async (session, changed) => {
      if (!session) {
        session = await json("/sessions", "POST", { backendId, title: Array.from(prompt).slice(0, 48).join("") });
        adoptedId = session.id;
        changed(session);
      }
      const result = await json(`/sessions/${session.id}/remote/turns`, "POST", { operationId: crypto.randomUUID(), prompt, revision: session.revision });
      if (ticket === generation) setDraft("");
      return result;
    });
  }
  function resolve() {
    const current = run(), details = remote();
    const decision = { id: crypto.randomUUID(), invocationId: details.invocationId, revision: p.session.revision,
      outcome: outcome(), evidence: evidence(), output: output() || null };
    void perform(session => json(`/sessions/${session.id}/remote/runs/${current.id}/resolution`, "POST", decision));
  }
  const disabled = () => busy() || p.loading;
  return <section aria-label="远端 Agent" class="remote-agent-panel" aria-busy={disabled()}>
    <p>{p.backend?.name ?? p.session?.plan?.name} · 远端 Agent</p>
    <p>模型、历史和工具由远端管理，本地无法拦截远端内部工具。</p>
    <Show when={p.session && !p.backend}><p role="alert">此 Agent 已不在目录中。可查看历史，或为未确认结果保存人工核对依据。</p></Show>
    <Show when={run()}>
      <p role="status">{stateName()} · 用量{remote()?.usageReported ? "由远端报告" : "未知"}</p>
      <Show when={remote()?.inspection}><details><summary>远端检查信息</summary><pre>{remote().inspection}</pre></details></Show>
      <Show when={remote()?.resolution}><details><summary>已保存人工核对依据</summary><p>{remote().resolution.evidence}</p></details><p>本次已依人工核对结案，远端最后回执仍未确认；不会再次查询或派发此操作。</p></Show>
      <Button type="button" disabled={disabled() || !p.backend || !caps().query || Boolean(remote()?.resolution)} onClick={refresh}>查询远端状态</Button>
      <Show when={!caps().query}><p>此 Agent 未声明查询能力；未确认结果需人工核对，不会自动重新派发。</p></Show>
      <Show when={pending() && caps().cancel}><Button type="button" disabled={disabled()} onClick={() => command("cancel")}>请求远端取消</Button></Show>
      <Show when={remote()?.state === "paused"}>
        <Button type="button" disabled={disabled() || !caps().resume || remote()?.runId == null || remote()?.revision == null} onClick={() => command("resume")}>继续远端运行</Button>
        <Show when={!caps().resume}><p>此 Agent 未声明恢复能力。</p></Show>
      </Show>
      <Show when={remote()?.state === "waiting_for_human"}>
        <p>{remote()?.approvalSummary ?? "远端等待审批。"}</p>
        <Show when={!caps().approval}><p>此 Agent 未声明审批接口，请在远端处理后查询状态。</p></Show>
        <Button type="button" disabled={disabled() || !caps().approval || !remote()?.approvalId || remote()?.revision == null} onClick={() => command("decision", true)}>批准远端操作</Button>
        <Button type="button" disabled={disabled() || !caps().approval || !remote()?.approvalId || remote()?.revision == null} onClick={() => command("decision", false)}>拒绝远端操作</Button>
      </Show>
      <Show when={remote()?.state === "needs_reconciliation" && !caps().reconciliation}><p>此 Agent 未声明核对接口，请在远端核对后查询状态。</p></Show>
      <Show when={!remote()?.resolution && (remote()?.state === "pending_confirmation" || remote()?.state === "needs_reconciliation" && caps().reconciliation)}>
        <fieldset disabled={disabled()}><legend>核对远端结果</legend>
          <label>核对结论<select value={outcome()} onChange={event => setOutcome(event.currentTarget.value)}>
            <option value="completed">已确认完成</option><option value="not_applied">已确认未生效，结束本次跟进</option>
          </select></label>
          <label>核对依据<textarea aria-label="远端核对依据" maxLength={8000} value={evidence()} onInput={event => setEvidence(event.currentTarget.value)} /></label>
          <label>已核实的答复（可选）<textarea aria-label="远端核实答复" maxLength={32000} value={output()} onInput={event => setOutput(event.currentTarget.value)} /></label>
          <p>{remote()?.state === "pending_confirmation"
            ? "仅在有外部依据时确认。保存本地核对不会重新发送请求或重放远端工具。"
            : "将核对依据提交给远端 Agent，由其处理原运行的恢复；不会重新发送普通请求。"}</p>
          <Button type="button" disabled={!evidence().trim()} onClick={() => remote()?.state === "pending_confirmation" ? resolve() : command("reconcile")}>
            {remote()?.state === "pending_confirmation" ? "保存本地核对" : "提交远端核对"}
          </Button>
        </fieldset>
      </Show>
    </Show>
    <Show when={p.session}><Button type="button" disabled={disabled()} onClick={() => void perform(session => json(`/sessions/${session.id}`))}>刷新本地记录</Button></Show>
    <form onSubmit={send}>
      <label>消息<textarea aria-label="远端消息" maxLength={32000} value={draft()} onInput={event => setDraft(event.currentTarget.value)} disabled={disabled() || pending() || !p.backend} /></label>
      <Button type="submit" disabled={disabled() || pending() || !draft().trim() || !p.backend}>{busy() ? "处理中…" : "发送到远端 Agent"}</Button>
    </form>
    <Show when={error()}><p role="alert">{error()}</p><p>请求可能已受理，请先刷新本地记录与远端状态。</p></Show>
  </section>;
}
