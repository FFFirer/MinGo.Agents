import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { json } from "./api.ts";
import { toolsPath } from "./routes.ts";
import { untrack } from "solid-js";
export default function HarnessesPage(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const purposes = {
    research: "检索网页和只读工作区，交付带来源的调研结论。",
    "research-brief": "先收集证据，再根据证据撰写带来源的简报。",
    coding: "检查工作区代码，应用修改并报告验证结果。",
  };
  state.presets = null;
  function setPresets(value) {
    state.presets = typeof value === "function" ? value(state.presets) : value;
  }
  state.selectedId = null;
  function setSelectedId(value) {
    state.selectedId =
      typeof value === "function" ? value(state.selectedId) : value;
  }
  state.error = "";
  function setError(value) {
    state.error = typeof value === "function" ? value(state.error) : value;
  }
  state.attempt = 0;
  function setAttempt(value) {
    state.attempt = typeof value === "function" ? value(state.attempt) : value;
  }
  effect(() => {
    void state.attempt;
    return untrack(() => {
      const controller = new AbortController();
      json("/harnesses", "GET", undefined, controller.signal)
        .then(setPresets)
        .catch((error) => {
          if (!controller.signal.aborted) setError(error.message);
        });
      return () => controller.abort();
    });
  });
  Object.defineProperty(raw, "selected", {
    get: () =>
      state.presets?.find((preset) => preset.harnessId === state.selectedId) ??
      state.presets?.[0],
  });
  return (
    <>
      {" "}
      <main id="settings">
        {" "}
        <div class="settings-heading">
          <div class="page-title">
            {props.navigationToggle?.()}
            <h1>Harness 清单</h1>
          </div>
        </div>{" "}
        <div class="tool-browser">
          {" "}
          <section
            class="tool-list-panel"
            aria-label="Harness 列表"
            aria-busy={!state.presets && !state.error}
          >
            {" "}
            <div class="tool-list-status" role="status">
              {" "}
              <Show when={!state.presets && !state.error}>
                {"正在加载 Harness…"}
              </Show>{" "}
              <Show when={state.presets?.length === 0}>
                {"当前没有 Harness 预设。"}
              </Show>{" "}
            </div>{" "}
            <Show when={state.error}>
              <p role="alert">加载 Harness 失败。{state.error}</p>{" "}
              <Button
                type="button"
                onClick={() => {
                  setError("");
                  setAttempt((value) => value + 1);
                }}
              >
                重试
              </Button>
            </Show>{" "}
            <Show when={state.selected}>
              <label class="tool-search">
                选择 Harness
                <select
                  value={state.selected.harnessId}
                  onChange={(event) => setSelectedId(event.currentTarget.value)}
                >
                  {" "}
                  <For each={state.presets}>
                    {(preset) => {
                      return (
                        <>
                          <option value={preset.harnessId}>
                            {preset.name}
                          </option>
                        </>
                      );
                    }}
                  </For>{" "}
                </select>{" "}
              </label>
            </Show>{" "}
          </section>{" "}
          <Show when={state.selected}>
            <section
              class="tool-details"
              aria-labelledby="harness-detail-title"
            >
              {" "}
              <h2 id="harness-detail-title">{state.selected.name}</h2>{" "}
              <Show when={purposes[state.selected.harnessId]}>
                <p>{purposes[state.selected.harnessId]}</p>
              </Show>{" "}
              <dl>
                {" "}
                <dt>Harness ID</dt>
                <dd>
                  <code>{state.selected.harnessId}</code>
                </dd>{" "}
                <dt>每轮对话的工具轮数上限</dt>
                <dd>{state.selected.maxToolRounds}</dd>{" "}
              </dl>{" "}
              <Show when={state.selected.stages?.length > 0}>
                <h3>执行顺序</h3>{" "}
                <ol>
                  {" "}
                  <For each={state.selected.stages}>
                    {(stage) => {
                      return (
                        <>
                          <li>
                            {stage.name} ·{" "}
                            {stage.maxToolRounds > 0
                              ? "最多 " + stage.maxToolRounds + " 轮工具调用"
                              : "仅生成文本"}
                          </li>
                        </>
                      );
                    }}
                  </For>{" "}
                </ol>
              </Show>{" "}
              <h3>工具</h3>{" "}
              <Show when={state.selected.toolNames.length > 0}>
                <p>
                  {state.selected.toolNames.length -
                    state.selected.missingTools.length}
                  /{state.selected.toolNames.length} 个工具已配置
                </p>
              </Show>{" "}
              <Show
                when={state.selected.toolNames.length}
                fallback={
                  <>
                    <p>此预设没有工具。</p>
                  </>
                }
              >
                <ul>
                  {" "}
                  <For each={state.selected.toolNames}>
                    {(name) => {
                      return (
                        <>
                          <li>
                            {" "}
                            <code>{name}</code> ·{" "}
                            {state.selected.missingTools.includes(name)
                              ? "未配置"
                              : "已配置"}
                          </li>
                        </>
                      );
                    }}
                  </For>{" "}
                </ul>
              </Show>{" "}
              <p>
                <a href={toolsPath}>前往工具清单</a>
              </p>{" "}
              <details>
                {" "}
                <summary>系统指令</summary>{" "}
                <pre>{state.selected.instructions}</pre>{" "}
              </details>{" "}
            </section>
          </Show>{" "}
        </div>{" "}
      </main>
    </>
  );
}
