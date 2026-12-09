import { createEffect, createSignal, createUniqueId, JSX, onCleanup } from "solid-js";
import { autoUpdate, computePosition, flip, offset, shift, size } from "@floating-ui/dom";
import Button from "./Button.tsx";

export default function ComposerDropdown(p: { label: string; trigger: JSX.Element; disabled?: boolean; children: JSX.Element }) {
  const id = createUniqueId();
  let trigger!: HTMLButtonElement, panel!: HTMLDivElement;
  const [open, setOpen] = createSignal(false);
  createEffect(() => { if (p.disabled) panel.hidePopover(); });
  createEffect(() => {
    if (!open()) return;
    let active = true;
    const stop = autoUpdate(trigger, panel, async () => {
      const { x, y } = await computePosition(trigger, panel, {
        placement: "top-start", strategy: "fixed",
        middleware: [offset(8), flip({ padding: 8 }), shift({ padding: 8 }), size({ padding: 8,
          apply({ availableHeight, availableWidth }) {
            panel.style.maxHeight = `${Math.max(0, availableHeight)}px`;
            panel.style.maxWidth = `${Math.max(0, availableWidth)}px`;
          } })],
      });
      if (active) Object.assign(panel.style, { left: `${x}px`, top: `${y}px` });
    });
    onCleanup(() => { active = false; stop(); });
  });
  return <>
    <Button ref={trigger} type="button" aria-label={p.label} title={p.label} disabled={p.disabled}
      popovertarget={id} aria-expanded={open()} aria-controls={id}>{p.trigger}</Button>
    <div ref={panel} id={id} popover class="composer-dropdown" aria-label={p.label}
      onToggle={e => setOpen(e.newState === "open")}
      onKeyDown={e => { if (e.key === "Escape") { panel.hidePopover(); trigger.focus(); } }}>
      {p.children}
    </div>
  </>;
}
