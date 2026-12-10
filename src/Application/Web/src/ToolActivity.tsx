import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

export default function ToolActivity(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  Object.defineProperty(raw, "running", {
    get: () => props.tools.find((tool) => tool.status === "running"),
  });
  Object.defineProperty(raw, "failed", {
    get: () => props.tools.filter((tool) => tool.status === "failed").length,
  });
  const toolStatuses = {
    pending: "等待执行",
    running: "执行中",
    completed: "已完成",
    failed: "失败",
    unknown: "结果未知",
    not_applied: "已核对，未生效",
    projecting: "正在处理结果",
    skipped: "已跳过",
  };
  return (
    <>
      {" "}
      <details class="tool-activity" open>
        {" "}
        <summary>
          {" "}
          <span>{props.tools.length} 次工具调用</span>{" "}
          <Show when={state.running}>
            <span class="tool-current">{state.running.call.name} 执行中</span>
          </Show>{" "}
          <Show when={state.failed > 0}>
            <span class="activity-error">{state.failed} 次失败</span>
          </Show>{" "}
        </summary>{" "}
        <ul>
          {" "}
          <For each={props.tools}>
            {(tool) => {
              return (
                <>
                  <li>
                    {" "}
                    <details class="tool-call">
                      {" "}
                      <summary>
                        {" "}
                        <span class="tool-name">{tool.call.name}</span>{" "}
                        <span
                          class={
                            tool.status === "failed" ? "activity-error" : ""
                          }
                        >
                          {toolStatuses[tool.status]}
                        </span>{" "}
                      </summary>{" "}
                      <div class="tool-call-details">
                        {" "}
                        <div>参数</div> <pre>{tool.call.arguments || "—"}</pre>{" "}
                        <div>结果</div> <pre>{tool.result?.slice(0, 4000) || "—"}</pre>{" "}
                        <Show when={tool.result?.length > 4000}><p>仅显示前 4,000 字符，完整结果可在单轮 Inspect 中分页读取。</p></Show>
                      </div>{" "}
                    </details>{" "}
                  </li>
                </>
              );
            }}
          </For>{" "}
        </ul>{" "}
      </details>
    </>
  );
}
