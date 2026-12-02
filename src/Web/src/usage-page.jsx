import { useEffect, useState } from "preact/hooks";
import { json } from "./api.js";
import { sessionPath, usagePath } from "./routes.js";
import "./usage.css";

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

function Table({ headers, rows }) {
  return rows.length ? <div class="usage-table"><table><thead><tr>
    {headers.map(label => <th key={label} scope="col">{label}</th>)}
  </tr></thead><tbody>{rows.map(({ id, cells }) => <tr key={id}>
    {cells.map((cell, index) => <td key={index}>{cell}</td>)}
  </tr>)}</tbody></table></div> : <p>当前条件下没有记录。</p>;
}

function Inspect({ target, close }) {
  const [run, setRun] = useState(null);
  const [error, setError] = useState("");
  useEffect(() => {
    const abort = new AbortController();
    setRun(null);
    setError("");
    json("/sessions/" + target.session + "/runs/" + target.run, "GET", undefined, abort.signal)
      .then(setRun).catch(error => { if (!abort.signal.aborted) setError(error.message); });
    return () => abort.abort();
  }, [target.session, target.run]);

  return <aside class="usage-inspect" aria-label="单轮检查">
    <header><h2>单轮 Inspect</h2><button onClick={close}>关闭</button></header>
    {error ? <p role="alert">{error}</p> : !run ? <p role="status">加载中…</p> : <>
      <p>{outcomes({ [run.status]: 1 })} · {time(run.startedAt)}</p>
      <a href={"/sessions/" + target.session}>打开会话</a>
      <details><summary>用户输入</summary><pre>{run.input}</pre></details>
      {(run.modelCalls ?? []).map(call => <section key={call.id}>
        <details open={target.round === call.round}>
          <summary>第 {call.round + 1} 次模型请求 · {call.responseModel ?? call.requestedModel}</summary>
          <p>{time(call.startedAt)} · {outcomes({ [call.status]: 1 })}</p>
          <p>输入 {n(call.usage?.input)} · 输出 {n(call.usage?.output)} · 首个输出 {n(call.firstOutputMs)} ms</p>
          <p>上游请求 {call.upstreamId ?? "—"} · 价目版本 {call.cost?.priceVersion ?? "—"}</p>
          {call.replayedToolIds.length > 0 && <p>回填工具调用 {call.replayedToolIds.join("、")}</p>}
        </details>
        {run.tools.filter(tool => tool.sourceModelCallId === call.id).map(tool => <details
          key={tool.call.id} open={target.tool === tool.call.id && target.round === tool.round}>
          <summary>{tool.call.name} · {outcomes({ [tool.status]: 1 })}</summary>
          <p>{time(tool.startedAt)} → {time(tool.endedAt)}</p>
          <h3>参数</h3><pre>{tool.call.arguments}</pre>
          <h3>结果</h3><pre>{tool.result ?? "—"}</pre>
        </details>)}
      </section>)}
      <details><summary>本轮输出</summary><pre>{run.output ?? "—"}</pre></details>
      {run.traceId && <p>Trace ID <code>{run.traceId}</code></p>}
    </>}
  </aside>;
}

function TokenTrend({ rows }) {
  if (!rows.length) return <p>当前时间范围内没有模型请求。</p>;
  const max = rows.reduce((peak, { usage }) => Math.max(peak, usage.input + usage.output), 1);
  return <figure class="usage-trend">
    <figcaption><span class="trend-input">输入 Token</span><span class="trend-output">输出 Token</span></figcaption>
    <div class="trend-scroll">
      <ol class="trend-bars" aria-label="按时间分组的 Token 用量">
        {rows.map(({ key, usage }) => <li key={key}>
          <div class="trend-track" tabIndex={0} role="img" aria-label={`${key}，输入 ${n(usage.input)}，输出 ${n(usage.output)}`}>
            <div class="trend-input" style={{ height: `${100 * usage.input / max}%` }} />
            <div class="trend-output" style={{ height: `${100 * usage.output / max}%` }} />
            <span class="trend-value">{n(usage.input)} / {n(usage.output)}</span>
          </div>
          <small>{key}</small>
        </li>)}
      </ol>
    </div>
  </figure>;
}

