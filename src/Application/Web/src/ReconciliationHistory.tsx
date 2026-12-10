import { For, Show } from "solid-js";

export default function ReconciliationHistory(p: { records?: any[] }) {
  return <Show when={p.records?.length}><details class="reconciliation-history">
    <summary>已保存的核对记录（{p.records?.length}）</summary>
    <For each={p.records}>{record => <article>
      <p><strong>{record.original.call.name} · {record.decision.applied ? "已生效" : "未生效"}</strong>
        {" · "}{new Date(record.recordedAt).toLocaleString()}</p>
      <p>核对依据</p><pre>{record.decision.evidence}</pre>
      <details><summary>原始未知操作</summary><pre>{record.original.call.arguments}</pre>
        <p>操作标识：{record.decision.operationId}</p></details>
    </article>}</For>
  </details></Show>;
}
