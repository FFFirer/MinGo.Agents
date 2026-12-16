import { Show, For } from "solid-js";

import MarkdownMessage from "./MarkdownMessage.tsx";
import ToolActivity from "./ToolActivity.tsx";
import Button from "./Button.tsx";
import { skillSources } from "./skills.ts";
import type { Message, Tool } from "./types.ts";

export default function AgentMessage(props: Message & { tools: Tool[] }) {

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
              <Show when={props.skill ?? props.selectedSkill}>{(skill) => (
                <p class="message-skill">
                  {props.skill ? "手动加载技能" : props.skillLoadFailed ? "技能加载失败" :
                    props.status === "failed" ? "技能加载未确认" : "已选择技能"}
                  {" · "}{skill().name}{" · "}{skillSources[skill().source]}{" · "}
                  <code title={skill().digest}>{skill().digest.slice(0, 8)}</code>
                </p>
              )}</Show>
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
              <Show when={props.retrySkill}>
                <Button type="button" disabled={props.retryDisabled} onClick={() => props.retrySkill?.()}>
                  重试技能轮次
                </Button>
              </Show>
            </article>
          </>
        }
      >
        <article class="message user" aria-label="你">
          {props.text}
          <For each={props.attachments ?? []}>{(file) => <p>附件：{file.name} · {file.mediaType}</p>}</For>
        </article>
      </Show>
    </>
  );
}
