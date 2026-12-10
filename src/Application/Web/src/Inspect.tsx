import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import ContextDiagnostics from "./ContextDiagnostics.tsx";
import ToolResultView from "./ToolResultView.tsx";
import ReconciliationHistory from "./ReconciliationHistory.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { json } from "./api.ts";
import "./usage.css";
import { untrack } from "solid-js";
export default function Inspect(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const number = new Intl.NumberFormat("zh-CN");
  const n = (value) => (value == null ? "—" : number.format(value));
  const time = (value) =>
    value ? new Date(value).toLocaleString("zh-CN") : "—";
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
            context_limit: "超出上下文预算",
            paused: "暂停",
            interrupted: "中断",
            running: "运行中",
            pending: "等待",
          })[key] ?? key) +
          " " +
          n(value),
      )
      .join(" · ") || "—";
  const checkStatuses = {
    passed: "通过",
    failed: "失败",
    not_executed: "未执行",
    unknown: "结果未知",
  };
  Object.defineProperty(raw, "checks", {
    get: () =>
      (state.run?.tools ?? []).filter((tool) =>
        ["workspace_check", "workspace_command"].includes(tool.call.name),
      ),
  });
  Object.defineProperty(raw, "outputPages", {
    get: () =>
      (state.run?.tools ?? []).filter(
        (tool) => tool.call.name === "workspace_check_output",
      ),
  });
  function resultOf(tool) {
    try {
      return JSON.parse(tool.result) ?? {};
    } catch {
      return {};
    }
  }
  function checkStatus(tool, result) {
    if (tool.status === "pending" || tool.status === "skipped") return "未执行";
    if (tool.status === "running") return "执行中";
    if (Object.hasOwn(checkStatuses, result.status))
      return checkStatuses[result.status];
    if (Number.isInteger(result.exitCode))
      return result.exitCode === 0 ? "通过" : "失败";
    return "结果未知";
  }
  state.run = null;
  state.refreshRevision = 0;
  function setRun(value) {
    state.run = typeof value === "function" ? value(state.run) : value;
  }
  state.error = "";
  function setError(value) {
    state.error = typeof value === "function" ? value(state.error) : value;
  }
  effect(() => {
    void state.refreshRevision;
    void props.target.session;
    void props.target.run;
    return untrack(() => {
      const abort = new AbortController();
      setRun(null);
      setError("");
      json(
        "/sessions/" +
          encodeURIComponent(props.target.session) +
          "/runs/" +
          encodeURIComponent(props.target.run),
        "GET",
        undefined,
        abort.signal,
      )
        .then(setRun)
        .catch((error) => {
          if (!abort.signal.aborted) setError(error.message);
        });
      return () => abort.abort();
    });
  });
  return (
    <>
      {" "}
      <aside class="usage-inspect" aria-label="单轮检查">
        {" "}
        <header>
          <h2>单轮 Inspect</h2>
          <Button onClick={() => state.refreshRevision++}>刷新</Button>
          <Button onClick={props.close}>关闭</Button>
        </header>{" "}
        <Show
          when={state.error}
          fallback={
            <>
              <Show
                when={!state.run}
                fallback={
                  <>
                    <p>
                      {outcomes({
                        [state.run.status]: 1,
                      })}{" "}
                      · {time(state.run.startedAt)}
                    </p>{" "}
                    <Show when={state.run.pauseReason}>
                      <p>
                        {state.run.pauseReason === "tool_budget"
                          ? "工具轮数预算已用完"
                          : "运行中断，可从检查点继续"}
                      </p>
                    </Show>{" "}
                    <Show
                      when={state.run.tools?.some(
                        (tool) => tool.status === "unknown",
                      )}
                    >
                      <p>请核对结果未知工具的实际影响。</p>
                    </Show>{" "}
                    <a href={"/sessions/" + props.target.session}>打开会话</a>{" "}
                    <ReconciliationHistory records={state.run.reconciliations} />
                    <section aria-label="构建与测试检查">
                      {" "}
                      <h3>构建与测试检查</h3>{" "}
                      <Show when={state.checks.length === 0}>
                        <p>未执行</p>
                      </Show>{" "}
                      <For each={state.checks}>
                        {(tool) => {
                          return (
                            <>
                              {(() => {
                                const result = resultOf(tool);
                                return (
                                  <>
                                    {" "}
                                    <details
                                      open={
                                        props.target.tool === tool.call.id &&
                                        props.target.round === tool.round
                                      }
                                    >
                                      {" "}
                                      <summary>
                                        {checkStatus(tool, result)} ·{" "}
                                        {tool.call.id}
                                      </summary>{" "}
                                      <Show
                                        when={result.executable}
                                        fallback={
                                          <>
                                            <pre>{tool.call.arguments}</pre>
                                          </>
                                        }
                                      >
                                        <pre>
                                          {[
                                            result.executable,
                                            ...result.arguments,
                                          ]
                                            .map((arg) => JSON.stringify(arg))
                                            .join(" ")}
                                        </pre>{" "}
                                        <p>
                                          工作目录{" "}
                                          <code>{result.workingDirectory}</code>
                                        </p>
                                      </Show>{" "}
                                      <p>退出码 {result.exitCode ?? "—"}</p>{" "}
                                      <Show
                                        when={
                                          result.message ||
                                          tool.status === "failed"
                                        }
                                      >
                                        <pre>
                                          {result.message ?? tool.result}
                                        </pre>
                                      </Show>{" "}
                                      <Show when={result.output}>
                                        <h4>标准输出</h4>
                                        <pre>{result.output}</pre>
                                      </Show>{" "}
                                      <Show when={result.error}>
                                        <h4>标准错误</h4>
                                        <pre>{result.error}</pre>
                                      </Show>{" "}
                                      <Show
                                        when={
                                          result.outputDiscarded ||
                                          result.errorDiscarded
                                        }
                                      >
                                        <p>部分输出未保留</p>
                                      </Show>{" "}
                                      <Show when={result.outputId}>
                                        <For each={state.outputPages}>
                                          {(page) => {
                                            return (
                                              <>
                                                {(() => {
                                                  const evidence =
                                                    resultOf(page);
                                                  return (
                                                    <>
                                                      {" "}
                                                      <Show
                                                        when={
                                                          evidence.outputId ===
                                                          result.outputId
                                                        }
                                                      >
                                                        <details>
                                                          {" "}
                                                          <summary>
                                                            {evidence.stream} ·
                                                            偏移{" "}
                                                            {evidence.offset} ·{" "}
                                                            {page.call.id}
                                                          </summary>{" "}
                                                          <pre>
                                                            {evidence.text}
                                                          </pre>{" "}
                                                        </details>
                                                      </Show>
                                                    </>
                                                  );
                                                })()}
                                              </>
                                            );
                                          }}
                                        </For>
                                      </Show>{" "}
                                    </details>
                                  </>
                                );
                              })()}
                            </>
                          );
                        }}
                      </For>{" "}
                    </section>{" "}
                    <Show when={state.run.projectRuleSource}>
                      <p>
                        项目规则 <code>{state.run.projectRuleSource}</code>
                      </p>
                    </Show>{" "}
                    <Show when={state.run.appliedSteering?.length}>
                      <details>
                        <summary>
                          已生效纠偏（{state.run.appliedSteering.length}）
                        </summary>{" "}
                        <For each={state.run.appliedSteering}>
                          {(correction) => {
                            return (
                              <>
                                <pre>{correction}</pre>
                              </>
                            );
                          }}
                        </For>{" "}
                      </details>
                    </Show>{" "}
                    <details>
                      <summary>用户输入</summary>
                      <pre>{state.run.input}</pre>
                    </details>{" "}
                    <For each={state.run.modelCalls ?? []}>
                      {(call) => {
                        return (
                          <>
                            <section>
                              {" "}
                              <details open={props.target.round === call.round}>
                                {" "}
                                <summary>
                                  第 {call.round + 1} 次模型请求 ·{" "}
                                  {call.responseModel ?? call.requestedModel}
                                </summary>{" "}
                                <p>
                                  {time(call.startedAt)} ·{" "}
                                  {outcomes({
                                    [call.status]: 1,
                                  })}
                                </p>{" "}
                                <p>
                                  输入 {n(call.usage?.input)} · 输出{" "}
                                  {n(call.usage?.output)} · 首个输出{" "}
                                  {n(call.firstOutputMs)} ms
                                </p>{" "}
                                <Show when={call.contextBudget}>
                                  <p>
                                    估算输入{" "}
                                    {n(call.contextBudget.estimatedInputTokens)}{" "}
                                    · 预留输出{" "}
                                    {n(call.contextBudget.reservedOutputTokens)}{" "}
                                    · 上下文窗口{" "}
                                    {n(call.contextBudget.windowTokens)} tokens
                                  </p>
                                </Show>{" "}
                                <ContextDiagnostics projection={call.contextProjection} />
                                <Show when={call.repeatedToolRound}>
                                  <p>连续两轮工具操作及结果相同</p>
                                </Show>{" "}
                                <p>
                                  上游请求 {call.upstreamId ?? "—"} · 价目版本{" "}
                                  {call.cost?.priceVersion ?? "—"}
                                </p>{" "}
                                <Show when={call.replayedToolIds.length > 0}>
                                  <p>
                                    回填工具调用{" "}
                                    {call.replayedToolIds.join("、")}
                                  </p>
                                </Show>{" "}
                              </details>{" "}
                              <For
                                each={state.run.tools.filter(
                                  (tool) => tool.sourceModelCallId === call.id,
                                )}
                              >
                                {(tool) => {
                                  return (
                                    <>
                                      <details
                                        open={
                                          props.target.tool === tool.call.id &&
                                          props.target.round === tool.round
                                        }
                                      >
                                        {" "}
                                        <summary>
                                          {tool.call.name} ·{" "}
                                          {outcomes({
                                            [tool.status]: 1,
                                          })}
                                        </summary>{" "}
                                        <p>
                                          {time(tool.startedAt)} →{" "}
                                          {time(tool.endedAt)}
                                        </p>{" "}
                                        <ToolResultView session={props.target.session} run={props.target.run} reference={tool.call.id} />
                                        <h3>参数</h3>
                                        <pre>{tool.call.arguments}</pre>{" "}
                                        <h3>结果</h3>
                                        <pre>{tool.result?.slice(0, 4000) ?? "—"}</pre>{" "}
                                        <Show when={tool.result?.length > 4000}><p>仅显示前 4,000 字符，展开分页读取查看完整结果。</p></Show>
                                      </details>
                                    </>
                                  );
                                }}
                              </For>{" "}
                            </section>
                          </>
                        );
                      }}
                    </For>{" "}
                    <details>
                      <summary>本轮输出</summary>
                      <pre>{state.run.output ?? "—"}</pre>
                    </details>{" "}
                    <Show when={state.run.traceId}>
                      <p>
                        Trace ID <code>{state.run.traceId}</code>
                      </p>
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
      </aside>
    </>
  );
}
