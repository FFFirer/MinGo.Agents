import { createEffect, onCleanup, onMount } from "solid-js";
import { createMutable } from "solid-js/store";
/** 迁移期页面状态适配器；新组件优先使用具名接口与 createSignal/createMemo。 */
export function createViewState<T extends object = Record<string, any>>() {
  const raw = {} as T;
  return { raw, state: createMutable(raw) };
}
export function effect(action: () => unknown) {
  createEffect(() => {
    const cleanup = action();
    if (typeof cleanup === "function") onCleanup(cleanup as () => void);
  });
}
export function mountEffect(action: () => unknown) {
  onMount(() => {
    const cleanup = action();
    if (typeof cleanup === "function") onCleanup(cleanup as () => void);
  });
}
