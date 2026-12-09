import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import "./usage.css";
export default function Table(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  return (
    <>
      <Show
        when={props.rows.length}
        fallback={
          <>
            <p>当前条件下没有记录。</p>
          </>
        }
      >
        <div class="usage-table">
          <table>
            <thead>
              <tr>
                <For each={props.headers}>
                  {(label) => {
                    return (
                      <>
                        <th scope="col">{label}</th>
                      </>
                    );
                  }}
                </For>
              </tr>
            </thead>
            <tbody>
              <For each={props.rows}>
                {({ id, cells }) => {
                  return (
                    <>
                      <tr>
                        <For each={cells}>
                          {(cell, indexIndex) => {
                            const index = indexIndex();
                            return (
                              <>
                                <td>
                                  <Show
                                    when={cell?.inspect}
                                    fallback={
                                      <>
                                        <Show
                                          when={cell?.group}
                                          fallback={
                                            <>
                                              <Show
                                                when={cell?.href}
                                                fallback={<>{cell}</>}
                                              >
                                                <a href={cell.href}>
                                                  {cell.label}
                                                </a>
                                              </Show>
                                            </>
                                          }
                                        >
                                          <span class="usage-group">
                                            <Show when={cell.session}>
                                              <a href={cell.session.href}>
                                                {cell.session.label}
                                              </a>
                                            </Show>
                                            <Button
                                              onClick={() =>
                                                props.onFilter(
                                                  cell.group.select,
                                                )
                                              }
                                            >
                                              {cell.session
                                                ? "筛选"
                                                : cell.group.label}
                                            </Button>
                                          </span>
                                        </Show>
                                      </>
                                    }
                                  >
                                    <Button
                                      onClick={() =>
                                        props.onInspect(cell.inspect)
                                      }
                                    >
                                      Inspect
                                    </Button>
                                  </Show>
                                </td>
                              </>
                            );
                          }}
                        </For>
                      </tr>
                    </>
                  );
                }}
              </For>
            </tbody>
          </table>
        </div>
      </Show>
    </>
  );
}
