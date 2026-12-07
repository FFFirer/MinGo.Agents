import { flushSync, mount } from "svelte";
import AppLayout from "./AppLayout.svelte";
import { resolvePage, providersPath } from "./routes.js";
import "./theme.css";
import "./app.css";
import "./settings.css";

const page = resolvePage(location.pathname);
const settings = () => import("./SettingsSidebar.svelte");
const pages = {
  chat: [() => import("./ChatPage.svelte"), () => import("./ChatSidebar.svelte"), "MinGo Agent"],
  tools: [() => import("./ToolsPage.svelte"), settings, "工具清单"],
  workspaces: [() => import("./WorkspacesPage.svelte"), settings, "工作区"],
  harnesses: [() => import("./HarnessesPage.svelte"), settings, "Harness 清单"],
  workflows: [() => import("./WorkflowsPage.svelte"), settings, "工作流"],
  usage: [() => import("./UsagePage.svelte"), settings, "用量分析"],
  missing: [() => import("./MissingPage.svelte"), () => import("./SidebarHome.svelte"), "页面不存在"]
};

if (page.kind === "redirect") {
  location.replace((page.to ?? providersPath) + location.search + location.hash);
} else {
  const [loadPage, loadSidebar, title] = pages[page.kind] ??
    [() => import("./SettingsPage.svelte"), settings, "模型提供商"];
  const [{ default: Content }, { default: Sidebar }] = await Promise.all([loadPage(), loadSidebar()]);
  document.title = title === "MinGo Agent" ? title : title + " · MinGo Agent";
  mount(AppLayout, { target: document.getElementById("app"), props: { Content, Sidebar, page } });
  flushSync();
  if (page.kind === "chat") (await import("./app.js")).startChat(page);
  if (page.kind.startsWith("provider-")) (await import("./settings.js")).startSettings(page);
}

if (import.meta.env.PROD && "serviceWorker" in navigator && window.isSecureContext) {
  navigator.serviceWorker.register("/sw.js").catch(error => {
    console.warn("Service worker registration failed", error);
  });
}
