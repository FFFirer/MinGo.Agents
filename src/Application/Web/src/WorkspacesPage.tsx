import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { json } from "./api.ts";
import Icon from "./Icon.tsx";
import DirectoryPickerDialog from "./DirectoryPickerDialog.tsx";
import { untrack } from "solid-js";
export default function WorkspacesPage(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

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
  state.query = "";
  function setQuery(value) {
    state.query = typeof value === "function" ? value(state.query) : value;
  }
  state.selectedId = null;
  function setSelectedId(value) {
    state.selectedId =
      typeof value === "function" ? value(state.selectedId) : value;
  }
  state.original = null;
  function setOriginal(value) {
    state.original =
      typeof value === "function" ? value(state.original) : value;
  }
  state.picking = false;
  function setPicking(value) {
    state.picking = typeof value === "function" ? value(state.picking) : value;
  }
  state.validating = false;
  function setValidating(value) {
    state.validating =
      typeof value === "function" ? value(state.validating) : value;
  }
  effect(() => {
    return untrack(() => {
      const controller = new AbortController();
      json("/settings/workspaces", "GET", undefined, controller.signal)
        .then(setConfig)
        .catch((error) => {
          if (!controller.signal.aborted)
            setNotice({
              text: error.message,
              error: true,
            });
        });
      return () => controller.abort();
    });
  });
  Object.defineProperty(raw, "search", {
    get: () => state.query.trim().toLowerCase(),
  });
  Object.defineProperty(raw, "matches", {
    get: () =>
      (state.config?.items ?? []).filter((item) =>
        [item.name, item.root].some((value) =>
          value.toLowerCase().includes(state.search),
        ),
      ),
  });
  Object.defineProperty(raw, "selected", {
    get: () => state.config?.items.find((item) => item.id === state.selectedId),
  });
  function back() {
    if (state.selected?.isNew) {
      setConfig((current) => ({
        ...current,
        items: current.items.filter((item) => item.id !== state.selected.id),
      }));
    } else if (state.original) {
      change(state.original.id, state.original);
    }
    setOriginal(null);
    setSelectedId(null);
    setPicking(false);
    setNotice(null);
  }
  function change(id, fields) {
    setConfig((current) => ({
      ...current,
      items: current.items.map((item) =>
        item.id === id
          ? {
              ...item,
              ...fields,
            }
          : item,
      ),
    }));
  }
  function add() {
    const id = crypto.randomUUID();
    setConfig((current) => ({
      ...current,
      items: [
        ...current.items,
        {
          id,
          name: "",
          root: "",
          isNew: true,
        },
      ],
    }));
    setQuery("");
    setSelectedId(id);
  }
  async function save(event) {
    event.preventDefault();
    const missingDirectory = state.config.items.find(
      (item) => !item.root.trim(),
    );
    if (missingDirectory) {
      setQuery("");
      setSelectedId(missingDirectory.id);
      setNotice({
        text: "请选择工作区目录。",
        error: true,
      });
      return;
    }
    setSaving(true);
    setNotice(null);
    try {
      setConfig(await json("/settings/workspaces", "PUT", state.config));
      setSelectedId(null);
      setOriginal(null);
      setPicking(false);
      setNotice({
        text: "工作区设置已保存。",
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
  async function validateDirectory() {
    setValidating(true);
    setNotice(null);
    try {
      const result = await json(
        "/settings/workspaces/validate-directory?path=" +
          encodeURIComponent(state.selected.root),
      );
      change(state.selected.id, {
        root: result.path,
      });
      setNotice({
        text: "目录有效，已转换为 Host 绝对路径。",
      });
    } catch (error) {
      setNotice({
        text: error.message,
        error: true,
      });
    } finally {
      setValidating(false);
    }
  }
  return (
    <>
      {" "}
      <main id="settings">
        {" "}
        <div class="settings-heading">
          {" "}
          <div class="page-title">
            {props.navigationToggle?.()}
            <h1>
              {state.selected
                ? state.selected.isNew
                  ? "新增工作区"
                  : "编辑工作区"
                : "工作区"}
            </h1>
          </div>{" "}
          <Show
            when={state.selected}
            fallback={
              <>
                <Show when={state.config?.enabled}>
                  <Button type="button" disabled={state.saving} onClick={add}>
                    <Icon name="plus"></Icon>添加工作区
                  </Button>
                </Show>
              </>
            }
          >
            <Button
              type="button"
              disabled={state.saving || state.validating}
              onClick={back}
            >
              <Icon name="back"></Icon>返回列表
            </Button>
          </Show>{" "}
        </div>{" "}
        <div id="settings-status" class="feedback">
          {" "}
          <span role="status">
            {state.notice?.error
              ? ""
              : (state.notice?.text ??
                (!state.config ? "正在加载工作区…" : ""))}
          </span>{" "}
          <span role="alert">
            {state.notice?.error ? state.notice.text : ""}
          </span>{" "}
        </div>{" "}
        <Show when={state.config && !state.selected}>
          <section class="provider-detail" aria-label="工作区列表">
            {" "}
            <form class="workspace-toolbar" onSubmit={save}>
              {" "}
              <label>
                <input
                  type="checkbox"
                  checked={state.config.enabled}
                  disabled={state.saving}
                  onChange={(event) =>
                    setConfig({
                      ...state.config,
                      enabled: event.currentTarget.checked,
                    })
                  }
                />{" "}
                启用 Workspace
              </label>{" "}
              <Button type="submit" disabled={state.saving}>
                {state.saving ? "保存中…" : "保存设置"}
              </Button>{" "}
            </form>{" "}
            <Show when={state.config.enabled}>
              <label class="tool-search">
                筛选工作区
                <input
                  type="search"
                  value={state.query}
                  placeholder="按名称或目录筛选"
                  onInput={(event) => setQuery(event.currentTarget.value)}
                />
              </label>{" "}
              <ul class="provider-list">
                {" "}
                <For each={state.matches}>
                  {(item) => {
                    return (
                      <>
                        <li>
                          {" "}
                          <div>
                            <strong>{item.name}</strong>
                            <small>{item.root}</small>
                          </div>{" "}
                          <Button
                            type="button"
                            disabled={state.saving}
                            aria-label={`编辑 ${item.name}`}
                            onClick={() => {
                              setOriginal(item);
                              setSelectedId(item.id);
                              setNotice(null);
                            }}
                          >
                            编辑
                          </Button>{" "}
                        </li>
                      </>
                    );
                  }}
                </For>{" "}
              </ul>{" "}
              <Show when={state.matches.length === 0}>
                <p role="status">
                  {state.search ? "没有匹配的工作区。" : "尚未添加工作区。"}
                </p>
              </Show>
            </Show>{" "}
          </section>
        </Show>{" "}
        <Show when={state.selected}>
          <section class="provider-detail" aria-label="工作区详情">
            {" "}
            <form id="settings-form" class="workspace-form" onSubmit={save}>
              {" "}
              <fieldset
                class="provider-fields"
                disabled={state.saving || state.validating}
              >
                {" "}
                <label>
                  名称
                  <input
                    value={state.selected.name}
                    placeholder={state.selected.isNew ? "可留空" : undefined}
                    onInput={(event) =>
                      change(state.selected.id, {
                        name: event.currentTarget.value,
                      })
                    }
                  />
                </label>{" "}
                <div class="workspace-directory">
                  {" "}
                  <label for="workspace-root">目录</label>{" "}
                  <div class="workspace-path-field">
                    {" "}
                    <input
                      id="workspace-root"
                      value={state.selected.root}
                      readOnly={!state.selected.isNew}
                      onInput={(event) =>
                        change(state.selected.id, {
                          root: event.currentTarget.value,
                        })
                      }
                    />{" "}
                    <Show when={state.selected.isNew}>
                      <Button
                        type="button"
                        aria-haspopup="dialog"
                        onClick={() => setPicking(true)}
                      >
                        浏览
                      </Button>{" "}
                      <Button
                        type="button"
                        disabled={!state.selected.root.trim()}
                        onClick={validateDirectory}
                      >
                        校验路径
                      </Button>
                    </Show>{" "}
                  </div>{" "}
                </div>{" "}
              </fieldset>{" "}
              <div class="provider-actions">
                {" "}
                <Button
                  type="button"
                  disabled={state.saving || state.validating}
                  onClick={back}
                >
                  取消
                </Button>{" "}
                <Button
                  type="submit"
                  disabled={state.saving || state.validating}
                >
                  {state.saving ? "保存中…" : "保存工作区"}
                </Button>{" "}
              </div>{" "}
            </form>{" "}
          </section>
        </Show>{" "}
        <Show when={state.picking && state.selected?.isNew}>
          <DirectoryPickerDialog
            title="选择文件夹"
            onCancel={() => setPicking(false)}
            onSelect={(root) => {
              change(state.selected.id, {
                root,
              });
              setNotice(null);
              setPicking(false);
            }}
          ></DirectoryPickerDialog>
        </Show>{" "}
      </main>
    </>
  );
}
