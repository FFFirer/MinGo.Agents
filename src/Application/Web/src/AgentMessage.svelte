<script>
  import MarkdownMessage from "./MarkdownMessage.svelte";
  import ToolActivity from "./ToolActivity.svelte";
  let { role, text, tools, status, error, stageName } = $props();

  const runStatuses = {
  running: "正在生成…",
  stopping: "正在停止…",
  failed: "生成失败",
  interrupted: "生成中断",
  cancelled: "生成已取消",
  stopped: "已停止生成"
};
</script>

{#if role === "user"}<article class="message user" aria-label="你">{text}</article>{:else}<article class="message assistant" aria-label="Agent">
    {#if tools.length > 0}<ToolActivity tools={tools} />{/if}
    {#if text}<MarkdownMessage text={text} />{/if}
    {#if runStatuses[status]}<div class={`run-status run-${status}`} role="status">
      <span class="run-indicator" aria-hidden="true"></span>
      <span>{status === "running" && stageName ? "正在" + stageName + "…" : runStatuses[status]}</span>
    </div>{/if}
    {#if error}<details class="run-error">
      <summary>查看错误详情</summary>
      <div>{error}</div>
    </details>{/if}
  </article>{/if}
