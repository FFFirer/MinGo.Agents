import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { onMount as solidOnMount } from "solid-js";
const onMount = (fn: () => unknown) =>
  solidOnMount(() => {
    const cleanup = fn();
    if (typeof cleanup === "function") onCleanup(cleanup as () => void);
  });
import Icon from "./Icon.tsx";
import { json } from "./api.ts";
import { confirmAction, notifySuccess } from "./notifications.ts";
export default function McpSettings(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const path = "/settings/tools/mcp";
  state.entries = null;
  state.query = "";
  state.pending = null;
  state.error = "";
  state.errorId = null;
  state.editorOpen = false;
  state.editing = null;
  state.name = "";
  state.transport = "http";
  state.httpTarget = "";
  state.command = "";
  state.argumentsText = "";
  state.nameInput = null;
  state.addButton = null;
  let editorTrigger;
  Object.defineProperty(raw, "busy", {
    get: () => state.pending !== null,
  });
  Object.defineProperty(raw, "search", {
    get: () => state.query.trim().toLowerCase(),
  });
  Object.defineProperty(raw, "matches", {
    get: () =>
      (state.entries ?? []).filter((entry) =>
        [
          entry.connection.name,
          entry.connection.target,
          ...entry.tools.map((tool) => tool.description),
        ].some((value) => value?.toLowerCase().includes(state.search)),
      ),
  });
  Object.defineProperty(raw, "toolCount", {
    get: () =>
      (state.entries ?? []).reduce(
        (count, entry) => count + entry.tools.length,
        0,
      ),
  });
  onMount(() => {
    const controller = new AbortController();
    void update(path, "GET", undefined, "load", null, controller.signal);
    return () => controller.abort();
  });
  async function update(
    url,
    method = "GET",
    body = undefined,
    action = "load",
    id = null,
    signal = undefined,
  ) {
    if (state.busy) return false;
    state.pending = {
      action,
      id,
    };
    state.error = "";
    state.errorId = null;
    try {
      state.entries = await json(url, method, body, signal);
      if (method !== "GET") props.onChange?.();
      return true;
    } catch (failure) {
      if (!signal?.aborted) {
        state.error = failure.message;
        state.errorId = id;
      }
      return false;
    } finally {
      state.pending = null;
    }
  }
  async function openEditor(connection, trigger) {
    state.editing = connection;
    editorTrigger = trigger;
    state.name = connection?.name ?? "";
    state.transport = connection?.transport ?? "http";
    state.httpTarget =
      connection?.transport === "http" ? connection.target : "";
    state.command = connection?.transport === "stdio" ? connection.target : "";
    state.argumentsText = connection?.arguments.join("\n") ?? "";
    state.error = "";
    state.editorOpen = true;
    await tick();
    state.nameInput?.focus();
  }
  async function closeEditor() {
    state.editorOpen = false;
    state.editing = null;
    state.error = "";
    await tick();
    (editorTrigger?.isConnected ? editorTrigger : state.addButton)?.focus();
  }
  async function save(event) {
    event.preventDefault();
    if (
      await update(
        state.editing ? `${path}/${state.editing.id}` : path,
        state.editing ? "PUT" : "POST",
        {
          name: state.name.trim(),
          transport: state.transport,
          target: (state.transport === "http"
            ? state.httpTarget
            : state.command
          ).trim(),
          arguments:
            state.transport === "stdio" && state.argumentsText !== ""
              ? state.argumentsText.replace(/\r/g, "").split("\n")
              : [],
        },
        "save",
        state.editing?.id ?? null,
      )
    ) {
      state.query = "";
      notifySuccess(
        state.editing
          ? "服务器配置已更新，工具已重新发现。"
          : "服务器已添加，工具已发现。",
      );
      await closeEditor();
    }
  }
  async function refresh(connection) {
    if (
      await update(
        `${path}/${connection.id}/refresh`,
        "POST",
        {},
        "refresh",
        connection.id,
      )
    )
      notifySuccess(`已重新发现 ${connection.name} 的工具。`);
  }
  async function remove(connection) {
    if (
      !(await confirmAction(
        `移除 ${connection.name}？`,
        "移除后，其工具将不再可用。此操作不会删除本地程序或远程服务。",
        "移除服务器",
      ))
    )
      return;
    if (
      await update(
        `${path}/${connection.id}`,
        "DELETE",
        undefined,
        "remove",
        connection.id,
      )
    ) {
      notifySuccess("服务器已移除。");
      await tick();
      state.addButton?.focus();
    }
  }
  function toolLabel(tool, connection) {
    const prefix = `[${connection.name}] `;
    const description = tool.description ?? "";
    return description.startsWith(prefix)
      ? description.slice(prefix.length)
      : description || tool.name;
  }
  return (
    <>
      {" "}
      <section class="mcp-settings" aria-labelledby="mcp-heading">
        {" "}
        <header class="mcp-heading">
          {" "}
          <div>
            <h2 id="mcp-heading">MCP 服务器</h2>
            <p>连接本地程序或远程服务，为通用会话扩展工具。</p>
          </div>{" "}
          <Button
            ref={(v) => (state.addButton = v)}
            class="primary"
            type="button"
            disabled={state.busy || state.editorOpen || state.entries === null}
            onClick={(event) => openEditor(null, event.currentTarget)}
          >
            <Icon name="plus"></Icon>添加服务器
          </Button>{" "}
        </header>{" "}
        <Show when={state.editorOpen}>
          <form
            class="mcp-editor"
            onSubmit={save}
            aria-labelledby="mcp-editor-heading"
            aria-busy={state.pending?.action === "save"}
          >
            {" "}
            <div class="editor-heading">
              <h3 id="mcp-editor-heading">
                {state.editing ? "编辑服务器" : "添加服务器"}
              </h3>{" "}
              <Button
                type="button"
                disabled={state.busy}
                aria-label="关闭服务器表单"
                onClick={closeEditor}
              >
                <Icon name="close"></Icon>
              </Button>
            </div>{" "}
            <fieldset disabled={state.busy}>
              {" "}
              <label>
                名称
                <input
                  ref={(v) => (state.nameInput = v)}
                  value={state.name}
                  onInput={(e) => (state.name = e.currentTarget.value)}
                  required
                  placeholder="例如：文档检索"
                />
              </label>{" "}
              <label>
                连接方式
                <select
                  value={state.transport}
                  onInput={(e) => (state.transport = e.currentTarget.value)}
                >
                  <option value="http">远程服务 · HTTP</option>
                  <option value="stdio">本地程序 · stdio</option>
                </select>
              </label>{" "}
              <Show
                when={state.transport === "http"}
                fallback={
                  <>
                    <label class="wide">
                      可执行程序
                      <input
                        value={state.command}
                        onInput={(e) => (state.command = e.currentTarget.value)}
                        required
                        placeholder="例如：node.exe"
                        aria-describedby="mcp-command-help"
                      />
                    </label>{" "}
                    <p class="field-help wide" id="mcp-command-help">
                      填写可执行程序名称或路径，参数单独填写。
                    </p>{" "}
                    <label class="wide">
                      命令参数（可选，每行一个）
                      <textarea
                        value={state.argumentsText}
                        onInput={(e) =>
                          (state.argumentsText = e.currentTarget.value)
                        }
                        rows="4"
                        placeholder={"C:\\tools\\mcp-server.js\n--read-only"}
                      ></textarea>
                    </label>
                  </>
                }
              >
                <label class="wide">
                  服务地址
                  <input
                    value={state.httpTarget}
                    onInput={(e) => (state.httpTarget = e.currentTarget.value)}
                    type="url"
                    required
                    placeholder="https://example.com/mcp"
                    aria-describedby="mcp-target-help"
                  />
                </label>{" "}
                <p class="field-help wide" id="mcp-target-help">
                  填写完整 MCP 地址，支持 HTTPS 或本机回环 HTTP。
                </p>
              </Show>{" "}
            </fieldset>{" "}
            <p class="editor-note">
              {state.transport === "stdio"
                ? "连接时将在本机启动此程序。"
                : "连接后会发现此服务公开的工具。"}
              工具调用均需审批。
            </p>{" "}
            <Show when={state.error}>
              <p class="mcp-error" role="alert">
                {state.error}{" "}
                {state.editing
                  ? "原配置已保留，可修改后重试。"
                  : "请检查配置后重试。"}
              </p>
            </Show>{" "}
            <div class="editor-actions">
              <Button type="button" disabled={state.busy} onClick={closeEditor}>
                取消
              </Button>{" "}
              <Button class="primary" type="submit" disabled={state.busy}>
                {state.pending?.action === "save"
                  ? "正在连接并发现工具…"
                  : state.editing
                    ? "连接并保存"
                    : "连接并添加"}
              </Button>
            </div>{" "}
          </form>
        </Show>{" "}
        <Show
          when={state.entries === null}
          fallback={
            <>
              <Show
                when={state.entries.length === 0}
                fallback={
                  <>
                    <div class="mcp-toolbar">
                      {" "}
                      <label class="mcp-search">
                        搜索服务器
                        <input
                          type="search"
                          value={state.query}
                          onInput={(e) => (state.query = e.currentTarget.value)}
                          placeholder="按名称、地址或工具筛选"
                        />
                      </label>{" "}
                      <span class="mcp-count">
                        {state.entries.length} 台服务器 · {state.toolCount}{" "}
                        个工具
                      </span>{" "}
                    </div>{" "}
                    <ul class="mcp-list" aria-label="MCP 服务器列表">
                      {" "}
                      <For each={state.matches}>
                        {(entry) => {
                          return (
                            <>
                              {(() => {
                                const connection = entry.connection;
                                const refreshing =
                                  state.pending?.action === "refresh" &&
                                  state.pending.id === connection.id;
                                return (
                                  <>
                                    {" "}
                                    <li
                                      class="mcp-server"
                                      aria-busy={
                                        state.busy &&
                                        state.pending?.id === connection.id
                                      }
                                    >
                                      {" "}
                                      <div class="server-row">
                                        {" "}
                                        <div class="server-info">
                                          {" "}
                                          <div class="server-title">
                                            <h3>{connection.name}</h3>
                                            <span class="transport">
                                              {connection.transport === "stdio"
                                                ? "stdio"
                                                : "HTTP"}
                                            </span>
                                          </div>{" "}
                                          <code class="server-target">
                                            {connection.target}
                                          </code>{" "}
                                          <div class="server-meta">
                                            <span
                                              classList={{
                                                failed: !!entry.error,
                                              }}
                                              class="discovery-status"
                                            >
                                              {entry.error
                                                ? "发现失败"
                                                : "已发现"}
                                            </span>
                                            <span>
                                              {entry.tools.length} 个工具
                                            </span>
                                          </div>{" "}
                                        </div>{" "}
                                        <div class="server-actions">
                                          {" "}
                                          <Button
                                            type="button"
                                            disabled={
                                              state.busy || state.editorOpen
                                            }
                                            onClick={() => refresh(connection)}
                                            aria-label={`重新发现 ${connection.name} 的工具`}
                                          >
                                            <span
                                              classList={{
                                                spinning: refreshing,
                                              }}
                                            >
                                              <Icon name="refresh"></Icon>
                                            </span>
                                            {refreshing
                                              ? "发现中…"
                                              : "重新发现"}
                                          </Button>{" "}
                                          <Button
                                            type="button"
                                            disabled={
                                              state.busy || state.editorOpen
                                            }
                                            onClick={(event) =>
                                              openEditor(
                                                connection,
                                                event.currentTarget,
                                              )
                                            }
                                            aria-label={`编辑 ${connection.name}`}
                                          >
                                            编辑
                                          </Button>{" "}
                                          <Button
                                            class="danger"
                                            type="button"
                                            disabled={
                                              state.busy || state.editorOpen
                                            }
                                            onClick={() => remove(connection)}
                                            aria-label={`移除 ${connection.name}`}
                                          >
                                            移除
                                          </Button>{" "}
                                        </div>{" "}
                                      </div>{" "}
                                      <Show when={entry.error}>
                                        <p class="mcp-error">{entry.error}</p>
                                      </Show>{" "}
                                      <Show
                                        when={
                                          state.error &&
                                          state.errorId === connection.id &&
                                          !state.editorOpen
                                        }
                                      >
                                        <p class="mcp-error" role="alert">
                                          {state.error}
                                        </p>
                                      </Show>{" "}
                                      <Show
                                        when={entry.tools.length}
                                        fallback={
                                          <>
                                            <Show when={!entry.error}>
                                              <p class="field-help">
                                                服务器未公开工具，可稍后重新发现。
                                              </p>
                                            </Show>
                                          </>
                                        }
                                      >
                                        <details class="server-tools">
                                          <summary>
                                            查看工具（{entry.tools.length}）
                                          </summary>
                                          <ul>
                                            {" "}
                                            <For each={entry.tools}>
                                              {(tool) => {
                                                return (
                                                  <>
                                                    <li>
                                                      <p class="tool-description">
                                                        {toolLabel(
                                                          tool,
                                                          connection,
                                                        )}
                                                      </p>
                                                      <details class="tool-schema">
                                                        <summary>
                                                          参数定义与工具标识
                                                        </summary>
                                                        <code>{tool.name}</code>
                                                        <pre>
                                                          {JSON.stringify(
                                                            tool.parameters,
                                                            null,
                                                            2,
                                                          )}
                                                        </pre>
                                                      </details>
                                                    </li>
                                                  </>
                                                );
                                              }}
                                            </For>{" "}
                                          </ul>
                                        </details>
                                      </Show>{" "}
                                    </li>
                                  </>
                                );
                              })()}
                            </>
                          );
                        }}
                      </For>{" "}
                    </ul>{" "}
                    <Show when={state.matches.length === 0}>
                      <div class="mcp-empty" role="status">
                        <p>没有匹配的服务器。</p>
                        <Button
                          type="button"
                          onClick={() => (state.query = "")}
                        >
                          清除搜索
                        </Button>
                      </div>
                    </Show>
                  </>
                }
              >
                <div class="mcp-empty">
                  <strong>添加第一个 MCP 服务器</strong>
                  <p>使用远程 MCP 地址，或连接已安装的本地 MCP 程序。</p>
                </div>
              </Show>
            </>
          }
        >
          <div class="mcp-empty">
            {" "}
            <Show
              when={state.error && !state.editorOpen}
              fallback={
                <>
                  <p role="status">正在加载服务器…</p>
                </>
              }
            >
              <p class="mcp-error" role="alert">
                加载服务器失败。{state.error}
              </p>
              <Button
                type="button"
                disabled={state.busy}
                onClick={() => update(path)}
              >
                重新加载
              </Button>
            </Show>{" "}
          </div>
        </Show>{" "}
        <p class="mcp-footnote">
          工具按需连接；发现状态不代表实时在线。工具调用需审批。
        </p>{" "}
      </section>{" "}
    </>
  );
}
