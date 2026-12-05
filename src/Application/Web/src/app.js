import { renderComponent } from "./render-component.js";
import ModelPicker from "./ModelPicker.svelte";
import WorkspacePicker from "./WorkspacePicker.svelte";
import Transcript from "./Transcript.svelte";
import { el, json, request } from "./api.js";
import { loadSessionLinks } from "./session-links.js";
import { harnessPath, resolvePage, sessionPath } from "./routes.js";
import { confirmAction, notifySuccess } from "./notifications.js";
import { setFeedback } from "./feedback.js";
import { readTurn } from "./turn-stream.js";

const views = new Map();
let activeId = null;
let models = [];
let modelsLoaded = false;
let selectedModelId = "";
let selectedReasoningEffort = "";
let harnesses = [];
let harnessId;
const lastSessions = new Map();
let workspaces = { enabled: false, items: [] };

let navigation = 0;
let displayedId;

function view(id, scope = harnessId) {
  id = id ? scope + ":" + id : "draft:" + scope;
  if (!views.has(id)) views.set(id, { session: null, draft: "", attempts: [], workspaceId: "" });
  return views.get(id);
}

function syncSidebar() {
  for (const link of [el("new"), ...el("sessions").querySelectorAll("a")]) {
    const id = link.dataset.id ?? null;
    if (id === activeId) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
    const title = link.dataset.title;
    if (!id) continue;
    const status = views.get(harnessId + ":" + id)?.turn?.status ?? (link.dataset.running === "true" ? "running" : null);
    const indicator = link.querySelector(".session-activity");
    const label = status === "stopping" ? "正在停止" : "执行中";
    indicator.hidden = status !== "running" && status !== "stopping";
    indicator.title = indicator.hidden ? "" : label;
    if (indicator.hidden) link.removeAttribute("aria-label");
    else link.setAttribute("aria-label", title + "，" + label);
  }
}

function pendingApproval(state) {
  return state.session?.runs?.findLast(run => run.status === "waiting_for_human");
}

function syncControls() {
  const state = view(activeId);
  const busy = Boolean(state.loading || state.action || state.turn);
  const existing = activeId !== null;
  if (busy || !existing) el("rename-form").hidden = true;
  renderComponent(el("models"), ModelPicker, {
    models,
    selectedId: state.session?.modelId ?? selectedModelId,
    selectedEffort: existing ? state.session?.reasoningEffort ?? null : selectedReasoningEffort,
    disabled: busy || existing,
    onSelect: (id, effort) => {
      selectedModelId = id;
      selectedReasoningEffort = effort;
      syncControls();
    }
  });
  const harness = harnesses.find(item => item.harnessId === harnessId);
  const workspaceSelect = el("workspace-select");
  const workspaceId = existing ? state.session?.workspaceId ?? "" : state.workspaceId;
  const workspace = workspaces.items.find(item => item.id === workspaceId);
  workspaceSelect.hidden = !(existing ? state.session?.plan?.toolNames.some(name => name.startsWith("workspace_")) : harness?.supportsWorkspace);
  renderComponent(workspaceSelect, workspaceSelect.hidden ? null : WorkspacePicker, {
    workspaces, selectedId: workspaceId, disabled: existing || busy,
    onSelect: id => { state.workspaceId = id; syncControls(); },
    onAdded: result => {
      workspaces = result.workspaces;
      state.workspaceId = result.selectedId;
      syncControls();
    }
  });
  el("harness-status").textContent = !workspaceSelect.hidden && workspaceId && !workspace
    ? "工作区不可用"
    : harness?.missingTools.some(name => !name.startsWith("workspace_")) ? "部分 Harness 工具未配置" : "";
  el("prompt").readOnly = busy;
  const modelMissing = modelsLoaded && (existing
    ? Boolean(state.session && !models.some(model => model.id === state.session.modelId))
    : models.length === 0);
  el("model-setup").hidden = !modelMissing;
  el("model-setup-message").textContent = existing
    ? "此会话绑定的模型已不可用。你可以查看历史消息，或启用模型后开启新会话。"
    : "请先添加提供商并启用至少一个模型。";
  const approval = pendingApproval(state);
  const tool = approval?.tools?.find(item => item.status === "pending");
  el("approval").hidden = !tool;
  el("approval-tool").textContent = tool ? tool.call.name + "\n" + tool.call.arguments : "";
  el("approve-tool").disabled = el("deny-tool").disabled = busy || modelMissing;
  el("send").disabled = busy || Boolean(approval) || modelMissing || (existing ? !state.session : !selectedModelId || !harness);
  el("session-actions").hidden = !existing;
  el("session-actions-trigger").disabled = busy || !state.session;
  if (el("session-actions-trigger").disabled) setSessionActionsOpen(false);
  el("stop").hidden = !state.turn || state.turn.status !== "running";
  el("stop").disabled = state.turn?.controller.signal.aborted ?? false;
  setFeedback(el("status"), state.feedback?.text ?? "", state.feedback?.level);
  syncSidebar();
}

