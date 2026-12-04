import { flushSync, mount, unmount } from "svelte";
import Host from "./ComponentHost.svelte";

const hosts = new WeakMap();

export function renderComponent(target, component, props) {
  if (!component) {
    const host = hosts.get(target);
    if (host) {
      unmount(host);
      hosts.delete(target);
    }
    return;
  }
  const host = hosts.get(target);
  if (host) {
    host.update({ component, props });
  } else {
    hosts.set(target, mount(Host, { target, props: { initial: { component, props } } }));
  }
  flushSync();
}
