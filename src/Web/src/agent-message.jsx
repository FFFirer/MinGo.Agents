import MarkdownIt from "markdown-it";
import { useMemo } from "preact/hooks";

const markdown = new MarkdownIt({ html: false });

const toolStatuses = {
  pending: "等待执行",
  running: "执行中",
  completed: "已完成",
  failed: "失败",
  unknown: "结果未知",
  skipped: "已跳过"
};

const runStatuses = {
  running: "正在生成…",
  stopping: "正在停止…",
  failed: "生成失败",
  interrupted: "生成中断",
  cancelled: "生成已取消",
  stopped: "已停止生成"
};

function MarkdownMessage({ text }) {
  const html = useMemo(() => markdown.render(text), [text]);
  return <div class="message-markdown" dangerouslySetInnerHTML={{ __html: html }} />;
}

function ToolActivity({ tools }) {
  const running = tools.find(tool => tool.status === "running");
  const failed = tools.filter(tool => tool.status === "failed").length;
  return <details class="tool-activity">
    <summary>
      <span>{tools.length} 次工具调用</span>
      {running && <span class="tool-current">{running.call.name} 执行中</span>}
      {failed > 0 && <span class="activity-error">{failed} 次失败</span>}
    </summary>
    <ul>
      {tools.map(tool => <li key={(tool.sourceModelCallId ?? tool.round) + ":" + tool.call.id}>
        <span class="tool-name">{tool.call.name}</span>
        <span class={tool.status === "failed" ? "activity-error" : ""}>{toolStatuses[tool.status]}</span>
        {tool.result && <pre>{tool.result}</pre>}
      </li>)}
    </ul>
  </details>;
}

export function AgentMessage({ role, text, tools, status, error, stageName }) {
  if (role === "user") return <article class="message user" aria-label="你">{text}</article>;
  return <article class="message assistant" aria-label="Agent">
    {tools.length > 0 && <ToolActivity tools={tools} />}
    {text && <MarkdownMessage text={text} />}
    {runStatuses[status] && <div class={`run-status run-${status}`} role="status">
      <span class="run-indicator" aria-hidden="true" />
      <span>{status === "running" && stageName ? "正在" + stageName + "…" : runStatuses[status]}</span>
    </div>}
    {error && <details class="run-error">
      <summary>查看错误详情</summary>
      <div>{error}</div>
    </details>}
  </article>;
}