function show(state) {
  if (state !== view(activeId)) {
    syncSidebar();
    return;
  }
  el("title").textContent = state.session?.title ?? (activeId ? "会话" : "新会话");
  const route = state.session?.route;
  el("provider").textContent = [state.session?.modelId, route?.protocol].filter(Boolean).join(" · ");
  el("prompt").value = state.draft;
  const transcript = el("transcript");
  const follow = displayedId !== activeId ||
    transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight < 80;
  if (displayedId !== activeId) el("rename-form").hidden = true;
  displayedId = activeId;
  const messages = transcriptMessages(state);
  renderComponent(el("messages"), Transcript, { messages });
  el("empty").hidden = messages.length !== 0;
  if (follow) transcript.scrollTop = transcript.scrollHeight;
  syncControls();
}

function transcriptMessages(state) {
  const history = state.session?.messages ?? [];
  const runs = state.session?.runs ?? [];
  const completed = new Map();
  const attempts = new Map();
  const localById = new Map(state.attempts.map(turn => [turn.runId, turn]));
  let position = 0;

  function addAttempt(at, turn) {
    if (!attempts.has(at)) attempts.set(at, []);
    attempts.get(at).push(turn);
  }

  for (const run of runs) {
    if (run.status === "completed" && Number.isInteger(run.assistantMessageIndex)) {
      completed.set(run.assistantMessageIndex, run);
      position = run.assistantMessageIndex + 1;
    } else if (run.id !== state.turn?.runId) {
      const local = localById.get(run.id);
      addAttempt(local?.position ?? position, {
        prompt: run.input, text: run.output || local?.text,
        tools: run.status === "running" && local ? local.tools : run.tools,
        status: local?.status ?? run.status,
        error: local?.error, key: local?.key ?? run.id, runId: run.id
      });
    }
  }

  for (const turn of state.attempts) {
    if (!runs.some(run => run.id === turn.runId)) addAttempt(turn.position, turn);
  }

  const messages = [];
  function appendAttempt(turn) {
    messages.push({ role: "user", text: turn.prompt, key: turn.key + "-prompt" },
      { ...turn, role: "assistant" });
  }

  for (let index = 0; index <= history.length; index++) {
    for (const turn of attempts.get(index) ?? []) appendAttempt(turn);
    if (index === history.length) break;
    const run = completed.get(index);
    messages.push({ ...history[index], key: run?.id ?? history[index].key ?? "message-" + index,
      tools: run?.tools ?? history[index].tools ?? [] });
  }
  if (state.turn && !runs.some(run => run.id === state.turn.runId && run.status === "completed")) {
    appendAttempt(state.turn);
  }
  return messages;
}

async function refreshSessions() {
  if (!harnesses.some(item => item.harnessId === harnessId)) return;
  await loadSessionLinks(harnessId);
  syncSidebar();
}

