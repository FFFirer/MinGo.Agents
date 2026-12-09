import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import McpSettings from "./McpSettings.tsx";
import { json } from "./api.ts";
import { workspacesPath } from "./routes.ts";
import { untrack } from "solid-js";
export default function ToolsPage(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  state.tools = null;
  function setTools(value) {
    state.tools = typeof value === "function" ? value(state.tools) : value;
  }
  state.error = "";
  function setError(value) {
    state.error = typeof value === "function" ? value(state.error) : value;
  }
  state.attempt = 0;
  function setAttempt(value) {
    state.attempt = typeof value === "function" ? value(state.attempt) : value;
  }
  state.query = "";
  function setQuery(value) {
    state.query = typeof value === "function" ? value(state.query) : value;
  }
  state.selectedName = null;
  function setSelectedName(value) {
    state.selectedName =
      typeof value === "function" ? value(state.selectedName) : value;
  }
  state.config = null;
  function setConfig(value) {
    state.config = typeof value === "function" ? value(state.config) : value;
  }
  state.saving = false;
  function setSaving(value) {
    state.saving = typeof value === "function" ? value(state.saving) : value;
  }
  state.notice = null;
  function setNotice(value) {
    state.notice = typeof value === "function" ? value(state.notice) : value;
  }
  effect(() => {
    void state.attempt;
    return untrack(() => {
      const controller = new AbortController();
      Promise.all(
        ["/settings/tools", "/settings/tools/configuration"].map((path) =>
          json(path, "GET", undefined, controller.signal),
        ),
      )
        .then(([items, options]) => {
          setTools(items);
          setConfig(options);
        })
        .catch((error) => {
          if (!controller.signal.aborted) setError(error.message);
        });
      return () => controller.abort();
    });
  });
  Object.defineProperty(raw, "search", {
    get: () => state.query.trim().toLowerCase(),
  });
  Object.defineProperty(raw, "matches", {
    get: () =>
      (state.tools ?? []).filter((tool) =>
        [tool.name, tool.description].some((value) =>
          value?.toLowerCase().includes(state.search),
        ),
      ),
  });
  Object.defineProperty(raw, "selected", {
    get: () =>
      state.matches.find((tool) => tool.name === state.selectedName) ??
      state.matches[0],
  });
  Object.defineProperty(raw, "research", {
    get: () =>
      state.selected?.name === "web_search" ||
      state.selected?.name === "web_fetch",
  });
  Object.defineProperty(raw, "coding", {
    get: () => state.selected?.name.startsWith("workspace_"),
  });
  async function save(event) {
    event.preventDefault();
    const form = event.currentTarget;
    const data = new FormData(form);
    const lines = (name) => String(data.get(name) ?? "").split(/\r?\n/);
    const options = {
      ...state.config,
      braveApiKey: data.get("braveApiKey"),
      clearBraveKey: data.has("clearBraveKey"),
      allowedHosts: lines("allowedHosts")
        .map((host) => host.trim())
        .filter(Boolean),
    };
    setSaving(true);
    setNotice(null);
    try {
      const next = await json("/settings/tools/configuration", "PUT", options);
      if (state.research) {
        form.elements.braveApiKey.value = "";
        form.elements.clearBraveKey.checked = false;
      }
      setConfig(next);
      setAttempt((value) => value + 1);
      setNotice({
        text: "工具配置已保存。",
      });
    } catch (error) {
      setNotice({
        text: error.message,
        error: true,
      });
    } finally {
      setSaving(false);
    }
  }
  return (
    <>
      {" "}
      <main id="settings">
        {" "}
        <div class="settings-heading">
          <div class="page-title">
            {props.navigationToggle?.()}
            <h1>工具清单</h1>
          </div>
        </div>{" "}
        <p>模型能否调用这些工具，取决于提供商的工具调用设置和模型协议支持。</p>{" "}
        <div class="tool-browser">
          {" "}
          <section
            class="tool-list-panel"
            aria-label="工具列表"
            aria-busy={!state.tools && !state.error}
          >
            {" "}
            <label class="tool-search">
              搜索工具
              <input
                type="search"
                disabled={state.saving}
                value={state.query}
                onInput={(event) => setQuery(event.currentTarget.value)}
                placeholder="按名称或描述筛选"
              />{" "}
            </label>{" "}
            <div class="tool-list-status" role="status">
              {" "}
              <Show when={!state.tools && !state.error}>
                {"正在加载工具…"}
              </Show>{" "}
              <Show when={state.tools?.length === 0}>
                {"当前没有已注册的工具。"}
              </Show>{" "}
              <Show when={state.tools?.length > 0}>
                {state.matches.length
                  ? `${state.matches.length} 个工具`
                  : "没有匹配的工具。"}
              </Show>{" "}
            </div>{" "}
            <Show when={state.error}>
              <p role="alert">加载工具失败。{state.error}</p>{" "}
              <Button
                type="button"
                onClick={() => {
                  setError("");
                  setAttempt(state.attempt + 1);
                }}
              >
                重试
              </Button>
            </Show>{" "}
            <Show when={state.matches.length > 0}>
              <ul class="tool-list">
                {" "}
                <For each={state.matches}>
                  {(tool) => {
                    return (
                      <>
                        <li>
                          {" "}
                          <Button
                            type="button"
                            aria-current={
                              state.selected?.name === tool.name
                                ? "true"
                                : undefined
                            }
                            disabled={state.saving}
                            onClick={() => {
                              setSelectedName(tool.name);
                              setNotice(null);
                            }}
                          >
                            {" "}
                            <code>{tool.name}</code>{" "}
                            <small>
                              {tool.featureDisabled
                                ? "Workspace 已关闭"
                                : tool.configured
                                  ? "可用"
                                  : "未配置"}
                            </small>{" "}
                          </Button>{" "}
                        </li>
                      </>
                    );
                  }}
                </For>{" "}
              </ul>
            </Show>{" "}
          </section>{" "}
          <Show when={state.selected}>
            <section class="tool-details" aria-labelledby="tool-detail-title">
              {" "}
              <h2 id="tool-detail-title">
                <code>{state.selected.name}</code>
              </h2>{" "}
              <Show when={state.selected.description}>
                <p>{state.selected.description}</p>
              </Show>{" "}
              <Show when={state.selected.parameters}>
                <h3>参数定义</h3>{" "}
                <pre>{JSON.stringify(state.selected.parameters, null, 2)}</pre>
              </Show>{" "}
              <Show when={state.coding}>
                <a href={workspacesPath}>管理 Workspace 和工具权限</a>
              </Show>{" "}
              <Show when={state.config && state.research}>
                <form onSubmit={save}>
                  {" "}
                  <h3>Research 设置</h3>{" "}
                  <fieldset disabled={state.saving} class="tool-config">
                    {" "}
                    <label>
                      Brave API 密钥
                      <input
                        name="braveApiKey"
                        type="password"
                        autocomplete="new-password"
                        placeholder={
                          state.config.hasBraveKey
                            ? "已设置，留空保留"
                            : "输入密钥"
                        }
                      />{" "}
                    </label>{" "}
                    <label>
                      <input name="clearBraveKey" type="checkbox" />{" "}
                      清除已保存的密钥
                    </label>{" "}
                    <label>
                      允许读取的 HTTPS 主机（每行一个）
                      <textarea
                        name="allowedHosts"
                        value={state.config.allowedHosts.join("\n")}
                      ></textarea>{" "}
                    </label>{" "}
                    <Button type="submit">
                      {state.saving ? "保存中…" : "保存配置"}
                    </Button>{" "}
                  </fieldset>{" "}
                </form>
              </Show>{" "}
              <Show when={state.notice}>
                <p role={state.notice.error ? "alert" : "status"}>
                  {state.notice.text}
                </p>
              </Show>{" "}
            </section>
          </Show>{" "}
        </div>{" "}
        <McpSettings
          onChange={() => setAttempt(state.attempt + 1)}
        ></McpSettings>{" "}
      </main>
    </>
  );
}
