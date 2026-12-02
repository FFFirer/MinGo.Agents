import { render } from "preact";
import { AppLayout, SidebarHome } from "./layout.jsx";
import { ChatPage, ChatSidebar } from "./chat-page.jsx";
import { ToolsPage } from "./tools-page.jsx";
import { WorkspacesPage } from "./workspaces-page.jsx";
import { HarnessesPage } from "./harnesses-page.jsx";
import { SettingsPage, SettingsSidebar } from "./settings-page.jsx";
import { resolvePage, providersPath } from "./routes.js";
import "./app.css";
import { UsagePage } from "./usage-page.jsx";
import "./settings.css";

const root = document.getElementById("app");
const page = resolvePage(location.pathname);

if (page.kind === "usage") {
  document.title = "用量分析 · MinGo Agent";
  render(<AppLayout sidebar={<SettingsSidebar page={page} />}><UsagePage /></AppLayout>, root);
} else if (page.kind === "redirect") {
  location.replace(page.to ? page.to + location.search + location.hash : providersPath);
} else if (page.kind === "chat") {
  render(<AppLayout sidebar={<ChatSidebar sessionId={page.id} />}><ChatPage /></AppLayout>, root);
  const { startChat } = await import("./app.js");
  startChat(page.id);
} else if (page.kind === "tools") {
  document.title = "工具清单 · MinGo Agent";
  render(<AppLayout sidebar={<SettingsSidebar page={page} />}><ToolsPage /></AppLayout>, root);
} else if (page.kind === "workspaces") {
  document.title = "工作区 · MinGo Agent";
  render(<AppLayout sidebar={<SettingsSidebar page={page} />}><WorkspacesPage /></AppLayout>, root);
} else if (page.kind === "harnesses") {
  document.title = "Harness 清单 · MinGo Agent";
  render(<AppLayout sidebar={<SettingsSidebar page={page} />}><HarnessesPage /></AppLayout>, root);
} else if (page.kind !== "missing") {
  document.title = "设置 · MinGo Agent";
  render(<AppLayout sidebar={<SettingsSidebar page={page} />}><SettingsPage page={page} /></AppLayout>, root);
  const { startSettings } = await import("./settings.js");
  startSettings(page);
} else {
  render(<AppLayout sidebar={<SidebarHome>MinGo Agent</SidebarHome>}><main class="missing-page"><h1>页面不存在</h1><a href="/">返回会话</a></main></AppLayout>, root);
}