async function navigate(id, push = false, nextHarnessId = harnessId) {
  const changed = nextHarnessId !== harnessId;
  if (changed) el("sessions").replaceChildren();
  harnessId = nextHarnessId;
  const path = id ? sessionPath(id, harnessId) : harnessPath(harnessId);
  el("harness-selector").value = harnessId;
  el("new").href = harnessPath(harnessId);
  sessionStorage.setItem("mingo.chatPath", path);
  if (id) lastSessions.set(harnessId, id);
  else lastSessions.delete(harnessId);
  if (changed) void refreshSessions().catch(() => {});
  setSessionActionsOpen(false);
  const sequence = ++navigation;
  activeId = id;
  if (push) history.pushState(null, "", path);
  const state = view(id);
  if (!id || state.session?.harnessId === harnessId) {
    show(state);
    return;
  }
  state.loading = sequence;
  state.feedback = { text: "正在加载会话…", level: "loading" };
  show(state);
  try {
    const session = await json("/sessions/" + id);
    if (sequence !== navigation) return;
    if (session.harnessId !== harnessId) throw new Error("此会话不属于当前 Harness。");
    state.session = session;
    state.feedback = null;
  } catch (error) {
    if (sequence === navigation) state.feedback = { text: error.message, level: "error" };
  } finally {
    if (state.loading === sequence) state.loading = false;
    if (sequence === navigation) show(state);
  }
}

function ordinaryClick(event) {
  return event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey;
}

el("new").onclick = event => {
  if (!ordinaryClick(event)) return;
  event.preventDefault();
  if (activeId !== null) void navigate(null, true);
  el("prompt").focus();
};
el("sessions").onclick = event => {
  const link = event.target.closest("a[data-id]");
  if (!link || !ordinaryClick(event)) return;
  event.preventDefault();
  if (activeId !== link.dataset.id || !view(activeId).session)
    void navigate(link.dataset.id, activeId !== link.dataset.id);
};

async function mutate(label, action) {
  const id = activeId;
  const state = view(id);
  if (!state.session || state.action || state.turn) return;
  state.action = true;
  state.feedback = { text: label, level: "loading" };
  show(state);
  try {
    await action(id, state);
    state.feedback = null;
    await refreshSessions();
  } catch (error) {
    state.feedback = { text: error.message, level: "error" };
  } finally {
    state.action = false;
    show(state);
  }
}

function setSessionActionsOpen(open, restoreFocus = false) {
  el("session-actions-panel").hidden = !open;
  const trigger = el("session-actions-trigger");
  trigger.setAttribute("aria-expanded", String(open));
  if (restoreFocus) trigger.focus();
}

el("session-actions-trigger").onclick = () => {
  setSessionActionsOpen(el("session-actions-panel").hidden);
};
for (const type of ["pointerdown", "focusin"]) {
  document.addEventListener(type, event => {
    if (!el("session-actions").contains(event.target)) setSessionActionsOpen(false);
  });
}
el("session-actions").onkeydown = event => {
  if (event.key !== "Escape" || el("session-actions-panel").hidden) return;
  event.preventDefault();
  setSessionActionsOpen(false, true);
};

function closeRename() {
  el("rename-form").hidden = true;
  el("session-actions-trigger").focus();
}

el("rename").onclick = () => {
  setSessionActionsOpen(false);
  const input = el("rename-title");
  input.value = view(activeId).session.title;
  el("rename-form").hidden = false;
  input.focus();
  input.select();
};
el("rename-cancel").onclick = closeRename;
el("rename-form").onkeydown = event => {
  if (event.key === "Escape") closeRename();
};
el("rename-form").onsubmit = event => {
  event.preventDefault();
  const title = el("rename-title").value;
  closeRename();
  void mutate("正在重命名会话…", async (id, state) => {
    state.session = await json("/sessions/" + id, "PATCH", { title });
    notifySuccess("会话名称已更新。");
  });
};
el("delete").onclick = async () => {
  setSessionActionsOpen(false, true);
  const idToDelete = activeId;
  const session = view(idToDelete).session;
  if (!session || !await confirmAction(`删除会话「${session.title}」？`, "会话及其消息将被永久删除。", "删除会话") || activeId !== idToDelete) return;
  void mutate("正在删除会话…", async id => {
    const scope = session.harnessId;
    await request("/sessions/" + id, "DELETE");
    views.delete(scope + ":" + id);
    if (lastSessions.get(scope) === id) lastSessions.delete(scope);
    notifySuccess("会话已删除。");
    if (activeId === id && harnessId === scope) {
      history.replaceState(null, "", harnessPath(harnessId));
      sessionStorage.setItem("mingo.chatPath", harnessPath(harnessId));
      await navigate(null);
    }
  });
};

