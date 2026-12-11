import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { onMount as solidOnMount } from "solid-js";
const onMount = (fn: () => unknown) =>
  solidOnMount(() => {
    const cleanup = fn();
    if (typeof cleanup === "function") onCleanup(cleanup as () => void);
  });
import { json } from "./api.ts";
import { sessionPath } from "./routes.ts";
import WorkflowTasksPanel from "./WorkflowTasksPanel.tsx";
export default function WorkflowsPage(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const endpoint = "/settings/workflows";
  state.runId = new URLSearchParams(location.search).get("run") ?? "";
  state.plan = "";
  state.snapshot = null;
  state.error = "";
  state.busy = false;
  async function update(action) {
    state.busy = true;
    state.error = "";
    try {
      state.snapshot = await action();
      state.runId = state.snapshot.id;
      history.replaceState(null, "", "?run=" + encodeURIComponent(state.runId));
    } catch (failure) {
      state.error = failure.message;
    } finally {
      state.busy = false;
    }
  }
  const load = () =>
    update(() => json(endpoint + "/" + encodeURIComponent(state.runId.trim())));
  onMount(() => {
    if (state.runId) void load();
  });
  const advance = () =>
    update(() => json(endpoint + "/" + state.snapshot.id + "/advance", "POST"));
  const resume = (step) =>
    update(() =>
      json(endpoint + "/" + state.snapshot.id + "/resume", "POST", {
        stepId: step.stepId,
        revision: step.invocation.revision,
      }),
    );
  return (
    <>
      {" "}
      <main id="settings">
        {" "}
        <div class="settings-heading">
          <div class="page-title">
            {props.navigationToggle?.()}
            <h1>工作流</h1>
          </div>
        </div>{" "}
        <WorkflowTasksPanel snapshot={state.snapshot} busy={state.busy} update={update} />
        <details><summary>旧版手写工作流（JSON 数组）</summary><form
          onSubmit={(event) => {
            event.preventDefault();
            update(() => json(endpoint, "POST", JSON.parse(state.plan)));
          }}
        >
          {" "}
          <label for="workflow-plan">步骤计划（JSON 数组）</label>{" "}
          <p>
            每步填写 id、sessionId 和 prompt。用 dependsOn 指定前置步骤，用
            inputFrom 将其输出填入 prompt 中的 {"{output}"}。用 routeFrom 和
            routeEquals 按主管输出选择分支。
          </p>{" "}
          <textarea
            id="workflow-plan"
            value={state.plan}
            onInput={(e) => (state.plan = e.currentTarget.value)}
            rows="6"
            required
          ></textarea>{" "}
          <Button type="submit" disabled={state.busy}>
            创建工作流
          </Button>{" "}
        </form></details>{" "}
        <form
          onSubmit={(event) => {
            event.preventDefault();
            load();
          }}
        >
          {" "}
          <label for="workflow-id">工作流 ID</label>{" "}
          <input
            id="workflow-id"
            value={state.runId}
            onInput={(e) => (state.runId = e.currentTarget.value)}
            required
          />{" "}
          <Button type="submit" disabled={state.busy}>
            查看运行
          </Button>{" "}
        </form>{" "}
        <Show when={state.error}>
          <p role="alert">{state.error}</p>
        </Show>{" "}
        <Show when={state.snapshot}>
          <section aria-label="运行详情" aria-busy={state.busy}>
            {" "}
            <h2>运行详情</h2> <code>{state.snapshot.id}</code>{" "}
            <Button
              type="button"
              onClick={advance}
              disabled={
                state.busy ||
                state.snapshot.steps.every((step) =>
                  ["completed", "skipped"].includes(step.state),
                )
              }
            >
              推进并刷新状态
            </Button>{" "}
            <Show when={!state.snapshot.task}><p>旧工作流仅显示调用状态，不代表已验收任务目标。</p><ol>
              {" "}
              <For each={state.snapshot.steps}>
                {(step, indexIndex) => {
                  const index = indexIndex();
                  return (
                    <>
                      <li>
                        {" "}
                        <strong>{step.stepId}</strong> · {step.state}
                        <a
                          href={sessionPath(
                            state.snapshot.plan[index].sessionId,
                          )}
                        >
                          会话详情
                        </a>{" "}
                        <Show when={step.invocation?.runId}>
                          <div>
                            Run <code>{step.invocation.runId}</code>
                          </div>
                        </Show>{" "}
                        <Show when={step.invocation?.output}>
                          <p>{step.invocation.output}</p>
                        </Show>{" "}
                        <Show
                          when={
                            step.state === "paused" &&
                            step.invocation?.revision != null
                          }
                        >
                          <Button
                            type="button"
                            disabled={state.busy}
                            onClick={() => resume(step)}
                          >
                            继续此步骤
                          </Button>
                        </Show>{" "}
                      </li>
                    </>
                  );
                }}
              </For>{" "}
            </ol></Show>{" "}
          </section>
        </Show>{" "}
      </main>
    </>
  );
}
