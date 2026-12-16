import Button from "./Button.tsx";
import AppearancePage, { applyAppearance } from "./AppearancePage.tsx";
import { render } from "solid-js/web";
import { Show, Switch, Match, onMount } from "solid-js";
import Layout, { Route } from "./Layout.tsx";
import ChatPage from "./ChatPage.tsx";
import Icon from "./Icon.tsx";
import { resolvePage } from "./routes.ts";
import ToolsPage from "./ToolsPage.tsx";
import WorkspacesPage from "./WorkspacesPage.tsx";
import SkillsPage from "./SkillsPage.tsx";
import HarnessesPage from "./HarnessesPage.tsx";
import WorkflowsPage from "./WorkflowsPage.tsx";
import UsagePage from "./UsagePage.tsx";
import { confirmation, finishConfirmation, notice } from "./notifications.ts";
import "./style.css";
import "./appearance.css";
const page: Route = resolvePage(location.pathname);
applyAppearance();
matchMedia("(prefers-color-scheme: dark)").addEventListener("change", applyAppearance);
window.addEventListener("storage", applyAppearance);
const title = page.kind.startsWith("provider")
  ? page.kind === "provider-list"
    ? "模型提供商"
    : page.kind === "provider-new"
      ? "新增提供商"
      : "编辑提供商"
  : ({
      tools: "工具清单",
      appearance: "外观",
      workspaces: "工作区",
      skills: "技能",
      harnesses: "Harness 清单",
      workflows: "工作流",
      usage: "用量分析",
    }[page.kind] ?? "页面不存在");
function App() {
  let dialog!: HTMLDialogElement;
  onMount(() => {
    if (page.kind === "chat")
      void import("./app.ts").then((m) => m.startChat(page));
    if (page.kind.startsWith("provider-"))
      void import("./settings.ts").then((m) => m.startSettings(page));
  });
  return (
    <>
      <Layout page={page}>
        {(toggle) => (
          <Show
            when={page.kind === "chat"}
            fallback={
              <Show
                when={
                  page.kind.startsWith("provider-") || page.kind === "missing" || page.kind === "appearance"
                }
                fallback={
                  <Switch>
                    <Match when={page.kind === "tools"}>
                      <ToolsPage navigationToggle={toggle} />
                    </Match>
                    <Match when={page.kind === "workspaces"}>
                      <WorkspacesPage navigationToggle={toggle} />
                    </Match>
                    <Match when={page.kind === "skills"}>
                      <SkillsPage navigationToggle={toggle} />
                    </Match>
                    <Match when={page.kind === "harnesses"}>
                      <HarnessesPage navigationToggle={toggle} />
                    </Match>
                    <Match when={page.kind === "workflows"}>
                      <WorkflowsPage navigationToggle={toggle} />
                    </Match>
                    <Match when={page.kind === "usage"}>
                      <UsagePage navigationToggle={toggle} />
                    </Match>
                  </Switch>
                }
              >
                <main id="settings">
                  <div class="settings-heading">
                    <div class="page-title">
                      {toggle()}
                      <h1>{title}</h1>
                    </div>
                    <Show when={page.kind.startsWith("provider-")}>
                      <a
                        class="button-link"
                        data-providers-back
                        href={
                          page.kind === "provider-list"
                            ? "/settings/providers/new"
                            : "/settings/providers"
                        }
                      >
                        <Icon
                          name={page.kind === "provider-list" ? "plus" : "back"}
                        />
                        {page.kind === "provider-list"
                          ? "添加提供商"
                          : "返回列表"}
                      </a>
                    </Show>
                  </div>
                  <Switch>
                    <Match when={page.kind === "appearance"}><AppearancePage /><p>安装应用：支持时会显示安装按钮，也可使用浏览器菜单中的“安装应用”或“添加到主屏幕”。</p></Match>
                    <Match when={page.kind.startsWith("provider-")}>
                      <div id="settings-status" class="feedback">
                        <span role="status" />
                        <span role="alert" />
                      </div>
                      <Show
                        when={page.kind === "provider-list"}
                        fallback={
                          <section
                            class="provider-detail"
                            aria-label="提供商详情"
                          >
                            <form id="settings-form" hidden />
                          </section>
                        }
                      >
                        <section id="provider-list" aria-label="提供商列表" />
                      </Show>
                    </Match>
                    <Match when={page.kind === "missing"}>
                      <p>
                        页面不存在。<a href="/">返回首页</a>
                      </p>
                    </Match>
                  </Switch>
                </main>
              </Show>
            }
          >
            <ChatPage navigationToggle={toggle} />
          </Show>
        )}
      </Layout>
      <Show when={notice()}>
        <div class="toast toast-end">
          <div role="status">{notice()}</div>
        </div>
      </Show>
      <Show when={confirmation()}>
        {(c) => {
          queueMicrotask(() => dialog?.showModal());
          return (
            <dialog
              ref={dialog}
              class="confirmation-panel"
              aria-labelledby="confirmation-title"
              onCancel={() => finishConfirmation(false)}
            >
              <h2 id="confirmation-title">{c().title}</h2>
              <p>{c().description}</p>
              <div class="modal-action">
                <Button type="button" autofocus onClick={() => finishConfirmation(false)}>取消</Button>
                <Button
                  type="button"
                  class="danger-action"
                  onClick={() => finishConfirmation(true)}
                >
                  {c().action ?? "确认"}
                </Button>
              </div>
            </dialog>
          );
        }}
      </Show>
    </>
  );
}
if (page.kind === "redirect")
  location.replace(page.to ?? "/settings/providers");
else {
  document.title =
    page.kind === "chat" ? "MinGo Agent" : title + " · MinGo Agent";
  render(() => <App />, document.getElementById("app")!);
}
