import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import "./usage.css";
export default function TokenTrend(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const number = new Intl.NumberFormat("zh-CN");
  const n = (value) => (value == null ? "—" : number.format(value));
  Object.defineProperty(raw, "max", {
    get: () =>
      props.rows.reduce(
        (peak, { usage }) => Math.max(peak, usage.input + usage.output),
        1,
      ),
  });
  return (
    <>
      {" "}
      <Show
        when={!props.rows.length}
        fallback={
          <>
            <figure class="usage-trend">
              {" "}
              <figcaption>
                <span class="trend-input">输入 Token</span>
                <span class="trend-output">输出 Token</span>
              </figcaption>{" "}
              <div class="trend-scroll">
                {" "}
                <ol class="trend-bars" aria-label="按时间分组的 Token 用量">
                  {" "}
                  <For each={props.rows}>
                    {({ key, usage }) => {
                      return (
                        <>
                          <li>
                            {" "}
                            <div
                              class="trend-track"
                              tabIndex={0}
                              role="img"
                              aria-label={`${key}，输入 ${n(usage.input)}，输出 ${n(usage.output)}`}
                            >
                              {" "}
                              <div
                                class="trend-input"
                                style={{
                                  height: `${(100 * usage.input) / state.max}%`,
                                }}
                              ></div>{" "}
                              <div
                                class="trend-output"
                                style={{
                                  height: `${(100 * usage.output) / state.max}%`,
                                }}
                              ></div>{" "}
                              <span class="trend-value">
                                {n(usage.input)} / {n(usage.output)}
                              </span>{" "}
                            </div>{" "}
                            <small>{key}</small>{" "}
                          </li>
                        </>
                      );
                    }}
                  </For>{" "}
                </ol>{" "}
              </div>{" "}
            </figure>
          </>
        }
      >
        <p>当前时间范围内没有模型请求。</p>
      </Show>
    </>
  );
}
