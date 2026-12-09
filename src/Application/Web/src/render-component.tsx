import { render } from "solid-js/web";
import { createSignal } from "solid-js";
const hosts = new WeakMap();
export function renderComponent(target, Component, props = {}) {
  const previous = hosts.get(target);
  if (previous?.Component === Component) {
    previous.setProps(props);
    return;
  }
  previous?.dispose();
  hosts.delete(target);
  if (!Component) return;
  const [value, setProps] = createSignal(props);
  target.replaceChildren();
  const dispose = render(() => <Component {...value()} />, target);
  hosts.set(target, {
    Component,
    setProps,
    dispose,
  });
}
export function mount(Component, { target, props }) {
  renderComponent(target, Component, props);
}
