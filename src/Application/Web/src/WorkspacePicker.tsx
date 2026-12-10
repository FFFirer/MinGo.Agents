import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import ComposerPicker from "./ComposerPicker.tsx";
import DirectoryPickerDialog from "./DirectoryPickerDialog.tsx";
import { json } from "./api.ts";
export default function WorkspacePicker(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();
  let generation = 0;
  let disposed = false;
  createEffect(() => { props.viewKey; generation++; setError(""); setBrowsing(false); setSaving(false); });
  onCleanup(() => { disposed = true; generation++; });

  state.browsing = false;
  function setBrowsing(value) {
    state.browsing =
      typeof value === "function" ? value(state.browsing) : value;
  }
  state.saving = false;
  function setSaving(value) {
    state.saving = typeof value === "function" ? value(state.saving) : value;
  }
  state.error = "";
  function setError(value) {
    state.error = typeof value === "function" ? value(state.error) : value;
  }
  function closeDirectoryPicker() {
    setBrowsing(false);
  }
  async function add(path) {
    const ticket = generation;
    const onAdded = props.onAdded;
    setSaving(true);
    setError("");
    try {
      const result = await json("/settings/workspaces", "POST", {
        path,
        enable: !props.workspaces.enabled,
      });
      onAdded(result);
      if (!disposed && ticket === generation) closeDirectoryPicker();
    } catch (error) {
      if (!disposed && ticket === generation) setError(error.message);
    } finally {
      if (!disposed && ticket === generation) setSaving(false);
    }
  }
  return (
    <>
      {" "}
      <ComposerPicker
        viewKey={props.viewKey}
        kind="workspace"
        label="工作区"
        searchLabel="按名称或目录筛选工作区"
        items={[
          {
            id: "",
            name: "不使用工作区",
          },
          ...props.workspaces.items.map((item) => ({
            ...item,
            detail: item.root,
          })),
        ]}
        selectedId={props.selectedId}
        disabled={props.disabled}
        onSelect={props.onSelect}
        onAdd={
          props.disabled
            ? undefined
            : () => {
                setError("");
                setBrowsing(true);
              }
        }
      ></ComposerPicker>{" "}
      <Show when={state.browsing}>
        <DirectoryPickerDialog
          title="新增工作区"
          onSelect={add}
          onCancel={closeDirectoryPicker}
          busy={state.saving}
          error={state.error}
          status={state.saving ? "正在添加工作区…" : ""}
          confirmLabel={props.workspaces.enabled ? "添加工作区" : "启用并添加"}
        ></DirectoryPickerDialog>
      </Show>
    </>
  );
}
