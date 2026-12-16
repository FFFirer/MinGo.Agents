import Button from "./Button.tsx";
import Icon from "./Icon.tsx";
export default function ChatPage(p: {
  navigationToggle: () => import("solid-js").JSX.Element;
}) {
  return (
    <main class="chat-page">
      {" "}
      <header>
        {" "}
        <div class="page-title">
          {p.navigationToggle()}
          <div class="chat-heading">
            {" "}
            <span id="session-harness" hidden></span>{" "}
            <h1 id="title">新会话</h1>{" "}
          </div>{" "}
        </div>{" "}
        <div id="session-actions" class="session-actions" hidden>
          {" "}
          <Button
            id="session-actions-trigger"
            type="button"
            aria-label="更多操作"
            title="更多操作"
            aria-expanded="false"
            aria-controls="session-actions-panel"
          >
            ⋯
          </Button>{" "}
          <div id="session-actions-panel" class="session-actions-panel" hidden>
            {" "}
            <Button id="rename" type="button">
              重命名
            </Button>{" "}
            <Button id="delete" type="button">
              删除
            </Button>{" "}
          </div>{" "}
        </div>{" "}
      </header>{" "}
      <form id="rename-form" class="chat-rename" hidden>
        {" "}
        <label for="rename-title">会话名称</label>{" "}
        <input id="rename-title" required />{" "}
        <Button type="submit">保存名称</Button>{" "}
        <Button id="rename-cancel" type="button">
          取消
        </Button>{" "}
      </form>{" "}
      <section id="transcript" aria-label="对话内容" tabIndex={0}>
        {" "}
        <div id="empty">
          {" "}
          <span class="mark">M</span>{" "}
          <h2 id="empty-title">从侧栏新建会话</h2>{" "}
        </div>{" "}
        <div id="messages"></div>{" "}
      </section>{" "}
      <footer>
        {" "}
        <div id="status" class="feedback">
          {" "}
          <span role="status"></span> <span role="alert"></span>{" "}
        </div>{" "}
        <p id="model-setup" hidden>
          {" "}
          <span id="model-setup-message"></span>{" "}
          <a href="/settings/providers">前往模型设置</a>{" "}
        </p>{" "}
        <div id="human-interaction"></div>
        <section id="approval" aria-label="工具审批" hidden>
          {" "}
          <p>请确认待执行的工具及参数。</p> <pre id="approval-tool"></pre>{" "}
          <Button id="approve-tool" type="button">
            批准执行
          </Button>{" "}
          <Button id="deny-tool" type="button">
            拒绝执行
          </Button>{" "}
        </section>{" "}
        <div id="reconciliation"></div>
        <div id="remote-agent-panel" hidden></div>
        <section id="run-pause" aria-label="运行暂停" hidden>
          {" "}
          <p id="pause-reason"></p> <pre id="pause-tools" hidden></pre>{" "}
          <Button id="continue-run" type="button">
            继续运行
          </Button>{" "}
        </section>{" "}
        <form id="composer">
          <div id="composer-attachments"></div>

          {" "}
          <textarea
            name="text"
            id="prompt"
            aria-label="消息"
            maxLength={32000}
            rows={3}
          ></textarea>{" "}
          <div class="composer-actions">
            <div id="attachment-picker"></div>
            {" "}
            <div class="composer-selectors">
              {" "}
              <div id="models"></div>{" "}
              <div id="workspace-select" hidden></div>{" "}
              <div id="skill-select" hidden></div>
            </div>{" "}
            <Button id="stop" type="button" hidden>
              停止
            </Button>{" "}
            <Button id="send" type="submit" disabled>
              <span id="send-label">发送</span>
              <Icon name="send" />
            </Button>{" "}
          </div>{" "}
        </form>{" "}
        <div id="local-context-footer" class="composer-context-footer">
          <div id="session-context"></div>
          <div id="run-rules" hidden></div>
          <div id="steering-status" role="status" hidden></div>
          <div id="harness-status" role="status"></div>
        </div>
      </footer>{" "}
    </main>
  );
}
