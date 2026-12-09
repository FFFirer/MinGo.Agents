import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import ComposerPicker from "./ComposerPicker.tsx";
export default function ModelPicker(props: {
  models: import("./types.ts").Model[];
  selectedId: string;
  selectedEffort?: string;
  disabled?: boolean;
  selectedProtocol?: string;
  contextTokens?: number;
  onProtocol?: (protocol: string) => void;
  onSelect: (id: string, effort?: string) => void;
}) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  Object.defineProperty(raw, "items", {
    get: () =>
      props.models.map((model) => {
        const profile = model.id === props.selectedId ? model.protocols?.find(p => p.id === props.selectedProtocol) : undefined;
        const levels = profile?.reasoningEfforts ?? model.reasoningEfforts ?? [];
        const defaultEffort = profile?.defaultReasoningEffort ?? model.defaultReasoningEffort ?? "";
        const choices = [
          ...new Set(
            levels.includes(defaultEffort)
              ? levels
              : [defaultEffort, ...levels],
          ),
        ];
        return {
          ...model,
          options: levels.length
            ? choices.map((id) => ({
                id,
                name: id || "默认",
                detail: id && id === defaultEffort ? "默认" : undefined,
              }))
            : undefined,
        };
      }),
  });
  Object.defineProperty(raw, "selectedModel", {
    get: () => state.items.find((model) => model.id === props.selectedId),
  });
  Object.defineProperty(raw, "effort", {
    get: () =>
      props.selectedEffort || state.selectedModel?.defaultReasoningEffort || "",
  });
  Object.defineProperty(raw, "effortLabel", {
    get: () =>
      state.selectedModel?.options?.find((option) => option.id === state.effort)
        ?.name ??
      (state.effort ||
        (state.selectedModel?.options?.length ? "默认" : "不适用")),
  });
  Object.defineProperty(raw, "selectionParts", {
    get: () =>
      state.selectedModel
        ? [state.selectedModel.name, state.effortLabel, `${props.contextTokens ?? state.selectedModel.contextWindow ?? 32768} tokens`]
        : undefined,
  });
  return (
    <>
      {" "}
      <ComposerPicker
        items={state.items}
        selectedId={props.selectedId}
        selectionParts={state.selectionParts}
        selectedValue={state.effort}
        disabled={props.disabled}
        onSelect={(id, level) => props.onSelect(id, level)}
        kind="model"
        label="模型与推理强度"
        searchLabel="搜索模型或提供商"
      ></ComposerPicker>
      <Show when={props.onProtocol && state.selectedModel?.protocols?.length}>
        <label>调用协议 <select aria-label="调用协议" disabled={props.disabled} value={props.selectedProtocol ?? ""}
          onChange={e => props.onProtocol?.(e.currentTarget.value)}>
          <option value="" disabled>默认协议（首次运行绑定）</option>
          <For each={state.selectedModel?.protocols}>{(protocol: any) => <option value={protocol.id}>{protocol.id}</option>}</For>
        </select></label>
      </Show>
    </>
  );
}
