import { Show, For } from "solid-js";

const toolStatuses: Record<string, string> = {
  pending: "等待执行", running: "执行中", completed: "已完成",
  failed: "失败", unknown: "结果未知", not_applied: "已核对，未生效",
  projecting: "正在处理结果", skipped: "已跳过",
};

export default function ToolActivity(props: any) {
  const running = () => props.tools.find((tool: any) => tool.status === "running");
  const failed = () => props.tools.filter((tool: any) => tool.status === "failed").length;
  return (
    <details class="tool-activity" open>
      <summary>
        <span>{props.tools.length} 次工具调用</span>
        <Show when={running()}>
          <span class="tool-current">{running().call.name} 执行中</span>
        </Show>
        <Show when={failed() > 0}>
          <span class="activity-error">{failed()} 次失败</span>
        </Show>
      </summary>
      <ul>
        <For each={props.tools}>{(tool: any) => (
          <li>
            <details class="tool-call">
              <summary>
                <span class="tool-name">{tool.call.name}</span>
                <span class="tool-status" data-status={tool.status}>
                  <span class="tool-status-dot" aria-hidden="true" />
                  {toolStatuses[tool.status] ?? "结果未知"}
                </span>
              </summary>
              <div class="tool-call-details">
                <div class="tool-detail-label">参数</div>
                <pre tabindex="0" aria-label="工具调用参数">{tool.call.arguments || "无参数"}</pre>
                <div class="tool-detail-label">结果</div>
                <pre tabindex="0" aria-label="工具调用结果">{tool.result?.slice(0, 4000) || (tool.status === "running" || tool.status === "pending" ? "等待工具返回结果…" : "无结果内容")}</pre>
                <Show when={tool.result?.length > 4000}>
                  <p class="tool-result-note">仅显示前 4,000 字符，完整结果可在单轮 Inspect 中分页读取。</p>
                </Show>
              </div>
            </details>
          </li>
        )}</For>
      </ul>
    </details>
  );
}