el("prompt").oninput = () => { view(activeId).draft = el("prompt").value; };
el("stop").onclick = () => {
  const state = view(activeId);
  if (state.turn?.status !== "running") return;
  state.turn.status = "stopping";
  state.turn.controller.abort();
  show(state);
};
el("prompt").addEventListener("keydown", event => {
  if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
    event.preventDefault();
    if (!el("send").disabled) el("composer").requestSubmit();
  }
});

async function generate(id, state, submittedDraft, approval = null) {
  const prompt = approval?.run.input ?? submittedDraft.trim();
  const turn = {
    prompt, text: "", tools: [], runId: approval?.run.id, controller: new AbortController(),
    status: "running", position: state.session.messages.length
  };
  turn.key = "attempt-" + turn.position + "-" + state.attempts.length;
  state.turn = turn;
  state.feedback = null;
  show(state);
  let response;
  let refreshHistory = false;
  let restoreDraft = false;
  try {
    const base = "/sessions/" + id;
    const path = approval ? base + "/runs/" + approval.run.id + "/decision" : base + "/turns";
    const body = approval
      ? { id: approval.run.approvalId, revision: approval.run.revision, approved: approval.approved }
      : { text: prompt };
    response = await request(path, "POST", body, turn.controller.signal);
    await readTurn(response, update => {
      if (state.turn !== turn) return;
      if (update.type === "stage_start") turn.stageName = update.text;
      if (update.type === "stage_done") turn.stageName = null;
      if (update.type === "delta") turn.text += update.text;
      if (update.type === "final") turn.text = update.text;
      if (update.type === "approval_required") turn.status = "waiting_for_human";
      if (update.runId) turn.runId = update.runId;
      if (update.execution) {
        const index = turn.tools.findIndex(tool =>
          tool.sourceModelCallId === update.execution.sourceModelCallId && tool.call.id === update.execution.call.id);
        if (index === -1) turn.tools.push(update.execution);
        else turn.tools[index] = update.execution;
      }
      if (activeId === id) show(state);
    });
    if (turn.status !== "waiting_for_human") turn.status = "completed";
    state.feedback = null;
    refreshHistory = true;
    show(state);
  } catch (error) {
    const stopped = turn.controller.signal.aborted;
    restoreDraft = !approval && !stopped && !response;
    turn.status = stopped ? "stopped" : "failed";
    turn.error = stopped ? null : error.message;
    turn.tools = turn.tools.map(tool => tool.status === "running" ? { ...tool, status: "unknown" } : tool);
    show(state);
    refreshHistory = Boolean(approval || response) || stopped || error instanceof TypeError;
  }

  if (refreshHistory) {
    const previousCount = state.session.messages.length;
    try {
      state.session = await json("/sessions/" + id);
      if (state.session.messages.length > previousCount) {
        restoreDraft = false;
        state.feedback = null;
      }
    } catch {
      if (turn.status === "completed") {
        state.session.messages.push({ role: "user", text: prompt },
          { role: "assistant", text: turn.text, tools: turn.tools });
      }
      state.feedback = { text: "暂时无法确认最新历史，请刷新会话。", level: "error" };
    }
  }
  if (restoreDraft && !state.draft) state.draft = submittedDraft;
  if (turn.status === "failed" || turn.status === "stopped") state.attempts.push(turn);
  state.turn = null;
  show(state);
  void refreshSessions().catch(() => {});
}

