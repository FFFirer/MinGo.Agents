import PwaActions from "./PwaActions.tsx";
import Button from "./Button.tsx";
import { JSX, Show, For, createSignal, onMount, onCleanup } from "solid-js";
import Icon from "./Icon.tsx";
export interface Route {
  kind: string;
  id?: string;
  target?: {
    session: string;
    run: string;
  };
  to?: string;
}
const links = [
  ["appearance", "外观"],
  ["providers", "模型提供商"],
  ["tools", "工具清单"],
  ["workspaces", "工作区"],
  ["skills", "技能"],
  ["harnesses", "Harness 清单"],
  ["workflows", "工作流"],
  ["usage", "用量分析"],
];
export default function Layout(p: {
  page: Route;
  children: (toggle: () => JSX.Element) => JSX.Element;
}) {
  let drawer!: HTMLDialogElement;
  const [online, setOnline] = createSignal(navigator.onLine),
    [open, setOpen] = createSignal(false);
  onMount(() => {
    const viewport = matchMedia("(max-width: 760px)");
    const sync = () => {
      drawer.close();
      setOpen(false);
      if (!viewport.matches) drawer.show();
    };
    sync();
    viewport.addEventListener("change", sync);
    const yes = () => setOnline(true),
      no = () => setOnline(false);
    window.addEventListener("online", yes);
    window.addEventListener("offline", no);
    onCleanup(() => {
      viewport.removeEventListener("change", sync);
      window.removeEventListener("online", yes);
      window.removeEventListener("offline", no);
    });
  });
  const toggle = () => (
    <Button
      class="btn drawer-toggle navigation-button"
      type="button"
      aria-label="打开侧边栏"
      aria-haspopup="dialog"
      aria-controls="app-navigation"
      aria-expanded={open()}
      onClick={() => {
        drawer.showModal();
        setOpen(true);
      }}
    >
      <Icon name="menu" />
    </Button>
  );
  return (
    <>
      <dialog
        ref={drawer}
        id="app-navigation"
        class="app-navigation"
        aria-label="侧边栏"
        onClose={() => setOpen(false)}
        onCancel={(e) => {
          if (!matchMedia("(max-width:760px)").matches) e.preventDefault();
        }}
        onClick={(e) => {
          if (
            matchMedia("(max-width:760px)").matches &&
            (e.target === drawer ||
              (e.target as HTMLElement).closest(
                "a[href],#new-harnesses button",
              ))
          )
            drawer.close();
        }}
      >
        <aside class="app-sidebar">
          <Button
            class="btn drawer-close navigation-button"
            aria-label="关闭侧边栏"
            onClick={() => drawer.close()}
          >
            <Icon name="close" />
          </Button>
          <Show
            when={p.page.kind === "chat"}
            fallback={
              <>
                <a
                  class="brand"
                  href={sessionStorage.getItem("mingo.chatPath") ?? "/"}
                >
                  <span class="mark">M</span>返回会话
                </a>
                <nav class="primary-nav" aria-label="设置项">
                  <For each={links}>
                    {([key, label]) => (
                      <a
                        class="sidebar-link"
                        href={"/settings/" + key}
                        aria-current={
                          p.page.kind.includes(
                            key.replace("providers", "provider"),
                          )
                            ? "page"
                            : undefined
                        }
                      >
                        {label}
                      </a>
                    )}
                  </For>
                </nav>
              </>
            }
          >
            <div class="brand">
              <span class="mark">M</span>MinGo Agent
            </div>
            <nav class="primary-nav" aria-label="会话导航">
              <Button
                class="btn sidebar-link"
                id="new"
                type="button"
                popovertarget="new-harnesses"
                disabled
              >
                <Icon name="plus" />
                新会话
              </Button>
              <div
                id="new-harnesses"
                popover
                aria-label="选择 Harness"
                role="group"
              />
            </nav>
            <nav aria-label="会话列表" id="sessions" />
            <div class="sidebar-footer">
              <PwaActions />
              <a
                class="sidebar-link sidebar-settings"
                href="/settings/providers"
                aria-label="模型设置"
                title="模型设置"
              >
                <Icon name="settings" />
              </a>
            </div>
          </Show>
        </aside>
      </dialog>
      <div
        classList={{
          "app-content": true,
          "chat-content": p.page.kind === "chat",
        }}
      >
        <Show when={!online()}>
          <p class="offline-banner" role="alert">
            当前处于离线状态。连接后可继续访问会话和设置数据。
          </p>
        </Show>
        {p.children(toggle)}
      </div>
    </>
  );
}
