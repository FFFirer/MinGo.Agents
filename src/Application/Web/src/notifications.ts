import { createSignal } from "solid-js";
export const [confirmation, setConfirmation] = createSignal(null);
export const [notice, setNotice] = createSignal("");
export function confirmAction(title, description = undefined, action = "确认") {
  if (confirmation()) return Promise.resolve(false);
  const options =
    typeof title === "object" ? title : { title, description, action };
  const trigger = document.activeElement;
  return new Promise((resolve) =>
    setConfirmation({
      ...options,
      resolve: (accepted) => {
        resolve(accepted);
        queueMicrotask(
          () => trigger?.isConnected && (trigger as HTMLElement).focus(),
        );
      },
    }),
  );
}
export function finishConfirmation(value) {
  confirmation()?.resolve(value);
  setConfirmation(null);
}
let timer;
export function notifySuccess(text) {
  setNotice(text);
  clearTimeout(timer);
  timer = setTimeout(() => setNotice(""), 4000);
}
