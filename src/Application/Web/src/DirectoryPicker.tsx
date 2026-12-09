import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import { json } from "./api.ts";
import { untrack } from "solid-js";
import Icon from "./Icon.tsx";
export default function DirectoryPicker(props: {
  onSelect: (path: string) => void;
  onCancel: () => void;
  busy?: boolean;
  confirmLabel?: string;
}) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  state.request = {
    path: null,
    fill: true,
  };
  function setRequest(value) {
    state.request = typeof value === "function" ? value(state.request) : value;
  }
  state.listing = null;
  function setListing(value) {
    state.listing = typeof value === "function" ? value(state.listing) : value;
  }
  state.query = "";
  function setQuery(value) {
    state.query = typeof value === "function" ? value(state.query) : value;
  }
  state.typedPath = "";
  function setTypedPath(value) {
    state.typedPath =
      typeof value === "function" ? value(state.typedPath) : value;
  }
  state.error = "";
  function setError(value) {
    state.error = typeof value === "function" ? value(state.error) : value;
  }
  state.list = null;
  state.searchBox = null;
  function withTrailingSeparator(path) {
    const windowsPath = /^[a-z]:/i.test(path) || path.startsWith("\\\\");
    const separator = windowsPath ? "\\" : "/";
    if (path.endsWith(separator) || (windowsPath && path.endsWith("/")))
      return path;
    return path + separator;
  }
  effect(() => {
    void state.request;
    return untrack(() => {
      const controller = new AbortController();
      const suffix =
        state.request.path === null
          ? ""
          : "?path=" + encodeURIComponent(state.request.path);
      setListing(null);
      setError("");
      const timer = setTimeout(
        () =>
          json(
            "/settings/workspaces/directories" + suffix,
            "GET",
            undefined,
            controller.signal,
          )
            .then((result) => {
              if (controller.signal.aborted) return;
              setListing(result);
              if (state.request.fill)
                setTypedPath(withTrailingSeparator(result.path));
            })
            .catch((error) => {
              if (!controller.signal.aborted) setError(error.message);
            }),
        state.request.fill ? 0 : 150,
      );
      return () => {
        clearTimeout(timer);
        controller.abort();
      };
    });
  });
  Object.defineProperty(raw, "terms", {
    get: () => state.query.toLowerCase().trim().split(/\s+/).filter(Boolean),
  });
  Object.defineProperty(raw, "matches", {
    get: () =>
      state.listing?.items.filter((item) => {
        const name = item.name.toLowerCase();
        return state.terms.every((term) => {
          let index = 0;
          for (const char of term) {
            index = name.indexOf(char, index) + 1;
            if (index === 0) return false;
          }
          return true;
        });
      }) ?? [],
  });
  function navigate(next) {
    setTypedPath(withTrailingSeparator(next));
    setQuery("");
    setRequest({
      path: next,
      fill: true,
    });
  }
  function input(value) {
    setTypedPath(value);
    const separator = Math.max(value.lastIndexOf("/"), value.lastIndexOf("\\"));
    const parent =
      separator >= 0
        ? value.slice(0, separator + 1)
        : (state.listing?.path ?? state.request.path);
    setQuery(value.slice(separator + 1));
    if (parent !== state.request.path && parent !== state.listing?.path)
      setRequest({
        path: parent,
        fill: false,
      });
  }
  async function confirm() {
    const value = state.typedPath.trim();
    if (!value) return;
    if (
      state.listing &&
      (state.listing.path === value ||
        withTrailingSeparator(state.listing.path) === value)
    ) {
      props.onSelect(withTrailingSeparator(state.listing.path));
      return;
    }
    try {
      const result = await json(
        "/settings/workspaces/validate-directory?path=" +
          encodeURIComponent(value),
      );
      props.onSelect(withTrailingSeparator(result.path));
    } catch (error) {
      setError(error.message);
    }
  }
  function handleKey(event) {
    if ((props.busy === undefined ? false : props.busy) || event.isComposing)
      return;
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      props.onCancel();
    } else if (
      event.key === "ArrowUp" &&
      event.altKey &&
      state.listing?.parent != null
    ) {
      event.preventDefault();
      navigate(state.listing.parent);
    } else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      confirm();
    } else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      const rows = Array.from(state.list?.querySelectorAll("button") ?? []);
      const current = rows.indexOf(event.target);
      if (!rows.length || (current < 0 && event.target !== state.searchBox))
        return;
      event.preventDefault();
      if (current === 0 && event.key === "ArrowUp") state.searchBox?.focus();
      else
        (
          rows[
            Math.max(
              0,
              Math.min(
                rows.length - 1,
                current + (event.key === "ArrowDown" ? 1 : -1),
              ),
            )
          ] as HTMLElement
        )?.focus();
    }
  }
  return (
    <>
      {" "}
      <div
        role="group"
        aria-label="目录选择"
        class="host-directory-picker"
        onKeyDown={handleKey}
      >
        {" "}
        <div class="host-directory-row">
          {" "}
          <Button
            class="directory-up"
            type="button"
            aria-label="上一级"
            title="上一级 (Alt+↑)"
            disabled={
              (props.busy === undefined ? false : props.busy) ||
              state.listing?.parent == null
            }
            onClick={() => {
              state.searchBox?.focus();
              navigate(state.listing.parent);
            }}
          >
            {" "}
            <Icon name="folderUp"></Icon>{" "}
          </Button>{" "}
          <input
            ref={(v) => (state.searchBox = v)}
            aria-label="目录路径或筛选词"
            value={state.typedPath}
            placeholder="输入路径或筛选目录"
            autocomplete="off"
            onInput={(event) => input(event.currentTarget.value)}
            onKeyDown={(event) => {
              if (
                event.key !== "Enter" ||
                event.ctrlKey ||
                event.metaKey ||
                event.isComposing
              )
                return;
              event.preventDefault();
              if (state.query && state.matches.length)
                navigate(state.matches[0].path);
              else if (state.typedPath.trim()) navigate(state.typedPath.trim());
            }}
          />{" "}
        </div>{" "}
        <div class="directory-pane">
          {" "}
          <div class="directory-column">名称</div>{" "}
          <ul
            class="directory-list"
            ref={(v) => (state.list = v)}
            aria-label="当前目录列表"
          >
            {" "}
            <For each={state.matches}>
              {(item) => {
                return (
                  <>
                    <li>
                      {" "}
                      <Button
                        type="button"
                        onClick={() => {
                          state.searchBox?.focus();
                          navigate(item.path);
                        }}
                      >
                        {" "}
                        <span
                          class="directory-icon"
                          aria-hidden="true"
                        ></span>{" "}
                        <span class="directory-name" title={item.name}>
                          {item.name}
                        </span>{" "}
                      </Button>{" "}
                    </li>
                  </>
                );
              }}
            </For>{" "}
          </ul>{" "}
          <Show
            when={state.error}
            fallback={
              <>
                <Show
                  when={!state.listing}
                  fallback={
                    <>
                      <Show when={state.matches.length === 0}>
                        <p class="directory-message" role="status">
                          {state.query
                            ? "没有匹配的子目录。"
                            : "此目录没有子目录。"}
                        </p>
                      </Show>
                    </>
                  }
                >
                  <p class="directory-message" role="status">
                    正在读取目录…
                  </p>
                </Show>
              </>
            }
          >
            <p class="directory-message" role="alert">
              {state.error}
            </p>
          </Show>{" "}
        </div>{" "}
        <footer class="directory-actions">
          {" "}
          <Button
            type="button"
            disabled={props.busy === undefined ? false : props.busy}
            onClick={props.onCancel}
          >
            取消
          </Button>{" "}
          <Button
            class="directory-confirm"
            type="button"
            disabled={
              (props.busy === undefined ? false : props.busy) ||
              !state.typedPath.trim()
            }
            onClick={confirm}
          >
            {props.confirmLabel === undefined
              ? "选择此目录"
              : props.confirmLabel}
          </Button>{" "}
        </footer>{" "}
      </div>
    </>
  );
}