function decideApproval(buttonId, approved) {
  if (el(buttonId).disabled) return;
  const id = activeId;
  const state = view(id);
  const run = pendingApproval(state);
  if (run) void generate(id, state, "", { run, approved });
}

el("approve-tool").onclick = () => decideApproval("approve-tool", true);
el("deny-tool").onclick = () => decideApproval("deny-tool", false);

el("composer").onsubmit = async event => {
  event.preventDefault();
  if (el("send").disabled) return;
  let id = activeId;
  let state = view(id);
  const submittedDraft = state.draft;
  const prompt = submittedDraft.trim();
  if (!prompt) return;
  state.draft = "";
  if (!id) {
    const draft = state;
    const sequence = navigation;
    const submittedHarnessId = harnessId;
    draft.action = true;
    draft.feedback = { text: "正在创建会话…", level: "loading" };
    show(draft);
    try {
      const session = await json("/sessions", "POST", {
        modelId: selectedModelId, harnessId: submittedHarnessId,
        reasoningEffort: selectedReasoningEffort || null,
        workspaceId: !el("workspace-select").hidden && workspaces.enabled ? state.workspaceId || null : null,
        title: Array.from(prompt).slice(0, 48).join("")
      });
      id = session.id;
      state = view(id, submittedHarnessId);
      state.session = session;
      draft.feedback = null;
      if (activeId === null && sequence === navigation) {
        activeId = id;
        const path = sessionPath(id, submittedHarnessId);
        history.pushState(null, "", path);
        sessionStorage.setItem("mingo.chatPath", path);
        lastSessions.set(submittedHarnessId, id);
      }
      void refreshSessions().catch(() => {});
    } catch (error) {
      if (!draft.draft) draft.draft = submittedDraft;
      draft.feedback = { text: error.message, level: "error" };
      return;
    } finally {
      draft.action = false;
      show(draft);
    }
  }
  await generate(id, state, submittedDraft);
};

export async function startChat(page) {
  window.setInterval(() => {
    if (!document.hidden) void refreshSessions().catch(() => {});
  }, 5000);
  try {
    harnesses = await json("/harnesses");
    const selector = el("harness-selector");
    selector.replaceChildren(...harnesses.map(item => new Option(item.name, item.harnessId)));
    const preferred = localStorage.getItem("mingo.harnessId");
    const defaultId = harnesses.find(item => item.isDefault)?.harnessId;
    if (!defaultId) throw new Error("服务端未配置默认 Harness。");
    let initialId = page.harnessId ?? (page.id
      ? (await json("/sessions/" + page.id)).harnessId
      : harnesses.find(item => item.harnessId === preferred)?.harnessId ?? defaultId);
    selector.onchange = () => {
      const next = selector.value;
      localStorage.setItem("mingo.harnessId", next);
      void navigate(lastSessions.get(next) ?? null, true, next);
    };
    selector.disabled = false;
    if (!harnesses.some(item => item.harnessId === initialId)) {
      initialId = defaultId;
      page = { kind: "chat" };
      view(null, initialId).feedback = { text: "找不到此 Harness，已打开默认 Harness。", level: "error" };
    }
    window.addEventListener("popstate", () => {
      const target = resolvePage(location.pathname);
      void navigate(target.id ?? null, false, target.harnessId ?? initialId);
    });
    history.replaceState(null, "", page.id ? sessionPath(page.id, initialId) : harnessPath(initialId));
    void navigate(page.id ?? null, false, initialId);
  } catch (error) {
    el("harness-status").textContent = error.message;
    el("send").disabled = true;
    return;
  }
  void json("/workspaces").then(items => {
    workspaces = items;
    syncControls();
  }).catch(() => {
    if (!el("workspace-select").hidden) el("harness-status").textContent = "无法加载工作区";
  });
  void json("/models").then(items => {
    models = items;
    modelsLoaded = true;
    selectedModelId = models[0]?.id ?? "";
    syncControls();
  }).catch(error => {
    const state = view(activeId);
    if (!state.feedback) state.feedback = { text: error.message, level: "error" };
    syncControls();
  });
}
