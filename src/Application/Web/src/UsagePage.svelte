<script>
  import { json } from "./api.js";
  import { resolvePage, sessionPath, usagePath, usageRunPath } from "./routes.js";
  import "./usage.css";
  import Table from "./Table.svelte";
  import TokenTrend from "./TokenTrend.svelte";
  import Inspect from "./Inspect.svelte";
  import { untrack } from "svelte";
  const number = new Intl.NumberFormat("zh-CN");
  const n = value => value == null ? "—" : number.format(value);
  const time = value => value ? new Date(value).toLocaleString("zh-CN") : "—";
  const dateInput = date => new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
  const cost = values => Object.entries(values ?? {}).map(([currency, amount]) =>
  currency + " " + amount.toLocaleString("zh-CN", { maximumFractionDigits: 9 })).join(" · ") || "—";
  const outcomes = values => Object.entries(values ?? {}).map(([key, value]) => ({
  completed: "成功", failed: "失败", cancelled: "取消", skipped: "跳过", unknown: "结果未知",
  interrupted: "中断", running: "运行中", pending: "等待"
}[key] ?? key) + " " + n(value)).join(" · ") || "—";
  const initial = new URLSearchParams(location.search);
  let filters = $state.raw({
    from: initial.get("from") ?? dateInput(new Date(Date.now() - 7 * 86400000)),
    to: initial.get("to") ?? dateInput(new Date(Math.ceil(Date.now() / 60000) * 60000)),
    model: initial.get("model") ?? "", sessionId: initial.get("sessionId") ?? "", provider: initial.get("provider") ?? "",
    bucket: initial.get("bucket") ?? "day"
  });
  function setFilters(value) { filters = typeof value === "function" ? value(filters) : value; }
  const initialTab = initial.get("view");
  let tab = $state.raw(initialTab === "tasks" ? "sessions" : initialTab ?? "tokens");
  function setTab(value) { tab = typeof value === "function" ? value(tab) : value; }
  let offset = $state.raw(0);
  function setOffset(value) { offset = typeof value === "function" ? value(offset) : value; }
  let data = $state.raw(null);
  function setData(value) { data = typeof value === "function" ? value(data) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  function readTarget() {
    const query = new URLSearchParams(location.search);
    const route = resolvePage(location.pathname).target;
    const legacy = query.has("run") && query.has("session")
      ? { session: query.get("session"), run: query.get("run") } : null;
    const selection = route ?? legacy;
    return selection && {
      ...selection,
      round: query.has("round") ? Number(query.get("round")) : undefined,
      tool: query.get("tool") ?? undefined
    };
  }

  let target = $state.raw(readTarget());

  function usageUrl(selection) {
    const query = new URLSearchParams(filters);
    query.set("view", tab);
    if (selection?.round !== undefined) query.set("round", selection.round);
    if (selection?.tool) query.set("tool", selection.tool);
    const path = selection ? usageRunPath(selection.session, selection.run) : usagePath;
    return path + "?" + query;
  }

  function setTarget(selection) {
    target = selection;
    history.pushState(null, "", usageUrl(selection));
  }

  $effect(() => {
    history.replaceState(null, "", usageUrl(target));
  });
  $effect(() => {
    void filters;
    void offset;
    return untrack(() => {
    const abort = new AbortController();
    setError("");
    setData(null);
    const start = new Date(filters.from);
    const end = new Date(filters.to);
    if (!(start < end)) {
      setError("请选择有效的起止时间。");
      return;
    }
    const query = new URLSearchParams({
      ...filters, from: start.toISOString(), to: end.toISOString(), offset,
      timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone
    });
    if (!filters.sessionId) query.delete("sessionId");
    json("/usage?" + query, "GET", undefined, abort.signal).then(result => { if (!abort.signal.aborted) setData(result); })
      .catch(error => { if (!abort.signal.aborted) setError(error.message); });
    return () => abort.abort();
  });
  });
  const filter = values => { setFilters(previous => ({ ...previous, ...values })); setOffset(0); };
  const range = hours => {
    const end = Math.ceil(Date.now() / 60000) * 60000;
    filter({ from: dateInput(new Date(end - hours * 3600000)), to: dateInput(new Date(end)),
      bucket: hours <= 24 ? "hour" : hours >= 720 ? "week" : "day" });
  };
  const inspect = (row, round, tool) => ({ inspect: { session: row.sessionId, run: row.runId, round, tool } });
  const summary = $derived(data?.summary);
  const groups = $derived(tab === "sessions"
    ? data?.sessions.map(row => ({ ...row, key: row.id, label: row.title || row.id, select: { sessionId: row.id } }))
    : data?.models.map(row => ({ ...row, key: row.provider + "/" + row.model,
      label: row.model + " · " + row.provider, select: { model: row.model, provider: row.provider } })));
  const count = $derived(tab === "tools" ? data?.toolCount : data?.callCount);
  const sessionTitles = $derived(new Map(data?.sessions.map(row => [row.id, row.title])));
  const sessionLink = id => ({
    href: sessionPath(id),
    label: sessionTitles.get(id) || id
  });
  let { navigationToggle } = $props();
</script>

<svelte:window onpopstate={() => { target = readTarget(); }} />

<main class="usage-page">
    <div class="page-title">{@render navigationToggle?.()}<h1>用量分析</h1></div>
    <div class="usage-controls">
      {#each [["24 小时", 24], ["7 天", 168], ["30 天", 720], ["90 天", 2160]] as [label, hours] (hours)}<button onclick={() => range(hours)}>{label}</button>{/each}
    </div>
    <div class="usage-controls">
      <label>开始<input type="datetime-local" value={filters.from} oninput={event => filter({ from: event.currentTarget.value })} /></label>
      <label>结束<input type="datetime-local" value={filters.to} oninput={event => filter({ to: event.currentTarget.value })} /></label>
      <label>时间粒度<select value={filters.bucket} onchange={event => filter({ bucket: event.currentTarget.value })}>
        <option value="hour">小时</option><option value="day">日</option><option value="week">周</option>
      </select></label>
      <label>模型<input value={filters.model} onchange={event => filter({ model: event.currentTarget.value })} /></label>
      <label>提供商<input value={filters.provider} onchange={event => filter({ provider: event.currentTarget.value })} /></label>
      {#if filters.sessionId}<button onclick={() => filter({ sessionId: "" })}>
        清除会话筛选（{sessionTitles.get(filters.sessionId) || filters.sessionId}）
      </button>{/if}
    </div>
    <nav class="usage-controls" aria-label="分析视图">
      {#each [["tokens", "Token"], ["cost", "费用"], ["sessions", "会话汇总"], ["tools", "工具"]] as [id, label] (id)}<button aria-pressed={tab === id} onclick={() => { setTab(id); setOffset(0); }}>{label}</button>{/each}
    </nav>
    {#if error}<p role="alert">{error}</p>{:else}{#if !data}<p role="status">加载中…</p>{:else}
      <div class="usage-stats">
        {#each [
          ["输入 Token", n(summary.input)], ["输出 Token", n(summary.output)],
          ["估算费用", cost(summary.cost)], ["模型请求", n(summary.requests)],
          ["用量不全", n(summary.incomplete)], ["未计价", n(summary.unpriced)],
          ["缓存读取 / 写入", n(summary.cacheRead) + " / " + n(summary.cacheWrite)],
          ["缓存命中率", summary.cacheHitRate == null ? "—" : n(100 * summary.cacheHitRate) + "% · " + n(summary.cacheSamples) + " 个样本"],
          ["推理 Token", n(summary.reasoning)], ["工具记录", n(data.toolCount)]
        ] as [label, value] (label)}<div><span>{label}</span><strong>{value}</strong></div>{/each}
      </div>
      {#if tab === "tools"}
        <h2>按工具</h2>
        <Table onInspect={setTarget} onFilter={filter} headers={["工具", "提出", "执行", "结果", "P50 / P95 毫秒"]} rows={data.tools.map(row => ({
          id: row.name, cells: [row.name, n(row.proposed), n(row.executed), outcomes(row.outcomes),
            n(row.p50Ms) + " / " + n(row.p95Ms)]
        }))} />
      {:else}
        <h2>Token 时间趋势</h2>
        <TokenTrend rows={data.trend} />
        <details>
          <summary>查看趋势数据</summary>
          <Table onInspect={setTarget} onFilter={filter} headers={["时间", "输入", "输出", "估算费用", "请求"]} rows={data.trend.map(row => ({
            id: row.key, cells: [row.key, n(row.usage.input), n(row.usage.output), cost(row.usage.cost), n(row.usage.requests)]
          }))} />
        </details>
        <h2>{tab === "sessions" ? "按会话" : "按模型"}</h2>
        <Table onInspect={setTarget} onFilter={filter} headers={[tab === "sessions" ? "会话" : "模型", "输入", "输出", "估算费用", "轮次", "请求", "结果"]} rows={groups.sort((a, b) => b.usage.input + b.usage.output - a.usage.input - a.usage.output).map(row => ({
            id: row.key, cells: [{ group: row, session: tab === "sessions" ? sessionLink(row.id) : null }, n(row.usage.input),
              n(row.usage.output), cost(row.usage.cost), n(row.usage.runs), n(row.usage.requests), outcomes(row.usage.outcomes)]
          }))} />
      {/if}
      <h2>{tab === "tools" ? "工具明细" : "模型请求明细"}</h2>
      {#if tab === "tools"}<Table onInspect={setTarget} onFilter={filter} headers={["开始", "工具", "会话", "结果", "详情"]} rows={data.executions.map(row => ({
        id: row.runId + "/" + row.round + "/" + row.id, cells: [time(row.startedAt), row.name,
          sessionLink(row.sessionId), outcomes({ [row.status]: 1 }), inspect(row, row.round, row.id)]
      }))} />{:else}<Table onInspect={setTarget} onFilter={filter} headers={["开始", "模型", "会话", "输入 / 输出", "估算费用", "结果", "详情"]} rows={data.calls.map(row => ({
        id: row.call.id, cells: [time(row.call.startedAt), row.call.responseModel ?? row.call.requestedModel,
          sessionLink(row.sessionId), n(row.call.usage?.input) + " / " + n(row.call.usage?.output),
          row.call.cost ? cost({ [row.call.cost.currency]: row.call.cost.amount }) : "未计价",
          outcomes({ [row.call.status]: 1 }), inspect(row, row.call.round)]
      }))} />{/if}
      {#if count > 100}<div class="usage-controls">
        <button disabled={offset === 0} onclick={() => setOffset(offset - 100)}>上一页</button>
        <span>{offset + 1}–{Math.min(offset + 100, count)} / {count}</span>
        <button disabled={offset + 100 >= count} onclick={() => setOffset(offset + 100)}>下一页</button>
      </div>{/if}
    {/if}{/if}
    {#if target}<Inspect target={target} close={() => setTarget(null)} />{/if}
  </main>
