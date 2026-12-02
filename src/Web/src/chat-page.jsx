import { Icon } from "./icon.jsx";
import { el, json } from "./api.js";
import { SidebarHome } from "./layout.jsx";
import { providersPath, sessionPath } from "./routes.js";

export function ChatSidebar({ sessionId }) {
  return <>
    <SidebarHome>MinGo Agent</SidebarHome>
    <nav class="primary-nav" aria-label="会话导航">
      <a class="sidebar-link" id="new" href="/" aria-current={!sessionId ? "page" : undefined}><Icon name="plus" />新会话</a>
    </nav>
    <nav aria-label="会话列表" id="sessions" />
    <div class="sidebar-footer">
      <a class="sidebar-link sidebar-settings" href={providersPath} aria-label="模型设置" title="模型设置">
        <Icon name="settings" />
      </a>
    </div>
  </>;
}

let linkRequest = 0;

export async function loadSessionLinks() {
  const sequence = ++linkRequest;
  const items = await json("/sessions");
  if (sequence !== linkRequest) return;
  const container = el("sessions");
  const existing = [...container.children];
  if (items.length === existing.length && items.every((item, index) =>
    existing[index].dataset.id === item.id && existing[index].dataset.title === item.title)) {
    items.forEach((item, index) => { existing[index].dataset.running = String(item.isRunning); });
    return;
  }
  const links = items.map(item => {
    const link = document.createElement("a");
    link.href = sessionPath(item.id);
    const title = document.createElement("span");
    title.className = "session-title";
    title.textContent = item.title;
    const indicator = document.createElement("span");
    indicator.className = "session-activity";
    indicator.hidden = true;
    indicator.setAttribute("aria-hidden", "true");
    link.append(title, indicator);
    link.dataset.id = item.id;
    link.dataset.title = item.title;
    link.dataset.running = String(item.isRunning);
    return link;
  });
  container.replaceChildren(...links);
}

export function ChatPage() {
  return <main class="chat-page">
      <header>
        <div><h1 id="title">新会话</h1><small id="provider" /></div>
        <div id="session-actions" class="session-actions" hidden>
          <button id="session-actions-trigger" type="button" aria-label="更多操作" title="更多操作"
            aria-expanded="false" aria-controls="session-actions-panel">⋯</button>
          <div id="session-actions-panel" class="session-actions-panel" hidden>
            <button id="rename" type="button">重命名</button>
            <button id="delete" type="button">删除</button>
          </div>
        </div>
      </header>
      <section id="transcript" aria-label="对话内容" tabIndex={0}>
        <div id="empty">
          <span class="mark">M</span>
          <h2>今天想聊什么？</h2>
        </div>
        <div id="messages" />
      </section>
      <footer>
        <div id="status" class="feedback"><span role="status" /><span role="alert" /></div>
        <p id="model-setup" hidden><span id="model-setup-message" /> <a href={providersPath}>前往模型设置</a></p>
        <form id="composer">
          <textarea name="text" id="prompt" aria-label="消息" placeholder="输入消息，Enter 发送，Shift + Enter 换行" maxLength={32000} rows={3} required />
          <div class="composer-actions">
            <div class="composer-selectors">
              <div id="models" />
              <div id="harness-preset" />
              <div id="workspace-select" hidden />
            </div>
            <button id="stop" type="button" hidden>停止</button>
            <button id="send" type="submit">发送<Icon name="send" /></button>
          </div>
          <div id="harness-status" role="status" />
        </form>
      </footer>
    </main>;
}
