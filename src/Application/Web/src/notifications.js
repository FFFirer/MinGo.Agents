import { writable } from "svelte/store";
import { toast } from "svelte-sonner";

export const confirmation = writable(null);
let pending;

export function confirmAction(title, description, action = "确认") {
  if (pending) return Promise.resolve(false);
  const trigger = document.activeElement;
  return new Promise(resolve => {
    pending = accepted => {
      pending = undefined;
      confirmation.set(null);
      if (trigger instanceof HTMLElement && trigger.isConnected) trigger.focus();
      resolve(accepted);
    };
    confirmation.set({ title, description, action });
  });
}

export function finishConfirmation(accepted) {
  pending?.(accepted);
}

export function notifySuccess(message) {
  toast.success(message);
}
