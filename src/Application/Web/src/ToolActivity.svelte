<script>

  let { tools } = $props();
  const running = $derived(tools.find(tool => tool.status === "running"));
  const failed = $derived(tools.filter(tool => tool.status === "failed").length);
  const toolStatuses = {
  pending: "等待执行",
  running: "执行中",
  completed: "已完成",
  failed: "失败",
  unknown: "结果未知",
  skipped: "已跳过"
};
</script>

<details class="tool-activity" open>
    <summary>
      <span>{tools.length} 次工具调用</span>
      {#if running}<span class="tool-current">{running.call.name} 执行中</span>{/if}
      {#if failed > 0}<span class="activity-error">{failed} 次失败</span>{/if}
    </summary>
    <ul>
      {#each tools as tool ((tool.sourceModelCallId ?? tool.round) + ":" + tool.call.id)}<li>
        <details class="tool-call">
          <summary>
            <span class="tool-name">{tool.call.name}</span>
            <span class={tool.status === "failed" ? "activity-error" : ""}>{toolStatuses[tool.status]}</span>
          </summary>
          <div class="tool-call-details">
            <div>参数</div>
            <pre>{tool.call.arguments || "—"}</pre>
            <div>结果</div>
            <pre>{tool.result || "—"}</pre>
          </div>
        </details>
      </li>{/each}
    </ul>
  </details>
