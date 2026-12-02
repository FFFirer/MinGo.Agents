const el = id => document.getElementById(id);
let session = null;
let operation = null;
let busy = false;
let models = [];

async function request(path, method = "GET", body, signal) {
  const response = await fetch("/api" + path, {
    method, signal,
    headers: body === undefined ? {} : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  if (!response.ok) {
    const error = await response.json().catch(() => ({}));
    throw new Error(error.message || error.detail || `请求失败 (${response.status})`);
  }
  return response;
}

async function json(...args) {
  return (await request(...args)).json();
}

async function perform(action) {
  if (busy) return;
  busy = true;
  el("status").textContent = "";
  syncControls();
  try { await action(); }
  catch (error) {
    el("status").textContent = error.name === "AbortError" ? "已停止生成。" : error.message;
  } finally {
    busy = false;
    syncControls();
  }
}

function syncControls() {
  const locked = session !== null;
  el("models").disabled = busy || locked;
  el("prompt").readOnly = busy;
  el("send").disabled = busy || (!locked && models.length === 0);
  for (const id of ["new", "rename", "delete"]) el(id).disabled = busy;
  for (const button of el("sessions").querySelectorAll("button")) button.disabled = busy;
  el("rename").hidden = !locked;
  el("delete").hidden = !locked;
  el("stop").hidden = !operation;
}

function addMessage(role, text) {
  const card = document.createElement("article");
  card.className = "message " + (role === "user" ? "user" : "assistant");
  const label = document.createElement("strong");
  label.textContent = role === "user" ? "你" : "Agent";
  const content = document.createElement("div");
  content.textContent = text;
  card.append(label, content);
  el("messages").append(card);
  el("empty").hidden = true;
  return content;
}

function showSession(next) {
  session = next;
  el("title").textContent = next?.title ?? "新会话";
  el("messages").replaceChildren();
  el("empty").hidden = false;
  if (next && !models.some(model => model.id === next.modelId)) {
    el("models").append(new Option(next.modelId, next.modelId));
  }
  el("models").value = next?.modelId ?? models[0]?.id ?? "";
  el("provider").textContent = next?.modelId ?? "";
  for (const message of next?.messages ?? []) addMessage(message.role, message.text);
  for (const button of el("sessions").querySelectorAll("button")) {
    if (button.dataset.id === next?.id) button.setAttribute("aria-current", "true");
    else button.removeAttribute("aria-current");
  }
  scrollToEnd();
}

function scrollToEnd() {
  const transcript = el("transcript");
  transcript.scrollTop = transcript.scrollHeight;
}

async function refreshSessions() {
  const sessions = await json("/sessions");
  el("sessions").replaceChildren();
  for (const item of sessions) {
    const button = document.createElement("button");
    button.type = "button";
    button.textContent = item.title;
    button.dataset.id = item.id;
    if (item.id === session?.id) button.setAttribute("aria-current", "true");
    button.onclick = () => perform(async () => showSession(await json("/sessions/" + item.id)));
    el("sessions").append(button);
  }
}

async function readTurn(response, onEvent) {
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  let pending = "";
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) throw new Error("事件流已断开，请重新打开会话查看历史。");
      pending += value;
      let end;
      while ((end = pending.indexOf("\n\n")) !== -1) {
        const frame = pending.slice(0, end);
        pending = pending.slice(end + 2);
        if (!frame.startsWith("data: ")) continue;
        const event = JSON.parse(frame.slice(6));
        if (event.type === "done") return;
        if (event.type === "error") throw new Error(event.text);
        onEvent(event);
      }
    }
  } finally {
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}

el("new").onclick = () => perform(async () => {
  showSession(null);
  el("prompt").value = "";
  el("prompt").focus();
});
el("rename").onclick = () => perform(async () => {
  const title = window.prompt("会话名称", session.title);
  if (title === null) return;
  showSession(await json("/sessions/" + session.id, "PATCH", { title }));
  await refreshSessions();
});
el("delete").onclick = () => perform(async () => {
  if (!window.confirm(`删除会话「${session.title}」？`)) return;
  await request("/sessions/" + session.id, "DELETE");
  showSession(null);
  await refreshSessions();
});
el("example").onclick = () => {
  el("prompt").value = "/time";
  el("prompt").focus();
};
el("stop").onclick = () => operation?.abort();
el("prompt").addEventListener("keydown", event => {
  if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
    event.preventDefault();
    if (!busy) el("composer").requestSubmit();
  }
});
el("composer").onsubmit = event => {
  event.preventDefault();
  perform(async () => {
    const text = el("prompt").value.trim();
    if (!text) return;
    if (!session) {
      showSession(await json("/sessions", "POST", { modelId: el("models").value, title: Array.from(text).slice(0, 48).join("") }));
      await refreshSessions();
    }
    const saved = session;
    operation = new AbortController();
    syncControls();
    el("status").textContent = "正在生成…";
    addMessage("user", text);
    const reply = addMessage("assistant", "");
    try {
      const response = await request("/sessions/" + saved.id + "/turns", "POST", { text }, operation.signal);
      await readTurn(response, update => {
        if (update.type === "delta") reply.append(update.text);
        if (update.type === "tool") {
          const tool = document.createElement("div");
          tool.className = "tool";
          tool.textContent = update.text;
          reply.before(tool);
        }
        scrollToEnd();
      });
    } catch (error) {
      showSession(saved);
      throw error;
    } finally {
      operation = null;
    }

    el("prompt").value = "";
    el("status").textContent = "";
    session = await json("/sessions/" + saved.id);
    await refreshSessions();
    el("prompt").focus();
  });
};

perform(async () => {
  models = await json("/models");
  el("models").replaceChildren(...models.map(model => new Option(`${model.name} · ${model.provider}`, model.id)));
  await refreshSessions();
});