export function UsagePage() {
  const initial = new URLSearchParams(location.search);
  const [filters, setFilters] = useState(() => ({
    from: initial.get("from") ?? dateInput(new Date(Date.now() - 7 * 86400000)),
    to: initial.get("to") ?? dateInput(new Date(Math.ceil(Date.now() / 60000) * 60000)),
    model: initial.get("model") ?? "", sessionId: initial.get("sessionId") ?? "", provider: initial.get("provider") ?? "",
    bucket: initial.get("bucket") ?? "day"
  }));
  const initialTab = initial.get("view");
  const [tab, setTab] = useState(initialTab === "tasks" ? "sessions" : initialTab ?? "tokens");
  const [offset, setOffset] = useState(0);
  const [data, setData] = useState(null);
  const [error, setError] = useState("");
  const [target, setTarget] = useState(() => initial.has("run") && initial.has("session")
    ? { session: initial.get("session"), run: initial.get("run") } : null);

  useEffect(() => {
    const query = new URLSearchParams(filters);
    query.set("view", tab);
    if (target) {
      query.set("session", target.session);
      query.set("run", target.run);
    }
    history.replaceState(null, "", usagePath + "?" + query);
  }, [filters, tab, target]);

  useEffect(() => {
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
  }, [filters, offset]);

  const filter = values => { setFilters(previous => ({ ...previous, ...values })); setOffset(0); };
  const range = hours => {
    const end = Math.ceil(Date.now() / 60000) * 60000;
    filter({ from: dateInput(new Date(end - hours * 3600000)), to: dateInput(new Date(end)),
      bucket: hours <= 24 ? "hour" : hours >= 720 ? "week" : "day" });
  };
  const inspect = (row, round, tool) => <button onClick={() => setTarget({
    session: row.sessionId, run: row.runId, round, tool
  })}>Inspect</button>;
  const summary = data?.summary;
  const groups = tab === "sessions"
    ? data?.sessions.map(row => ({ ...row, key: row.id, label: row.title || row.id, select: { sessionId: row.id } }))
    : data?.models.map(row => ({ ...row, key: row.provider + "/" + row.model,
      label: row.model + " · " + row.provider, select: { model: row.model, provider: row.provider } }));
  const count = tab === "tools" ? data?.toolCount : data?.callCount;
  const sessionTitles = new Map(data?.sessions.map(row => [row.id, row.title]));
  const sessionLink = id => <a href={sessionPath(id)}>{sessionTitles.get(id) || id}</a>;

  return <main class="usage-page">
    <h1>用量分析</h1>
    <div class="usage-controls">
      {[["24 小时", 24], ["7 天", 168], ["30 天", 720], ["90 天", 2160]].map(([label, hours]) =>
        <button key={hours} onClick={() => range(hours)}>{label}</button>)}
    </div>
    <div class="usage-controls">
      <label>开始<input type="datetime-local" value={filters.from} onInput={event => filter({ from: event.currentTarget.value })} /></label>
      <label>结束<input type="datetime-local" value={filters.to} onInput={event => filter({ to: event.currentTarget.value })} /></label>
      <label>时间粒度<select value={filters.bucket} onChange={event => filter({ bucket: event.currentTarget.value })}>
        <option value="hour">小时</option><option value="day">日</option><option value="week">周</option>
      </select></label>
      <label>模型<input value={filters.model} onChange={event => filter({ model: event.currentTarget.value })} /></label>
      <label>提供商<input value={filters.provider} onChange={event => filter({ provider: event.currentTarget.value })} /></label>
      {filters.sessionId && <button onClick={() => filter({ sessionId: "" })}>
        清除会话筛选（{sessionTitles.get(filters.sessionId) || filters.sessionId}）
      </button>}
    </div>
    <nav class="usage-controls" aria-label="分析视图">
      {[["tokens", "Token"], ["cost", "费用"], ["sessions", "会话汇总"], ["tools", "工具"]].map(([id, label]) =>
        <button key={id} aria-pressed={tab === id} onClick={() => { setTab(id); setOffset(0); }}>{label}</button>)}
    </nav>
    {error ? <p role="alert">{error}</p> : !data ? <p role="status">加载中…</p> : <>
      <div class="usage-stats">
        {[
          ["输入 Token", n(summary.input)], ["输出 Token", n(summary.output)],
          ["估算费用", cost(summary.cost)], ["模型请求", n(summary.requests)],
          ["用量不全", n(summary.incomplete)], ["未计价", n(summary.unpriced)],
          ["缓存读取 / 写入", n(summary.cacheRead) + " / " + n(summary.cacheWrite)],
          ["缓存命中率", summary.cacheHitRate == null ? "—" : n(100 * summary.cacheHitRate) + "% · " + n(summary.cacheSamples) + " 个样本"],
          ["推理 Token", n(summary.reasoning)], ["工具记录", n(data.toolCount)]
        ].map(([label, value]) => <div key={label}><span>{label}</span><strong>{value}</strong></div>)}
      </div>
      {tab === "tools" ? <>
        <h2>按工具</h2>
        <Table headers={["工具", "提出", "执行", "结果", "P50 / P95 毫秒"]} rows={data.tools.map(row => ({
          id: row.name, cells: [row.name, n(row.proposed), n(row.executed), outcomes(row.outcomes),
            n(row.p50Ms) + " / " + n(row.p95Ms)]
        }))} />
      </> : <>
        <h2>Token 时间趋势</h2>
        <TokenTrend rows={data.trend} />
        <details>
          <summary>查看趋势数据</summary>
          <Table headers={["时间", "输入", "输出", "估算费用", "请求"]} rows={data.trend.map(row => ({
            id: row.key, cells: [row.key, n(row.usage.input), n(row.usage.output), cost(row.usage.cost), n(row.usage.requests)]
          }))} />
        </details>
        <h2>{tab === "sessions" ? "按会话" : "按模型"}</h2>
        <Table headers={[tab === "sessions" ? "会话" : "模型", "输入", "输出", "估算费用", "轮次", "请求", "结果"]}
          rows={groups.sort((a, b) => b.usage.input + b.usage.output - a.usage.input - a.usage.output).map(row => ({
            id: row.key, cells: [<span class="usage-group">
              {tab === "sessions" && sessionLink(row.id)}
              <button onClick={() => filter(row.select)}>{tab === "sessions" ? "筛选" : row.label}</button>
            </span>, n(row.usage.input),
              n(row.usage.output), cost(row.usage.cost), n(row.usage.runs), n(row.usage.requests), outcomes(row.usage.outcomes)]
          }))} />
      </>}
      <h2>{tab === "tools" ? "工具明细" : "模型请求明细"}</h2>
      {tab === "tools" ? <Table headers={["开始", "工具", "会话", "结果", "详情"]} rows={data.executions.map(row => ({
        id: row.runId + "/" + row.round + "/" + row.id, cells: [time(row.startedAt), row.name,
          sessionLink(row.sessionId), outcomes({ [row.status]: 1 }), inspect(row, row.round, row.id)]
      }))} /> : <Table headers={["开始", "模型", "会话", "输入 / 输出", "估算费用", "结果", "详情"]} rows={data.calls.map(row => ({
        id: row.call.id, cells: [time(row.call.startedAt), row.call.responseModel ?? row.call.requestedModel,
          sessionLink(row.sessionId), n(row.call.usage?.input) + " / " + n(row.call.usage?.output),
          row.call.cost ? cost({ [row.call.cost.currency]: row.call.cost.amount }) : "未计价",
          outcomes({ [row.call.status]: 1 }), inspect(row, row.call.round)]
      }))} />}
      {count > 100 && <div class="usage-controls">
        <button disabled={offset === 0} onClick={() => setOffset(offset - 100)}>上一页</button>
        <span>{offset + 1}–{Math.min(offset + 100, count)} / {count}</span>
        <button disabled={offset + 100 >= count} onClick={() => setOffset(offset + 100)}>下一页</button>
      </div>}
    </>}
    {target && <Inspect target={target} close={() => setTarget(null)} />}
  </main>;
}
