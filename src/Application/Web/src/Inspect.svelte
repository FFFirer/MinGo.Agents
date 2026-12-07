<script>
  import { json } from "./api.js";
  import "./usage.css";
  import { untrack } from "svelte";
  let { target, close } = $props();
  const number = new Intl.NumberFormat("zh-CN");
  const n = value => value == null ? "—" : number.format(value);
  const time = value => value ? new Date(value).toLocaleString("zh-CN") : "—";
  const outcomes = values => Object.entries(values ?? {}).map(([key, value]) => ({
  completed: "成功", failed: "失败", cancelled: "取消", skipped: "跳过", unknown: "结果未知",
  context_limit: "超出上下文预算", paused: "暂停", interrupted: "中断", running: "运行中", pending: "等待"
}[key] ?? key) + " " + n(value)).join(" · ") || "—";
  const checkStatuses = { passed: "通过", failed: "失败", not_executed: "未执行", unknown: "结果未知" };
  const checks = $derived((run?.tools ?? []).filter(tool => ["workspace_check", "workspace_command"].includes(tool.call.name)));
  const outputPages = $derived((run?.tools ?? []).filter(tool => tool.call.name === "workspace_check_output"));

  function resultOf(tool) {
    try { return JSON.parse(tool.result) ?? {}; }
    catch { return {}; }
  }

  function checkStatus(tool, result) {
    if (tool.status === "pending" || tool.status === "skipped") return "未执行";
    if (tool.status === "running") return "执行中";
    if (Object.hasOwn(checkStatuses, result.status)) return checkStatuses[result.status];
    if (Number.isInteger(result.exitCode)) return result.exitCode === 0 ? "通过" : "失败";
    return "结果未知";
  }

  let run = $state.raw(null);
  function setRun(value) { run = typeof value === "function" ? value(run) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  $effect(() => {
    void target.session;
    void target.run;
    return untrack(() => {
    const abort = new AbortController();
    setRun(null);
    setError("");
    json("/sessions/" + encodeURIComponent(target.session) + "/runs/" + encodeURIComponent(target.run), "GET", undefined, abort.signal)
      .then(setRun).catch(error => { if (!abort.signal.aborted) setError(error.message); });
    return () => abort.abort();
  });
  });
</script>

<aside class="usage-inspect" aria-label="单轮检查">
    <header><h2>单轮 Inspect</h2><button onclick={close}>关闭</button></header>
    {#if error}<p role="alert">{error}</p>{:else}{#if !run}<p role="status">加载中…</p>{:else}
      <p>{outcomes({ [run.status]: 1 })} · {time(run.startedAt)}</p>
      {#if run.pauseReason}
        <p>{run.pauseReason === "tool_budget" ? "工具轮数预算已用完" : "运行中断，可从检查点继续"}</p>
      {/if}
      {#if run.tools?.some(tool => tool.status === "unknown")}
        <p>请核对结果未知工具的实际影响。</p>
      {/if}
      <a href={"/sessions/" + target.session}>打开会话</a>
      <section aria-label="构建与测试检查">
        <h3>构建与测试检查</h3>
        {#if checks.length === 0}<p>未执行</p>{/if}
        {#each checks as tool ((tool.sourceModelCallId ?? tool.round) + ":" + tool.call.id)}
          {@const result = resultOf(tool)}
          <details open={target.tool === tool.call.id && target.round === tool.round}>
            <summary>{checkStatus(tool, result)} · {tool.call.id}</summary>
            {#if result.executable}
              <pre>{[result.executable, ...result.arguments].map(arg => JSON.stringify(arg)).join(" ")}</pre>
              <p>工作目录 <code>{result.workingDirectory}</code></p>
            {:else}
              <pre>{tool.call.arguments}</pre>
            {/if}
            <p>退出码 {result.exitCode ?? "—"}</p>
            {#if result.message || tool.status === "failed"}<pre>{result.message ?? tool.result}</pre>{/if}
            {#if result.output}<h4>标准输出</h4><pre>{result.output}</pre>{/if}
            {#if result.error}<h4>标准错误</h4><pre>{result.error}</pre>{/if}
            {#if result.outputDiscarded || result.errorDiscarded}<p>部分输出未保留</p>{/if}
            {#if result.outputId}
              {#each outputPages as page ((page.sourceModelCallId ?? page.round) + ":" + page.call.id)}
                {@const evidence = resultOf(page)}
                {#if evidence.outputId === result.outputId}
                  <details>
                    <summary>{evidence.stream} · 偏移 {evidence.offset} · {page.call.id}</summary>
                    <pre>{evidence.text}</pre>
                  </details>
                {/if}
              {/each}
            {/if}
          </details>
        {/each}
      </section>
      {#if run.projectRuleSource}<p>项目规则 <code>{run.projectRuleSource}</code></p>{/if}
      {#if run.appliedSteering?.length}
        <details><summary>已生效纠偏（{run.appliedSteering.length}）</summary>
          {#each run.appliedSteering as correction}<pre>{correction}</pre>{/each}
        </details>
      {/if}
      <details><summary>用户输入</summary><pre>{run.input}</pre></details>
      {#each run.modelCalls ?? [] as call (call.id)}<section>
        <details open={target.round === call.round}>
          <summary>第 {call.round + 1} 次模型请求 · {call.responseModel ?? call.requestedModel}</summary>
          <p>{time(call.startedAt)} · {outcomes({ [call.status]: 1 })}</p>
          <p>输入 {n(call.usage?.input)} · 输出 {n(call.usage?.output)} · 首个输出 {n(call.firstOutputMs)} ms</p>
          {#if call.contextBudget}
            <p>估算输入 {n(call.contextBudget.estimatedInputTokens)} · 预留输出 {n(call.contextBudget.reservedOutputTokens)} · 上下文窗口 {n(call.contextBudget.windowTokens)} tokens</p>
          {/if}
          {#if call.repeatedToolRound}<p>连续两轮工具操作及结果相同</p>{/if}
          <p>上游请求 {call.upstreamId ?? "—"} · 价目版本 {call.cost?.priceVersion ?? "—"}</p>
          {#if call.replayedToolIds.length > 0}<p>回填工具调用 {call.replayedToolIds.join("、")}</p>{/if}
        </details>
        {#each run.tools.filter(tool => tool.sourceModelCallId === call.id) as tool (tool.call.id)}<details open={target.tool === tool.call.id && target.round === tool.round}>
          <summary>{tool.call.name} · {outcomes({ [tool.status]: 1 })}</summary>
          <p>{time(tool.startedAt)} → {time(tool.endedAt)}</p>
          <h3>参数</h3><pre>{tool.call.arguments}</pre>
          <h3>结果</h3><pre>{tool.result ?? "—"}</pre>
        </details>{/each}
      </section>{/each}
      <details><summary>本轮输出</summary><pre>{run.output ?? "—"}</pre></details>
      {#if run.traceId}<p>Trace ID <code>{run.traceId}</code></p>{/if}
    {/if}{/if}
  </aside>
