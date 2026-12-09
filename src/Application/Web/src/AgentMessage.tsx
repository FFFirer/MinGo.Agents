import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import MarkdownMessage from "./MarkdownMessage.tsx";
import ToolActivity from "./ToolActivity.tsx";
export default function AgentMessage(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const runStatuses = {
    running: "正在生成…",
    stopping: "正在停止…",
    failed: "生成失败",
    interrupted: "生成中断",
    cancelled: "生成已取消",
    stopped: "已停止生成",
  };
  return (
    <>
      {" "}
      <Show
        when={props.role === "user"}
        fallback={
          <>
            <article class="message assistant" aria-label="Agent">
              {" "}
              <Show when={props.tools.length > 0}>
                <ToolActivity tools={props.tools}></ToolActivity>
              </Show>{" "}
              <Show when={props.text}>
                <MarkdownMessage text={props.text}></MarkdownMessage>
              </Show>{" "}
              <Show when={runStatuses[props.status]}>
                <div class={`run-status run-${props.status}`} role="status">
                  {" "}
                  <span class="run-indicator" aria-hidden="true"></span>{" "}
                  <span>
                    {props.status === "running" && props.stageName
                      ? "正在" + props.stageName + "…"
                      : runStatuses[props.status]}
                  </span>{" "}
                </div>
              </Show>{" "}
              <Show when={props.error}>
                <details class="run-error">
                  {" "}
                  <summary>查看错误详情</summary> <div>{props.error}</div>{" "}
                </details>
              </Show>{" "}
            </article>
          </>
        }
      >
        <article class="message user" aria-label="你">
          {props.text}
          <For each={props.attachments ?? []}>{(file: any) => <p>附件：{file.name} · {file.mediaType}</p>}</For>
        </article>
      </Show>
    </>
  );
}
