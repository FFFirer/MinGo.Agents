import { createSignal, For, onMount, Show } from "solid-js";
import Button from "./Button.tsx";
import { json } from "./api.ts";
import { sessionPath } from "./routes.ts";

export default function WorkflowTasksPanel(p: { snapshot: any; busy: boolean; update: (action: () => Promise<any>) => Promise<void> }) {
  const [agents, setAgents] = createSignal<any[]>([]), [components, setComponents] = createSignal<any>();
  const [error, setError] = createSignal("");
  const [goal, setGoal] = createSignal(""), [agent, setAgent] = createSignal("");
  const [plan, setPlan] = createSignal(""), [provider, setProvider] = createSignal("manual"), [budget, setBudget] = createSignal(16);
  const [inputs, setInputs] = createSignal<Record<string, string>>({});
  const [evidence, setEvidence] = createSignal<Record<string, string>>({});
  const [outputs, setOutputs] = createSignal<Record<string, string>>({});
  const [outcomes, setOutcomes] = createSignal<Record<string, string>>({});
  const endpoint = "/settings/workflows";
  const labels = { completed: "已完成", running: "进行中", waiting: "未开始", issued: "意图已保存", paused: "暂停",
    waiting_for_user: "等待补充信息", waiting_external: "等待外部结果", blocked: "受阻", cancelled: "已取消", skipped: "已跳过",
    needs_reconciliation: "需要核对", pending_confirmation: "结果未确认", waiting_for_human: "等待人工处理" };
  onMount(() => {
    void Promise.all([json(endpoint + "/agents"), json(endpoint + "/components")]).then(([people, parts]) => {
      setAgents(people); setComponents(parts); setAgent(people[0]?.id ?? "");
    }).catch(failure => setError(failure.message));
  });
  const inputKey = (step: any) => p.snapshot.id + "/" + step.stepId;
  const cap = (step: any) => step.selection?.agent.capabilities ?? {};
  const exhausted = () => p.snapshot?.callsUsed >= p.snapshot?.task?.maxCalls;
  function action(kind: string, step?: any, extra = {}) {
    const id = p.snapshot.id;
    const body = { id: crypto.randomUUID(), revision: p.snapshot.revision, kind, stepId: step?.stepId,
      invocationRevision: step?.invocation?.revision, ...extra };
    return p.update(() => json(`${endpoint}/${id}/actions`, "POST", body));
  }
  const setValue = (setter, key, value) => setter(current => ({ ...current, [key]: value }));
  return <>
    <section aria-label="任务计划" class="workflow-tasks-panel">
      <h2>委派与任务计划</h2>
      <p>先选择已创建的本地或远端会话。创建后计划、候选参与者和组件版本冻结，推进时才开始执行。</p>
      <Show when={error()}><p role="alert">{error()}</p></Show>
      <form onSubmit={event => {
        event.preventDefault();
        void p.update(() => json(endpoint + "/delegate", "POST", { goal: goal(), agentId: agent(), prompt: goal(), maxCalls: budget(), resultPolicy: "task" }));
      }}>
        <label>任务目标<textarea aria-label="任务目标" rows={3} maxLength={16000} value={goal()} required onInput={event => setGoal(event.currentTarget.value)} /></label>
        <label>参与者<select aria-label="委派参与者" value={agent()} onChange={event => setAgent(event.currentTarget.value)}>
          <For each={agents()}>{person => <option value={person.id}>{person.name} · {person.kind === "remote" ? "远端" : "本地"} · {person.id.slice(0, 8)}</option>}</For>
        </select></label>
        <label>派发与恢复总预算<input aria-label="派发与恢复总预算" type="number" min={1} max={256} value={budget()} onInput={event => setBudget(+event.currentTarget.value)} /></label>
        <Button type="submit" disabled={p.busy || !agent() || !goal().trim()}>创建委派任务</Button>
        <Button type="button" disabled={!agent()} onClick={() => setPlan(JSON.stringify([{ id: "work", agentId: agent(),
          prompt: goal() || '完成目标后返回 {"task":{"state":"completed","summary":"交付说明","evidence":["tools"]}}；需要信息时使用 waiting_for_user，外部未完成使用 waiting_external，受阻使用 blocked。', resultPolicy: "task" }], null, 2))}>填入计划示例</Button>
      </form>
      <form onSubmit={event => {
        event.preventDefault();
        void p.update(async () => json(endpoint + "/tasks", "POST", { goal: goal(), steps: JSON.parse(plan()), planProvider: provider(), maxCalls: budget() }));
      }}>
        <label>计划提供者<select aria-label="计划提供者" value={provider()} onChange={event => setProvider(event.currentTarget.value)}>
          <For each={components()?.plans ?? []}>{part => <option value={part.id}>{part.id} · {part.version}</option>}</For>
        </select></label>
        <label>任务步骤（JSON）<textarea aria-label="任务步骤 JSON" rows={6} value={plan()} required onInput={event => setPlan(event.currentTarget.value)} /></label>
        <p>用 agentId 指定参与者；主管选择使用 candidates、router: supervisor 和 selectionFrom。resultPolicy 默认 task，要求明确任务结果和相关证据；response 仅供路由，execution 仅校验执行证据。</p>
        <Button type="submit" disabled={p.busy || !goal().trim() || !plan().trim()}>冻结并创建任务计划</Button>
      </form>
    </section>
    <Show when={p.snapshot?.task}><section aria-label="任务与证据" class="workflow-tasks-panel" aria-busy={p.busy}>
      <h2>{p.snapshot.task.goal}</h2>
      <p role="status">任务状态：{labels[p.snapshot.result?.state] ?? p.snapshot.result?.state}</p>
      <p>{p.snapshot.result?.summary}</p>
      <p>派发/恢复：{p.snapshot.callsUsed} / {p.snapshot.task.maxCalls}；查询不消耗预算。此预算不代替参与者内部模型和工具预算。</p>
      <p>计划：{p.snapshot.task.planProvider.id} · {p.snapshot.task.planProvider.version}</p>
      <details><summary>冻结计划和组件</summary><pre>{JSON.stringify(p.snapshot.task, null, 2)}</pre><pre>{JSON.stringify(p.snapshot.plan, null, 2)}</pre></details>
      <Button type="button" disabled={p.busy || p.snapshot.cancelRequested || ["completed", "cancelled"].includes(p.snapshot.result?.state)} onClick={() => void action("cancel")}>取消整个任务</Button>
      <Show when={p.snapshot.cancelRequested}><p>{p.snapshot.result?.state === "cancelled" ? "任务已确认停止；此前完成的步骤和证据仍保留。" : "取消意图已保存；未确认的参与者继续只查询或在其会话中核对，不提前标记已取消。"}</p></Show>
      <ol><For each={p.snapshot.steps}>{step => <li>
        <h3>{step.stepId} · {labels[step.state] ?? step.state}</h3>
        <p>调用状态：{labels[step.invocation?.state] ?? step.invocation?.state ?? "尚未派发"}；任务判断：{labels[step.result?.state] ?? step.result?.state ?? "未验收"}</p>
        <Show when={step.selection}>{selection => <>
          <p>{selection().agent.name} · {selection().agent.kind} · {selection().agent.version}</p>
          <p>路由：{selection().router.id} · {selection().reason}</p>
          <a href={sessionPath(selection().agent.sessionId)}>{step.invocation?.interactionKind === "question" ? "前往参与会话回答问题" : "参与会话与人工恢复"}</a>
        </>}</Show>
        <Show when={step.invocation?.runId}><p>Run：<code>{step.invocation.runId}</code></p></Show>
        <Show when={step.invocation?.output}><details><summary>步骤答复</summary><pre>{step.invocation.output}</pre></details></Show>
        <p>{step.result?.summary}</p>
        <ul aria-label={`${step.stepId} 的证据`}><For each={step.result?.evidence ?? []}>{proof => <li>{proof.kind} · {proof.description}<pre>{proof.reference}</pre><small>Run {proof.runId}</small></li>}</For></ul>
        <Show when={step.attempts?.length}><details><summary>历史调用（{step.attempts.length}）</summary><pre>{JSON.stringify(step.attempts, null, 2)}</pre></details></Show>
        <Show when={!p.snapshot.cancelRequested && step.invocation?.state === "paused" && cap(step).resume}>
          <Button type="button" disabled={p.busy || exhausted()} onClick={() => void action("resume", step)}>继续任务步骤 {step.stepId}</Button>
        </Show>
        <Show when={!p.snapshot.cancelRequested && step.invocation?.state === "waiting_for_human" && cap(step).approval && step.invocation?.approval}>
          <p>{step.invocation.approval.summary}</p>
          <Button type="button" disabled={p.busy || exhausted()} onClick={() => void action("decision", step, { decisionId: step.invocation.approval.id, approved: true })}>批准步骤 {step.stepId}</Button>
          <Button type="button" disabled={p.busy || exhausted()} onClick={() => void action("decision", step, { decisionId: step.invocation.approval.id, approved: false })}>拒绝步骤 {step.stepId}</Button>
        </Show>
        <Show when={step.invocation?.state === "needs_reconciliation" || step.invocation?.state === "pending_confirmation" || (step.invocation?.state === "waiting_for_human" && step.invocation?.interactionKind !== "question")}>
          <p>未确认执行结果不会自动重派。未提供对应远端接口时，请打开参与会话完成审批或核对，再推进查询。</p>
        </Show>
        <Show when={!p.snapshot.cancelRequested && step.invocation?.state === "needs_reconciliation" && cap(step).reconciliation}>
          <fieldset disabled={p.busy || exhausted()}><legend>转交步骤 {step.stepId} 的核对</legend>
            <label>结论<select aria-label={`核对结论 ${step.stepId}`} value={outcomes()[inputKey(step)] ?? "completed"} onChange={event => setValue(setOutcomes, inputKey(step), event.currentTarget.value)}><option value="completed">已确认生效</option><option value="not_applied">已确认未生效</option></select></label>
            <label>核对依据<textarea aria-label={`核对依据 ${step.stepId}`} value={evidence()[inputKey(step)] ?? ""} maxLength={8000} onInput={event => setValue(setEvidence, inputKey(step), event.currentTarget.value)} /></label>
            <label>核实结果<textarea aria-label={`核实结果 ${step.stepId}`} value={outputs()[inputKey(step)] ?? ""} maxLength={32000} onInput={event => setValue(setOutputs, inputKey(step), event.currentTarget.value)} /></label>
            <Button type="button" disabled={!evidence()[inputKey(step)]?.trim()} onClick={() => void action("reconcile", step, { outcome: outcomes()[inputKey(step)] ?? "completed", evidence: evidence()[inputKey(step)], output: outputs()[inputKey(step)] || null })}>提交步骤核对 {step.stepId}</Button>
          </fieldset>
        </Show>
        <Show when={!p.snapshot.cancelRequested && step.invocation?.state === "completed" && ["waiting_for_user", "waiting_external", "blocked"].includes(step.result?.state)}>
          <form onSubmit={event => { event.preventDefault(); void action("input", step, { input: inputs()[inputKey(step)] }); }}>
            <label>用户或外部补充<textarea aria-label={`步骤补充 ${step.stepId}`} value={inputs()[inputKey(step)] ?? ""} maxLength={16000} onInput={event => setValue(setInputs, inputKey(step), event.currentTarget.value)} /></label>
            <Button type="submit" disabled={p.busy || exhausted() || !inputs()[inputKey(step)]?.trim()}>提交补充 {step.stepId}</Button>
          </form>
        </Show>
      </li>}</For></ol>
      <Show when={exhausted()}><p>派发/恢复预算已用尽，可继续查询或取消，不能再执行新调用。</p></Show>
    </section></Show>
  </>;
}
