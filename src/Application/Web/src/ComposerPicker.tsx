import { createViewState, effect } from "./view-state.ts";
import Button from "./Button.tsx";
import { createEffect, onCleanup, Show, For } from "solid-js";

import Icon from "./Icon.tsx";
import { untrack } from "solid-js";
import {
  autoUpdate,
  computePosition,
  flip,
  offset,
  shift,
  size,
} from "@floating-ui/dom";
export default function ComposerPicker(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  state.open = false;
  function setOpen(value) {
    state.open = typeof value === "function" ? value(state.open) : value;
  }
  state.query = "";
  function setQuery(value) {
    state.query = typeof value === "function" ? value(state.query) : value;
  }
  state.root = null;
  state.trigger = null;
  state.panel = null;
  state.search = null;
  Object.defineProperty(raw, "selected", {
    get: () => props.items.find((item) => item.id === props.selectedId),
  });
  Object.defineProperty(raw, "expanded", {
    get: () => state.open && !props.disabled,
  });
  Object.defineProperty(raw, "showDisclosure", {
    get: () => props.kind !== "model" || !props.disabled,
  });
  Object.defineProperty(raw, "terms", {
    get: () => state.query.trim().toLowerCase().split(/\s+/).filter(Boolean),
  });
  Object.defineProperty(raw, "groups", {
    get: () =>
      (() => {
        const groups = new Map();
        for (const item of props.items) {
          const group = item.provider ?? "";
          const searchable =
            `${item.name} ${item.id} ${group} ${item.detail ?? ""}`.toLowerCase();
          if (!state.terms.every((term) => searchable.includes(term))) continue;
          if (!groups.has(group)) groups.set(group, []);
          groups.get(group).push(item);
        }
        return groups;
      })(),
  });
  function close(restoreFocus = false) {
    setOpen(false);
    setQuery("");
    if (restoreFocus) state.trigger?.focus();
  }
  async function choose(item) {
    if (item.unavailable) return;
    if (props.kind === "model") {
      if (item.id !== props.selectedId) props.onSelect(item.id);
    } else {
      const trigger = state.trigger;
      const viewKey = props.viewKey;
      const result = props.onSelect(item.id);
      close(true);
      await result;
      // Async saves temporarily disable the trigger. Restore lost keyboard focus
      // after saving, but never move focus from another control or session.
      if (viewKey === props.viewKey && !props.disabled && trigger?.isConnected && document.hasFocus() &&
          document.activeElement === document.body) trigger.focus();
    }
  }
  let viewKey = props.viewKey;
  effect(() => {
    if (props.disabled || viewKey !== props.viewKey) untrack(() => close());
    viewKey = props.viewKey;
  });
  effect(() => {
    if (!state.expanded || !state.trigger || !state.panel) return;
    const anchor = state.trigger;
    const popup = state.panel;
    const padding = 8;
    return autoUpdate(anchor, popup, async () => {
      const { x, y } = await computePosition(anchor, popup, {
        strategy: "fixed",
        placement: "top-end",
        middleware: [
          offset(6),
          flip({
            padding,
          }),
          shift({
            padding,
          }),
          size({
            padding,
            apply({ availableWidth, availableHeight, rects }) {
              popup.style.setProperty(
                "--picker-available-width",
                `${Math.max(0, availableWidth)}px`,
              );
              popup.style.setProperty(
                "--picker-available-height",
                `${Math.max(0, availableHeight)}px`,
              );
              popup.style.setProperty(
                "--picker-trigger-width",
                `${rects.reference.width}px`,
              );
            },
          }),
        ],
      });
      popup.style.left = `${x}px`;
      popup.style.top = `${y}px`;
    });
  });
  effect(() => {
    void state.expanded;
    void state.search;
    void state.root;
    return untrack(() => {
      if (!state.expanded) return;
      const initialFocus =
        state.search ??
        state.root?.querySelector(
          '.model-picker-option[aria-pressed="true"]',
        ) ??
        state.root?.querySelector(".model-picker-option");
      initialFocus?.focus({
        preventScroll: true,
      });
      function closeOutside(event) {
        if (!state.root?.contains(event.target)) close();
      }
      document.addEventListener("pointerdown", closeOutside);
      document.addEventListener("focusin", closeOutside);
      return () => {
        document.removeEventListener("pointerdown", closeOutside);
        document.removeEventListener("focusin", closeOutside);
      };
    });
  });
  function handleKey(event) {
    if (!state.expanded) return;
    if (event.key === "Escape") {
      event.preventDefault();
      close(true);
      return;
    }
    if (
      event.key === "Enter" &&
      event.target === state.search &&
      !event.isComposing
    ) {
      event.preventDefault();
      state.root.querySelector('.model-picker-option:not([aria-disabled="true"])')?.click();
      return;
    }
    if (
      event.target.type === "range" ||
      (event.key !== "ArrowDown" && event.key !== "ArrowUp")
    )
      return;
    const options = [...state.root.querySelectorAll(".model-picker-option")];
    if (!options.length) return;
    event.preventDefault();
    const index = options.indexOf(event.target);
    if (event.key === "ArrowDown")
      options[Math.min(index + 1, options.length - 1)].focus();
    else if (index > 0) options[index - 1].focus();
    else if (index === 0) (state.search ?? options[0]).focus();
    else options.at(-1).focus();
  }
  Object.defineProperty(raw, "selection", {
    get: () =>
      props.selectionParts?.join("，") ??
      state.selected?.name ??
      (props.selectedId
        ? props.selectedId + "（不可用）"
        : `选择${props.label}`),
  });
  Object.defineProperty(raw, "panelId", {
    get: () => `${props.kind}-picker-panel`,
  });
  return (
    <>
      {" "}
      <div
        class="model-picker"
        role="group"
        aria-label={props.label}
        ref={(v) => (state.root = v)}
        onKeyDown={handleKey}
      >
        {" "}
        <Button
          class="model-picker-trigger"
          type="button"
          ref={(v) => (state.trigger = v)}
          disabled={props.disabled}
          aria-label={`${props.label}：${state.selection}`}
          aria-expanded={state.showDisclosure ? state.expanded : undefined}
          aria-controls={state.showDisclosure ? state.panelId : undefined}
          aria-describedby={props.describedBy}
          onClick={() => {
            if (state.expanded) close();
            else {
              setOpen(true);
              props.onOpen?.();
            }
          }}
        >
          {" "}
          <Show
            when={props.selectionParts}
            fallback={
              <>
                <span>{state.selection}</span>{" "}
                <Show when={state.selected?.provider}>
                  <small>{state.selected.provider}</small>
                </Show>
              </>
            }
          >
            <span class="model-picker-selection">
              {" "}
              <For each={props.selectionParts}>
                {(part) => {
                  return (
                    <>
                      <span>{part}</span>
                    </>
                  );
                }}
              </For>{" "}
            </span>
          </Show>{" "}
          <Show when={state.showDisclosure}>
            <Icon name="chevron"></Icon>
          </Show>{" "}
        </Button>{" "}
        <div
          class="model-picker-panel"
          id={state.panelId}
          role="group"
          aria-label={`${props.label}列表`}
          ref={(v) => (state.panel = v)}
          hidden={!state.expanded}
        >
          {" "}
          <Show when={props.searchLabel}>
            <input
              type="search"
              ref={(v) => (state.search = v)}
              placeholder={props.searchLabel}
              aria-label={props.searchLabel}
              value={state.query}
              onInput={(event) => setQuery(event.currentTarget.value)}
            />
          </Show>{" "}
          <div
            classList={{
              "model-picker-columns": props.kind === "model",
            }}
          >
            {" "}
            <div
              class="model-picker-results"
              role="group"
              aria-label={props.kind === "model" ? "模型" : props.label}
            >
              {" "}
              <Show when={!state.groups.size && !props.hideEmpty}>
                <p role="status">
                  {props.items.length
                    ? `没有匹配的${props.label}。`
                    : `没有可用${props.label}。`}
                </p>
              </Show>{" "}
              <For each={[...state.groups]}>
                {([provider, entries]) => {
                  return (
                    <>
                      <div
                        role={provider ? "group" : undefined}
                        aria-label={provider || undefined}
                      >
                        {" "}
                        <Show when={provider}>
                          <h3>{provider}</h3>
                        </Show>{" "}
                        <For each={entries}>
                          {(model) => {
                            return (
                              <>
                                <Button
                                  class="model-picker-option"
                                  type="button"
                                  aria-pressed={model.id === props.selectedId}
                                  aria-disabled={model.unavailable ? "true" : undefined}
                                  onClick={() => choose(model)}
                                >
                                  {" "}
                                  <span>
                                    {model.name}
                                    <Show when={model.detail}>
                                      <small class="picker-option-detail">
                                        {model.detail}
                                      </small>
                                    </Show>
                                  </span>{" "}
                                  <Show when={model.id === props.selectedId}>
                                    <Icon name="check"></Icon>
                                  </Show>{" "}
                                </Button>
                              </>
                            );
                          }}
                        </For>{" "}
                      </div>
                    </>
                  );
                }}
              </For>{" "}
            </div>{" "}
            <Show when={props.kind === "model"}>
              <div
                class="model-picker-efforts"
                role="group"
                aria-label="推理强度"
              >
                {" "}
                <span>推理强度</span>{" "}
                <Show
                  when={state.selected?.options?.length}
                  fallback={
                    <>
                      <small>{state.selected ? "不适用" : "请选择模型"}</small>
                    </>
                  }
                >
                  {(() => {
                    const options = state.selected.options;
                    const activeIndex = options.findIndex(
                      (option) =>
                        option.id ===
                        (props.selectedValue === undefined
                          ? ""
                          : props.selectedValue),
                    );
                    const defaultIndex = options.findIndex(
                      (option) =>
                        option.id ===
                        (state.selected.defaultReasoningEffort ?? ""),
                    );
                    const index =
                      activeIndex >= 0
                        ? activeIndex
                        : Math.max(0, defaultIndex);
                    const option = options[index];
                    const valueLabel = option.detail
                      ? `${option.name}（${option.detail}）`
                      : option.name;
                    return (
                      <>
                        {" "}
                        <div class="model-picker-effort-scale">
                          {" "}
                          <Show when={options.length > 1}>
                            <input
                              type="range"
                              min="0"
                              max={options.length - 1}
                              step="1"
                              value={index}
                              aria-label={`${state.selected.name} 的推理强度`}
                              aria-orientation="vertical"
                              aria-valuetext={valueLabel}
                              onInput={(event) =>
                                props.onSelect(
                                  state.selected.id,
                                  options[event.currentTarget.valueAsNumber].id,
                                )
                              }
                            />
                          </Show>{" "}
                          <div class="model-picker-effort-stops">
                            {" "}
                            <For each={options.toReversed()}>
                              {(stop) => {
                                return (
                                  <>
                                    <Button
                                      type="button"
                                      aria-pressed={stop.id === option.id}
                                      onClick={() =>
                                        props.onSelect(
                                          state.selected.id,
                                          stop.id,
                                        )
                                      }
                                    >
                                      {stop.name}
                                      <Show when={stop.detail}>
                                        （{stop.detail}）
                                      </Show>{" "}
                                    </Button>
                                  </>
                                );
                              }}
                            </For>{" "}
                          </div>{" "}
                        </div>
                      </>
                    );
                  })()}
                </Show>{" "}
              </div>
            </Show>{" "}
            {props.children}
          </div>{" "}
          <Show when={props.onAdd}>
            <Button
              class="picker-add"
              type="button"
              onClick={() => {
                close(true);
                props.onAdd();
              }}
            >
              {" "}
              <Icon name="plus"></Icon>新增工作区
            </Button>
          </Show>{" "}
        </div>{" "}
      </div>
    </>
  );
}
