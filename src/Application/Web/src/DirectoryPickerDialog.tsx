import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import DirectoryPicker from "./DirectoryPicker.tsx";
export default function DirectoryPickerDialog(props: any) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  state.dialog = null;
  const titleId = "directory-picker-title";
  effect(() => {
    if (!state.dialog) return;
    const element = state.dialog;
    element.showModal();
    return () => element.close();
  });
  return (
    <>
      {" "}
      <dialog
        ref={(v) => (state.dialog = v)}
        class="workspace-dialog directory-picker-dialog"
        aria-labelledby={titleId}
        onCancel={(event) => {
          event.preventDefault();
          if (!(props.busy === undefined ? false : props.busy))
            props.onCancel();
        }}
      >
        {" "}
        <h2 id={titleId}>{props.title}</h2>{" "}
        <Show when={props.error === undefined ? "" : props.error}>
          <p role="alert">{props.error === undefined ? "" : props.error}</p>
        </Show>{" "}
        <fieldset disabled={props.busy === undefined ? false : props.busy}>
          {" "}
          <DirectoryPicker
            onSelect={props.onSelect}
            onCancel={props.onCancel}
            busy={props.busy === undefined ? false : props.busy}
            confirmLabel={props.confirmLabel}
          ></DirectoryPicker>{" "}
        </fieldset>{" "}
        <Show when={props.status === undefined ? "" : props.status}>
          <p role="status">{props.status === undefined ? "" : props.status}</p>
        </Show>{" "}
      </dialog>
    </>
  );
}
