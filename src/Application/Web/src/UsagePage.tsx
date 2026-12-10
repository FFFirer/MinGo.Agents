import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { json } from "./api.ts";
import { resolvePage, sessionPath, usagePath, usageRunPath } from "./routes.ts";
import "./usage.css";
import Table from "./Table.tsx";
import TokenTrend from "./TokenTrend.tsx";
import Inspect from "./Inspect.tsx";
import { untrack } from "solid-js";
export default function UsagePage(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const number = new Intl.NumberFormat("zh-CN");
  const n = (value) => (value == null ? "—" : number.format(value));
  const time = (value) =>
    value ? new Date(value).toLocaleString("zh-CN") : "—";
  const dateInput = (date) =>
    new Date(date.getTime() - date.getTimezoneOffset() * 60000)
      .toISOString()
      .slice(0, 16);
  const cost = (values: Record<string, number>) =>
    Object.entries(values ?? {})
      .map(
        ([currency, amount]) =>
          currency +
          " " +
          amount.toLocaleString("zh-CN", {
            maximumFractionDigits: 9,
          }),
      )
      .join(" · ") || "—";
  const outcomes = (values) =>
    Object.entries(values ?? {})
      .map(
        ([key, value]) =>
          (({
            completed: "成功",
            failed: "失败",
            cancelled: "取消",
            skipped: "跳过",
            unknown: "结果未知",
            needs_reconciliation: "待核对",
            not_applied: "已核对，未生效",
            interrupted: "中断",
            running: "运行中",
            pending: "等待",
          })[key] ?? key) +
          " " +
          n(value),
      )
      .join(" · ") || "—";
  const initial = new URLSearchParams(location.search);
  state.filters = {
    from: initial.get("from") ?? dateInput(new Date(Date.now() - 7 * 86400000)),
    to:
      initial.get("to") ??
      dateInput(new Date(Math.ceil(Date.now() / 60000) * 60000)),
    model: initial.get("model") ?? "",
    sessionId: initial.get("sessionId") ?? "",
    provider: initial.get("provider") ?? "",
    bucket: initial.get("bucket") ?? "day",
  };
  function setFilters(value) {
    state.filters = typeof value === "function" ? value(state.filters) : value;
  }
  const initialTab = initial.get("view");
  state.tab = initialTab === "tasks" ? "sessions" : (initialTab ?? "tokens");
  function setTab(value) {
    state.tab = typeof value === "function" ? value(state.tab) : value;
  }
  state.offset = 0;
  function setOffset(value) {
    state.offset = typeof value === "function" ? value(state.offset) : value;
  }
  state.data = null;
  function setData(value) {
    state.data = typeof value === "function" ? value(state.data) : value;
  }
  state.error = "";
  function setError(value) {
    state.error = typeof value === "function" ? value(state.error) : value;
  }
  function readTarget() {
    const query = new URLSearchParams(location.search);
    const route = resolvePage(location.pathname).target;
    const legacy =
      query.has("run") && query.has("session")
        ? {
            session: query.get("session"),
            run: query.get("run"),
          }
        : null;
    const selection = route ?? legacy;
    return (
      selection && {
        ...selection,
        round: query.has("round") ? Number(query.get("round")) : undefined,
        tool: query.get("tool") ?? undefined,
      }
    );
  }
  state.target = readTarget();
  function usageUrl(selection) {
    const query = new URLSearchParams(state.filters);
    query.set("view", state.tab);
    if (selection?.round !== undefined) query.set("round", selection.round);
    if (selection?.tool) query.set("tool", selection.tool);
    const path = selection
      ? usageRunPath(selection.session, selection.run)
      : usagePath;
    return path + "?" + query;
  }
  function setTarget(selection) {
    state.target = selection;
    history.pushState(null, "", usageUrl(selection));
  }
  effect(() => {
    history.replaceState(null, "", usageUrl(state.target));
  });
  effect(() => {
    void state.filters;
    void state.offset;
    return untrack(() => {
      const abort = new AbortController();
      setError("");
      setData(null);
      const start = new Date(state.filters.from);
      const end = new Date(state.filters.to);
      if (!(start < end)) {
        setError("请选择有效的起止时间。");
        return;
      }
      const query = new URLSearchParams({
        ...state.filters,
        from: start.toISOString(),
        to: end.toISOString(),
        offset: state.offset,
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
      });
      if (!state.filters.sessionId) query.delete("sessionId");
      json("/usage?" + query, "GET", undefined, abort.signal)
        .then((result) => {
          if (!abort.signal.aborted) setData(result);
        })
        .catch((error) => {
          if (!abort.signal.aborted) setError(error.message);
        });
      return () => abort.abort();
    });
  });
  const filter = (values) => {
    setFilters((previous) => ({
      ...previous,
      ...values,
    }));
    setOffset(0);
  };
  const range = (hours) => {
    const end = Math.ceil(Date.now() / 60000) * 60000;
    filter({
      from: dateInput(new Date(end - hours * 3600000)),
      to: dateInput(new Date(end)),
      bucket: hours <= 24 ? "hour" : hours >= 720 ? "week" : "day",
    });
  };
  const inspect = (row, round, tool = undefined) => ({
    inspect: {
      session: row.sessionId,
      run: row.runId,
      round,
      tool,
    },
  });
  Object.defineProperty(raw, "summary", {
    get: () => state.data?.summary,
  });
  Object.defineProperty(raw, "groups", {
    get: () =>
      state.tab === "sessions"
        ? state.data?.sessions.map((row) => ({
            ...row,
            key: row.id,
            label: row.title || row.id,
            select: {
              sessionId: row.id,
            },
          }))
        : state.data?.models.map((row) => ({
            ...row,
            key: row.provider + "/" + row.model,
            label: row.model + " · " + row.provider,
            select: {
              model: row.model,
              provider: row.provider,
            },
          })),
  });
  Object.defineProperty(raw, "count", {
    get: () =>
      state.tab === "tools" ? state.data?.toolCount : state.data?.callCount,
  });
  Object.defineProperty(raw, "sessionTitles", {
    get: () => new Map(state.data?.sessions.map((row) => [row.id, row.title])),
  });
  const sessionLink = (id) => ({
    href: sessionPath(id),
    label: state.sessionTitles.get(id) || id,
  });
  return (
    <>
      {(() => {
        createEffect(() => {
          const handler = () => {
            state.target = readTarget();
          };
          window.addEventListener("popstate", handler);
          onCleanup(() => window.removeEventListener("popstate", handler));
        });
        return null;
      })()}

      <main class="usage-page">
        {" "}
        <div class="page-title">
          {props.navigationToggle?.()}
          <h1>用量分析</h1>
        </div>{" "}
        <div class="usage-controls">
          {" "}
          <For
            each={[
              ["24 小时", 24],
              ["7 天", 168],
              ["30 天", 720],
              ["90 天", 2160],
            ]}
          >
            {([label, hours]) => {
              return (
                <>
                  <Button onClick={() => range(hours)}>{label}</Button>
                </>
              );
            }}
          </For>{" "}
        </div>{" "}
        <div class="usage-controls">
          {" "}
          <label>
            开始
            <input
              type="datetime-local"
              value={state.filters.from}
              onInput={(event) =>
                filter({
                  from: event.currentTarget.value,
                })
              }
            />
          </label>{" "}
          <label>
            结束
            <input
              type="datetime-local"
              value={state.filters.to}
              onInput={(event) =>
                filter({
                  to: event.currentTarget.value,
                })
              }
            />
          </label>{" "}
          <label>
            时间粒度
            <select
              value={state.filters.bucket}
              onChange={(event) =>
                filter({
                  bucket: event.currentTarget.value,
                })
              }
            >
              {" "}
              <option value="hour">小时</option>
              <option value="day">日</option>
              <option value="week">周</option>{" "}
            </select>
          </label>{" "}
          <label>
            模型
            <input
              value={state.filters.model}
              onChange={(event) =>
                filter({
                  model: event.currentTarget.value,
                })
              }
            />
          </label>{" "}
          <label>
            提供商
            <input
              value={state.filters.provider}
              onChange={(event) =>
                filter({
                  provider: event.currentTarget.value,
                })
              }
            />
          </label>{" "}
          <Show when={state.filters.sessionId}>
            <Button
              onClick={() =>
                filter({
                  sessionId: "",
                })
              }
            >
              清除会话筛选（
              {state.sessionTitles.get(state.filters.sessionId) ||
                state.filters.sessionId}
              ）
            </Button>
          </Show>{" "}
        </div>{" "}
        <nav class="usage-controls" aria-label="分析视图">
          {" "}
          <For
            each={[
              ["tokens", "Token"],
              ["cost", "费用"],
              ["sessions", "会话汇总"],
              ["tools", "工具"],
            ]}
          >
            {([id, label]) => {
              return (
                <>
                  <Button
                    aria-pressed={state.tab === id}
                    onClick={() => {
                      setTab(id);
                      setOffset(0);
                    }}
                  >
                    {label}
                  </Button>
                </>
              );
            }}
          </For>{" "}
        </nav>{" "}
        <Show
          when={state.error}
          fallback={
            <>
              <Show
                when={!state.data}
                fallback={
                  <>
                    <div class="usage-stats">
                      {" "}
                      <For
                        each={[
                          ["输入 Token", n(state.summary.input)],
                          ["输出 Token", n(state.summary.output)],
                          ["估算费用", cost(state.summary.cost)],
                          ["模型请求", n(state.summary.requests)],
                          ["用量不全", n(state.summary.incomplete)],
                          ["未计价", n(state.summary.unpriced)],
                          [
                            "缓存读取 / 写入",
                            n(state.summary.cacheRead) +
                              " / " +
                              n(state.summary.cacheWrite),
                          ],
                          [
                            "缓存命中率",
                            state.summary.cacheHitRate == null
                              ? "—"
                              : n(100 * state.summary.cacheHitRate) +
                                "% · " +
                                n(state.summary.cacheSamples) +
                                " 个样本",
                          ],
                          ["推理 Token", n(state.summary.reasoning)],
                          ["工具记录", n(state.data.toolCount)],
                        ]}
                      >
                        {([label, value]) => {
                          return (
                            <>
                              <div>
                                <span>{label}</span>
                                <strong>{value}</strong>
                              </div>
                            </>
                          );
                        }}
                      </For>{" "}
                    </div>{" "}
                    <Show
                      when={state.tab === "tools"}
                      fallback={
                        <>
                          <h2>Token 时间趋势</h2>{" "}
                          <TokenTrend rows={state.data.trend}></TokenTrend>{" "}
                          <details>
                            {" "}
                            <summary>查看趋势数据</summary>{" "}
                            <Table
                              onInspect={setTarget}
                              onFilter={filter}
                              headers={[
                                "时间",
                                "输入",
                                "输出",
                                "估算费用",
                                "请求",
                              ]}
                              rows={state.data.trend.map((row) => ({
                                id: row.key,
                                cells: [
                                  row.key,
                                  n(row.usage.input),
                                  n(row.usage.output),
                                  cost(row.usage.cost),
                                  n(row.usage.requests),
                                ],
                              }))}
                            ></Table>{" "}
                          </details>{" "}
                          <h2>
                            {state.tab === "sessions" ? "按会话" : "按模型"}
                          </h2>{" "}
                          <Table
                            onInspect={setTarget}
                            onFilter={filter}
                            headers={[
                              state.tab === "sessions" ? "会话" : "模型",
                              "输入",
                              "输出",
                              "估算费用",
                              "轮次",
                              "请求",
                              "结果",
                            ]}
                            rows={state.groups
                              .sort(
                                (a, b) =>
                                  b.usage.input +
                                  b.usage.output -
                                  a.usage.input -
                                  a.usage.output,
                              )
                              .map((row) => ({
                                id: row.key,
                                cells: [
                                  {
                                    group: row,
                                    session:
                                      state.tab === "sessions"
                                        ? sessionLink(row.id)
                                        : null,
                                  },
                                  n(row.usage.input),
                                  n(row.usage.output),
                                  cost(row.usage.cost),
                                  n(row.usage.runs),
                                  n(row.usage.requests),
                                  outcomes(row.usage.outcomes),
                                ],
                              }))}
                          ></Table>
                        </>
                      }
                    >
                      <h2>按工具</h2>{" "}
                      <Table
                        onInspect={setTarget}
                        onFilter={filter}
                        headers={[
                          "工具",
                          "提出",
                          "执行",
                          "结果",
                          "P50 / P95 毫秒",
                        ]}
                        rows={state.data.tools.map((row) => ({
                          id: row.name,
                          cells: [
                            row.name,
                            n(row.proposed),
                            n(row.executed),
                            outcomes(row.outcomes),
                            n(row.p50Ms) + " / " + n(row.p95Ms),
                          ],
                        }))}
                      ></Table>
                    </Show>{" "}
                    <h2>
                      {state.tab === "tools" ? "工具明细" : "模型请求明细"}
                    </h2>{" "}
                    <Show
                      when={state.tab === "tools"}
                      fallback={
                        <>
                          <Table
                            onInspect={setTarget}
                            onFilter={filter}
                            headers={[
                              "开始",
                              "模型",
                              "会话",
                              "输入 / 输出",
                              "估算费用",
                              "结果",
                              "详情",
                            ]}
                            rows={state.data.calls.map((row) => ({
                              id: row.call.id,
                              cells: [
                                time(row.call.startedAt),
                                row.call.responseModel ??
                                  row.call.requestedModel,
                                sessionLink(row.sessionId),
                                n(row.call.usage?.input) +
                                  " / " +
                                  n(row.call.usage?.output),
                                row.call.cost
                                  ? cost({
                                      [row.call.cost.currency]:
                                        row.call.cost.amount,
                                    })
                                  : "未计价",
                                outcomes({
                                  [row.call.status]: 1,
                                }),
                                <div>
                                  <details>
                                    <summary>调用详情</summary>
                                    <dl>
                                      <dt>调用 ID</dt><dd>{row.call.id}</dd>
                                      <dt>用途</dt><dd>{row.call.purpose === "compaction" ? "上下文压缩" : "推理"}</dd>
                                      <dt>阶段</dt><dd>{row.call.stageId ?? "—"}</dd>
                                      <dt>逻辑调用 / 尝试</dt><dd>{row.call.logicalCallId ?? row.call.id} / {row.call.attempt ?? 1}</dd>
                                      <dt>结束</dt><dd>{time(row.call.endedAt)}</dd>
                                      <dt>耗时（毫秒）</dt><dd>{n(row.call.durationMs)}</dd>
                                      <dt>价格版本</dt><dd>{row.call.cost?.priceVersion ?? "未计价"}</dd>
                                    </dl>
                                  </details>
                                  <Show when={row.hasRun}><Button onClick={() => setTarget(inspect(row, row.call.round).inspect)}>Inspect</Button></Show>
                                </div>,
                              ],
                            }))}
                          ></Table>
                        </>
                      }
                    >
                      <Table
                        onInspect={setTarget}
                        onFilter={filter}
                        headers={["开始", "工具", "会话", "结果", "详情"]}
                        rows={state.data.executions.map((row) => ({
                          id: row.runId + "/" + row.round + "/" + row.id,
                          cells: [
                            time(row.startedAt),
                            row.name,
                            sessionLink(row.sessionId),
                            outcomes({
                              [row.status]: 1,
                            }),
                            inspect(row, row.round, row.id),
                          ],
                        }))}
                      ></Table>
                    </Show>{" "}
                    <Show when={state.count > 100}>
                      <div class="usage-controls">
                        {" "}
                        <Button
                          disabled={state.offset === 0}
                          onClick={() => setOffset(state.offset - 100)}
                        >
                          上一页
                        </Button>{" "}
                        <span>
                          {state.offset + 1}–
                          {Math.min(state.offset + 100, state.count)} /{" "}
                          {state.count}
                        </span>{" "}
                        <Button
                          disabled={state.offset + 100 >= state.count}
                          onClick={() => setOffset(state.offset + 100)}
                        >
                          下一页
                        </Button>{" "}
                      </div>
                    </Show>
                  </>
                }
              >
                <p role="status">加载中…</p>
              </Show>
            </>
          }
        >
          <p role="alert">{state.error}</p>
        </Show>{" "}
        <Show when={state.target}>
          <Inspect
            target={state.target}
            close={() => setTarget(null)}
          ></Inspect>
        </Show>{" "}
      </main>
    </>
  );
}
