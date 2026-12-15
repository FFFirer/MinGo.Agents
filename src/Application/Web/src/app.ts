import { renderComponent } from "./render-component.tsx";
import HumanInteractionPanel from "./HumanInteractionPanel.tsx";
import ModelPicker from "./ModelPicker.tsx";
import AttachmentPicker from "./AttachmentPicker.tsx";
import SessionContext from "./SessionContext.tsx";
import WorkspacePicker from "./WorkspacePicker.tsx";
import ReconciliationPanel from "./ReconciliationPanel.tsx";
import Transcript from "./Transcript.tsx";
import RemoteAgentPanel from "./RemoteAgentPanel.tsx";
import { el, json, request } from "./api.ts";
import { loadSessionLinks } from "./session-links.ts";
import { resolvePage, sessionPath } from "./routes.ts";
import { confirmAction, notifySuccess } from "./notifications.ts";
import { setFeedback } from "./feedback.ts";
import { readTurn, StreamDisconnected } from "./turn-stream.ts";

const views = new Map();
let activeId = null;
let models = [];
let modelsLoaded = false;
let selectedModelId = "";
let selectedReasoningEffort = "";
let harnesses = [];
let remoteAgents = [];
let harnessError = "";
let workspaces = { enabled: false, items: [] };

let navigation = 0;
let displayedId;

function view(id) {
  if (!views.has(id))
    views.set(id, { session: null, draft: "", attempts: [], workspaceId: "", harnessId: harnesses[0]?.harnessId });
  return views.get(id);
}

function harnessName(id) {
  return harnesses.find((item) => item.harnessId === id)?.name ?? id;
}

function selectProfileModel(harness) {
  const allowed = models.filter(model => !harness?.models?.length || harness.models.includes(model.id));
  const preferred = allowed.find(model => model.id === harness?.defaultModel)
    ?? allowed.find(model => model.id === selectedModelId) ?? allowed[0];
  if (preferred && preferred.id !== selectedModelId) { selectedModelId = preferred.id; selectedReasoningEffort = ""; }
}

function syncSidebar() {
  for (const link of el("sessions").querySelectorAll("a")) {
    const id = link.dataset.id ?? null;
    if (id === activeId) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
    const title = link.dataset.title;
    if (!id) continue;
    const status =
      views.get(id)?.turn?.status ??
      (link.dataset.running === "true" ? "running" : null);
    const indicator = link.querySelector(".session-activity");
    const label = status === "stopping" ? "正在停止" : "执行中";
    indicator.hidden = status !== "running" && status !== "stopping";
    indicator.title = indicator.hidden ? "" : label;
    if (indicator.hidden) link.removeAttribute("aria-label");
    else link.setAttribute("aria-label", title + "，" + label);
  }
}

function pendingApproval(state) {
  return state.session?.runs?.findLast(
    (run) => run.status === "waiting_for_human",
  );
}

function syncControls() {
  const state = view(activeId);
  const remoteBackendId = state.session?.remote?.backendId ?? state.remoteBackendId;
  const isRemote = Boolean(remoteBackendId);
  el("remote-agent-panel").hidden = !isRemote;
  el("composer").hidden = isRemote;
  el("local-context-footer").hidden = isRemote;
  if (isRemote) {
    for (const id of ["session-context", "attachment-picker", "models", "workspace-select", "reconciliation", "human-interaction"])
      renderComponent(el(id), null);
    for (const id of ["approval", "run-pause", "model-setup"]) el(id).hidden = true;
    const sequence = navigation;
    renderComponent(el("remote-agent-panel"), RemoteAgentPanel, {
      session: state.session, backend: remoteAgents.find(item => item.id === remoteBackendId), loading: Boolean(state.loading),
      onSession: session => {
        const target = state.session ? state : view(session.id);
        if (!target.session || session.revision >= target.session.revision) target.session = session;
        if (!state.session && views.get(null) === state && activeId === null && navigation === sequence) {
          activeId = session.id;
          history.pushState(null, "", sessionPath(session.id));
          sessionStorage.setItem("mingo.chatPath", sessionPath(session.id));
        }
        show(target); void refreshSessions().catch(() => {});
      },
    });
    el("session-actions").hidden = activeId === null;
    el("session-actions-trigger").disabled = Boolean(state.loading);
    setFeedback(el("status"), state.feedback?.text ?? "", state.feedback?.level);
    syncSidebar();
    return;
  }
  renderComponent(el("remote-agent-panel"), null);
  const busy = Boolean(state.loading || state.action || state.turn);
  const existing = activeId !== null;
  const savedProfile = state.session?.plan?.profile;
  const profileMismatch = Boolean(existing && savedProfile && harnesses.length &&
    !harnesses.some(item => item.profile?.executionId === savedProfile.executionId));
  renderComponent(el("session-context"), SessionContext, {
    sessionId: activeId, revision: state.session?.revision, busy,
    onBusy: value => { state.action = value; show(state); },
    onCompressed: session => { state.session = session; show(state); },
  });
  renderComponent(el("attachment-picker"), AttachmentPicker, {
    files: state.attachments ?? [], disabled: busy || state.uploading,
    previewHost: el("composer-attachments"),
    allowed: (() => { const model = models.find(m => m.id === (state.session?.modelId ?? selectedModelId)); return (model?.protocols?.find(p => p.id === state.session?.route?.protocol) ?? model?.protocols?.[0])?.inputModalities ?? ["text"]; })(),
    onChange: files => { state.attachments = files; show(state); },
    onBusy: uploading => { state.uploading = uploading; show(state); },
  });
  if (busy || !existing) el("rename-form").hidden = true;
  renderComponent(el("models"), ModelPicker, {
    models: (() => { const allowed = existing ? state.session?.plan?.profile?.models?.map(model => model.id)
      : harnesses.find(item => item.harnessId === state.harnessId)?.models;
      return allowed?.length ? models.filter(model => allowed.includes(model.id)) : models; })(),
    selectedId: state.session?.modelId ?? selectedModelId,
    selectedEffort: existing
      ? (state.session?.reasoningEffort ?? null)
      : selectedReasoningEffort,
    disabled: busy || profileMismatch || state.session?.runs?.some(run => ["paused", "waiting_for_human", "needs_reconciliation"].includes(run.status)),
    selectedProtocol: state.session?.route?.protocol,
    maxContextTokens: existing ? savedProfile?.contextTokens : harnesses.find(item => item.harnessId === state.harnessId)?.profile?.contextTokens,
    contextTokens: state.session?.contextLimits?.windowTokens ?? (!existing ? state.contextByModel?.[selectedModelId]
      ?? harnesses.find(item => item.harnessId === state.harnessId)?.profile?.contextTokens : undefined)
      ?? models.find(m => m.id === state.session?.modelId)?.protocols?.find(p => p.id === state.session?.route?.protocol)?.contextWindow,
    onContext: async tokens => {
      if (!existing) {
        state.contextByModel ??= {};
        state.contextByModel[selectedModelId] = tokens;
        syncControls();
        return;
      }
      const sessionId = activeId;
      state.action = true;
      show(state);
      try {
        state.session = await json(`/sessions/${encodeURIComponent(sessionId)}/configuration`, "PATCH", {
          contextTokens: tokens,
        });
      } catch (error) { state.feedback = { text: error.message, level: "error" }; }
      finally { state.action = false; if (activeId === sessionId) show(state); }
    },
    onSelect: changeModel,
  });
  async function changeModel(id, effort) {
      if (existing) {
        const sessionId = activeId;
        state.action = true;
        show(state);
        try {
          state.session = await json(`/sessions/${encodeURIComponent(sessionId)}/model`, "PATCH", {
            modelId: id, reasoningEffort: effort || null, revision: state.session.revision,
          });
          state.feedback = { text: "模型配置已保存，下次运行生效。", level: "success" };
          void refreshSessions().catch(() => {});
        } catch (error) { state.feedback = { text: error.message, level: "error" }; }
        finally { state.action = false; show(state); }
        return;
      }
      selectedModelId = id;
      selectedReasoningEffort = effort;
      syncControls();
  }
  const harnessId = existing ? state.session?.harnessId : state.harnessId;
  const harness = harnesses.find((item) => item.harnessId === harnessId);
  el("empty-title").textContent =
    existing || harness ? "今天想聊什么？" : "从侧栏新建会话";
  const workspaceSelect = el("workspace-select");
  const workspaceId = existing
    ? (state.session?.workspaceId ?? "")
    : state.workspaceId;
  const workspace = workspaces.items.find((item) => item.id === workspaceId);
  const workspaceSessionId = state.session?.id;
  const workspaceRevision = state.session?.revision;
  async function changeWorkspace(id) {
    if (!existing) { state.workspaceId = id; if (state === view(activeId)) syncControls(); return; }
    if (!workspaceSessionId || state.action || state.turn || state.loading) return;
    state.action = true;
    show(state);
    try {
      const session = await json(`/sessions/${encodeURIComponent(workspaceSessionId)}/workspace`, "PATCH", {
        workspaceId: id || null, revision: workspaceRevision,
      });
      if (session.revision >= (state.session?.revision ?? -1)) state.session = session;
      state.feedback = { text: id ? "工作区已更新，下次运行生效。" : "工作区已清除，下次运行不使用文件工具或项目规则。", level: "success" };
    } catch (error) {
      if (error.status === 409) {
        try {
          const current = await json(`/sessions/${encodeURIComponent(workspaceSessionId)}`);
          if (current.revision >= (state.session?.revision ?? -1)) state.session = current;
        } catch { /* Preserve the last confirmed binding if refresh also fails. */ }
      }
      state.feedback = { text: error.message, level: "error" };
    } finally { state.action = false; show(state); }
  }
  workspaceSelect.hidden = !(existing
    ? Boolean(state.session?.workspaceId) || state.session?.plan?.toolNames.some((name) =>
        name.startsWith("workspace_"),
      )
    : harness?.supportsWorkspace);
  renderComponent(
    workspaceSelect,
    workspaceSelect.hidden ? null : WorkspacePicker,
    {
      workspaces,
      selectedId: workspaceId,
      viewKey: activeId ?? "new",
      disabled: busy || profileMismatch || state.session?.runs?.some(run => ["running", "paused", "waiting_for_human", "needs_reconciliation"].includes(run.status)),
      onSelect: changeWorkspace,
      onAdded: (result) => {
        workspaces = result.workspaces;
        void changeWorkspace(result.selectedId);
      },
    },
  );
  el("harness-status").textContent =
    profileMismatch ? "此会话的 Profile 执行配置已变化，请恢复原配置后继续。" :
    !workspaceSelect.hidden && workspaceId && (!workspace || !workspaces.enabled)
      ? "绑定工作区已停用，相应工具不可用"
      : !workspaceSelect.hidden && !workspaceId
        ? "未绑定工作区，工作区工具不可用"
      : !existing && harnessError
        ? harnessError
        : harness?.missingTools.some((name) => !name.startsWith("workspace_"))
          ? "部分 Harness 工具未配置"
          : !workspaceSelect.hidden && workspace ? `绑定工作区：${workspace.root}` : "";
  const steering =
    state.turn?.status === "running" && Boolean(state.turn.runId);
  el("prompt").readOnly = busy && !steering;
  el("send-label").textContent = steering ? "提交纠偏" : "发送";
  const latestRun = state.session?.runs?.at(-1);
  const ruleSource = state.turn
    ? state.turn.ruleSource
    : latestRun?.projectRuleSource;
  el("run-rules").hidden = !ruleSource;
  el("run-rules").textContent = ruleSource ? "项目规则 · " + ruleSource : "";
  const steeringStatus = state.turn?.steeringStatus ?? state.steeringStatus;
  el("steering-status").hidden = !steeringStatus;
  el("steering-status").textContent = steeringStatus ?? "";
  const modelMissing =
    modelsLoaded &&
    (existing
      ? Boolean(
          state.session &&
          !models.some((model) => model.id === state.session.modelId),
        )
      : models.length === 0);
  el("model-setup").hidden = !modelMissing;
  el("model-setup-message").textContent = existing
    ? "此会话绑定的模型已不可用。你可以查看历史消息，或启用模型后开启新会话。"
    : "请先添加提供商并启用至少一个模型。";
  const approval = pendingApproval(state);
  const reconciliation = state.session?.runs?.findLast(run => run.status === "needs_reconciliation");
  state.reconciliationDrafts ??= {};
  renderComponent(el("reconciliation"), ReconciliationPanel, {
    sessionId: activeId, run: reconciliation ?? state.session?.runs?.at(-1), busy,
    drafts: state.reconciliationDrafts,
    onBusy: value => { state.action = value; show(state); },
    onSaved: session => {
      if (session.id === state.session?.id && session.revision >= state.session.revision) state.session = session;
      show(state);
    },
  });
  const tool = approval?.tools?.find((item) => item.status === "pending");
  const item = approval?.interactions?.find(i => i.status === "pending");
  const panel = el("human-interaction");
  if (panel.dataset.item !== item?.id) {
    renderComponent(panel, null);
    panel.dataset.item = item?.id ?? "";
  }
  const sessionId = activeId;
  renderComponent(panel, item ? HumanInteractionPanel : null, {
    item, preview: tool ? tool.call.name + "\n" + tool.call.arguments : "",
    busy: busy || modelMissing || profileMismatch,
    respond: response => generate(sessionId, state, "", { run: approval, item, response }),
    cancel: async () => {
      if (!window.confirm("取消本轮？已执行的工具操作会保留。")) return;
      state.action = true;
      show(state);
      try {
        const path = "/sessions/" + sessionId;
        await request(path + "/runs/" + approval.id + "/interactions/" + item.id + "/cancel?revision=" + item.revision, "POST");
        state.session = await json(path);
        await refreshSessions();
      } catch (error) { state.feedback = { level: "error", text: error.message }; }
      finally { state.action = false; if (activeId === sessionId) show(state); }
    },
  });
  el("approval").hidden = !tool || !!item || !approval?.approvalId;
  el("approval-tool").textContent = tool
    ? tool.call.name + "\n" + tool.call.arguments
    : "";
  el("approve-tool").disabled = el("deny-tool").disabled = busy || modelMissing || profileMismatch;
  const paused = state.session?.runs?.findLast(
    (run) => run.status === "paused",
  );
  const unknown =
    paused?.tools?.filter((tool) => tool.status === "unknown") ?? [];
  el("run-pause").hidden = !paused;
  el("pause-reason").textContent =
    paused?.pauseReason === "tool_budget"
      ? "工具轮数预算已用完，继续将补充一轮。"
      : paused?.pauseReason === "interaction_accepted" ? "回答或决定已记录，可继续原运行。"
      : paused?.pauseReason === "reconciled" ? "未知工具结果已核对，可以继续原运行。"
      : "运行已中断，可以从已保存的进度继续。";
  el("pause-tools").hidden = !unknown.length;
  el("pause-tools").textContent = unknown.length
    ? "请先核对以下工具的实际影响。继续时将跳过这些调用。\n" +
      unknown
        .map(
          (tool) =>
            tool.call.name + " · " + tool.call.id + "\n" + tool.call.arguments,
        )
        .join("\n")
    : "";
  el("continue-run").textContent = unknown.length
    ? "请先保存核对记录"
    : "继续运行";
  el("continue-run").disabled = busy || modelMissing || profileMismatch || unknown.length > 0;
  el("send").disabled = steering
    ? Boolean(state.turn.sendingSteering || state.turn.pendingSteering)
    : busy || state.uploading ||
      Boolean(approval || paused || reconciliation) ||
      modelMissing || profileMismatch ||
      (existing ? !state.session : !selectedModelId || !harness);
  el("session-actions").hidden = !existing;
  el("session-actions-trigger").disabled = busy || !state.session;
  if (el("session-actions-trigger").disabled) setSessionActionsOpen(false);
  el("stop").hidden = !state.turn || state.turn.status !== "running";
  el("stop").disabled = !state.turn?.accepted;
  setFeedback(el("status"), state.feedback?.text ?? "", state.feedback?.level);
  syncSidebar();
}

function show(state) {
  if (state !== view(activeId)) {
    syncSidebar();
    return;
  }
  el("title").textContent =
    state.session?.title ?? (activeId ? "会话" : "新会话");
  const harnessId = state.session?.harnessId ?? state.harnessId;
  const tag = el("session-harness");
  tag.textContent = state.session?.remote ? state.session.plan.name
    : state.remoteBackendId ? remoteAgents.find(item => item.id === state.remoteBackendId)?.name ?? "远端 Agent" : harnessName(harnessId) ?? "";
  tag.title = tag.textContent;
  tag.hidden = !tag.textContent;
  el("prompt").value = state.draft;
  const transcript = el("transcript");
  const follow =
    displayedId !== activeId ||
    transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight <
      80;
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
  const localById = new Map<string, any>(
    state.attempts.map((turn) => [turn.runId, turn]),
  );
  let position = 0;

  function addAttempt(at, turn) {
    if (!attempts.has(at)) attempts.set(at, []);
    attempts.get(at).push(turn);
  }

  for (const run of runs) {
    if (
      run.status === "completed" &&
      Number.isInteger(run.assistantMessageIndex)
    ) {
      completed.set(run.assistantMessageIndex, run);
      position = run.assistantMessageIndex + 1;
    } else if (run.id !== state.turn?.runId) {
      const local = localById.get(run.id);
      addAttempt(local?.position ?? position, {
        prompt: run.input,
        attachments: run.attachments ?? local?.attachments ?? [],
        text: run.output || local?.text,
        tools: run.status === "running" && local ? local.tools : run.tools,
        status: local?.status ?? run.status,
        error: local?.error,
        key: local?.key ?? run.id,
        runId: run.id,
      });
    }
  }

  for (const turn of state.attempts) {
    if (!runs.some((run) => run.id === turn.runId))
      addAttempt(turn.position, turn);
  }

  const messages = [];
  function appendAttempt(turn) {
    messages.push(
      { role: "user", text: turn.prompt, attachments: turn.attachments ?? [], key: turn.key + "-prompt" },
      { ...turn, role: "assistant" },
    );
  }

  for (let index = 0; index <= history.length; index++) {
    for (const turn of attempts.get(index) ?? []) appendAttempt(turn);
    if (index === history.length) break;
    const run = completed.get(index);
    messages.push({
      ...history[index],
      key: run?.id ?? history[index].key ?? "message-" + index,
      tools: run?.tools ?? history[index].tools ?? [],
    });
  }
  if (
    state.turn &&
    !runs.some(
      (run) => run.id === state.turn.runId && run.status === "completed",
    )
  ) {
    appendAttempt(state.turn);
  }
  return messages;
}

async function refreshSessions() {
  await loadSessionLinks();
  syncSidebar();
}

async function navigate(id, push = false) {
  const path = id ? sessionPath(id) : "/";
  sessionStorage.setItem("mingo.chatPath", path);
  setSessionActionsOpen(false);
  const sequence = ++navigation;
  activeId = id;
  if (push) history.pushState(null, "", path);
  const state = view(id);
  if (!id || state.turn || state.action) {
    show(state);
    return;
  }
  state.loading = sequence;
  state.feedback = { text: "正在加载会话…", level: "loading" };
  show(state);
  try {
    const { execution } = await json("/sessions/" + id + "/execution");
    const session = await json("/sessions/" + id);
    const latestWorkspaces = await json("/workspaces");
    if (sequence !== navigation) return;
    workspaces = latestWorkspaces;
    state.session = session;
    state.feedback = null;
    const pending = JSON.parse(
      sessionStorage.getItem(executionKey(id)) ?? "null",
    );
    if (
      pending?.path &&
      Date.now() - pending.createdAt > submissionRetryWindow
    ) {
      sessionStorage.removeItem(executionKey(id));
      if (pending.body?.text && !state.draft) state.draft = pending.body.text;
      if (execution) void followExecution(id, state, { execution });
      return;
    }
    if (!state.turn && (pending || execution))
      void followExecution(id, state, pending ?? { execution });
  } catch (error) {
    if (sequence === navigation)
      state.feedback = { text: error.message, level: "error" };
  } finally {
    if (state.loading === sequence) state.loading = false;
    if (sequence === navigation) show(state);
  }
}

function ordinaryClick(event) {
  return (
    event.button === 0 &&
    !event.ctrlKey &&
    !event.metaKey &&
    !event.shiftKey &&
    !event.altKey
  );
}

el("new").onclick = (event) => {
  const bounds = (event.currentTarget as HTMLElement).getBoundingClientRect();
  const menu = el("new-harnesses");
  menu.style.left = bounds.left + "px";
  menu.style.top = bounds.bottom + "px";
  menu.style.width = bounds.width + "px";
};
el("sessions").onclick = (event) => {
  const link = (event.target as HTMLElement).closest<HTMLAnchorElement>(
    "a[data-id]",
  );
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
  document.addEventListener(type, (event) => {
    if (!el("session-actions").contains(event.target as Node))
      setSessionActionsOpen(false);
  });
}
el("session-actions").onkeydown = (event) => {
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
el("rename-form").onkeydown = (event) => {
  if (event.key === "Escape") closeRename();
};
el("rename-form").onsubmit = (event) => {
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
  if (
    !session ||
    !(await confirmAction(
      `删除会话「${session.title}」？`,
      "会话及其消息将被永久删除。",
      "删除会话",
    )) ||
    activeId !== idToDelete
  )
    return;
  void mutate("正在删除会话…", async (id) => {
    await request("/sessions/" + id, "DELETE");
    views.delete(id);
    notifySuccess("会话已删除。");
    if (activeId === id) {
      views.delete(null);
      history.replaceState(null, "", "/");
      await navigate(null);
    }
  });
};

el("prompt").oninput = () => {
  view(activeId).draft = el("prompt").value;
};
el("stop").onclick = async () => {
  const id = activeId;
  const state = view(id);
  const turn = state.turn;
  if (turn?.status !== "running" || !turn.accepted) return;
  turn.status = "stopping";
  show(state);
  try {
    await request(executionPath(id, turn.executionId) + "/stop", "POST");
  } catch (error) {
    if (state.turn !== turn) return;
    turn.status = "running";
    state.feedback = { text: error.message, level: "error" };
    show(state);
  }
};
el("prompt").addEventListener("keydown", (event) => {
  if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
    event.preventDefault();
    if (!el("send").disabled) el("composer").requestSubmit();
  }
});

const submissionRetryWindow = 5 * 60_000;
const executionKey = (id) => "mingo.pendingExecution." + id;
const executionPath = (id, executionId) =>
  "/sessions/" + id + "/executions/" + executionId;

function createExecutionId() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 15) | 64;
  bytes[8] = (bytes[8] & 63) | 128;
  const hex = Array.from(bytes, (byte) =>
    byte.toString(16).padStart(2, "0"),
  ).join("");
  return [
    hex.slice(0, 8),
    hex.slice(8, 12),
    hex.slice(12, 16),
    hex.slice(16, 20),
    hex.slice(20),
  ].join("-");
}

function generate(id, state, submittedDraft, approval = null) {
  const executionId = createExecutionId();
  const base = "/sessions/" + id;
  const prompt = approval?.run.input ?? submittedDraft.trim();
  const continuing = approval?.run.status === "paused";
  const pending = {
    createdAt: Date.now(),
    execution: { id: executionId, prompt },
    path: approval
      ? base +
        "/runs/" +
        approval.run.id +
        (approval.item ? "/interactions/" + approval.item.id + "/responses" : continuing ? "/continue" : "/decision")
      : base + "/turns",
    body: approval?.item
      ? { ...approval.response, executionId, submissionId: createExecutionId(), expectedInteractionRevision: approval.item.revision }
      : continuing
      ? { executionId, revision: approval.run.revision }
      : approval
        ? {
            executionId,
            id: approval.run.approvalId,
            revision: approval.run.revision,
            approved: approval.approved,
          }
        : { executionId, text: prompt, sessionRevision: state.session?.revision, attachmentIds: (state.attachments ?? []).map(file => file.id) },
  };
  // Answers and approval reasons stay in memory. Refresh recovers from the server snapshot.
  if (!approval?.item) sessionStorage.setItem(executionKey(id), JSON.stringify(pending));
  return followExecution(id, state, pending);
}

async function followExecution(
  id,
  state,
  {
    execution,
    path,
    body,
    createdAt,
  }: {
    execution: any;
    path?: string;
    body?: { text?: string; [key: string]: unknown };
    createdAt?: number;
  },
) {
  const turn: Record<string, any> = {
    executionId: execution.id,
    prompt: execution.prompt ?? "",
    attachments: state.attachments ?? [],
    text: "",
    tools: [],
    accepted: !path,
    status: "running",
    position: state.session.messages.length,
  };
  turn.key = "attempt-" + execution.id;
  state.turn = turn;
  state.steeringStatus = null;
  state.feedback = null;
  show(state);

  let delay = 500;
  async function retryConnection(action) {
    while (true) {
      try {
        const result = await action();
        delay = 500;
        return result;
      } catch (error) {
        if (!(
          error instanceof StreamDisconnected || error instanceof TypeError
        ))
          throw error;
        state.feedback = { text: "连接中断，正在重新连接…", level: "loading" };
        show(state);
        await new Promise((resolve) => setTimeout(resolve, delay));
        delay = Math.min(delay * 2, 5000);
      }
    }
  }

  try {
    if (path) {
      await retryConnection(async () => {
        try {
          await json(executionPath(id, execution.id));
          return;
        } catch (error) {
          if (error.status !== 404) throw error;
        }
        if (Date.now() - createdAt > submissionRetryWindow)
          throw new Error("无法确认消息是否已提交，已停止自动重试。");
        const response = await request(path, "POST", body);
        if (body?.submissionId) {
          const receipt = await response.json();
          execution.id = receipt.executionId;
          turn.executionId = receipt.executionId;
          state.feedback = { text: "回答或决定已记录，正在继续运行…", level: "loading" };
        }
        return response;
      });
      turn.accepted = true;
      if (body?.attachmentIds) state.attachments = [];
      show(state);
    }
    sessionStorage.setItem(executionKey(id), JSON.stringify({ execution }));
    let offset = 0;
    await retryConnection(async () => {
      const url = executionPath(id, execution.id);
      const status = await json(url);
      if (offset < status.firstOffset) {
        offset = status.firstOffset;
        turn.text = "";
        turn.tools = [];
      }
      let response;
      try {
        response = await request(url + "/events?offset=" + offset);
      } catch (error) {
        if (error.status === 410)
          throw new StreamDisconnected("事件游标已过期。");
        throw error;
      }
      turn.status = await readTurn(response, (update) => {
        offset++;
        if (update.type === "context_compression_start") turn.stageName = "正在整理上下文";
        if (update.type === "context_compression_completed") turn.stageName = null;
        if (update.type === "project_rules") turn.ruleSource = update.text;
        if (update.type === "steering_applied") {
          turn.pendingSteering = false;
          turn.appliedCount = (turn.appliedCount ?? 0) + 1;
          turn.steeringStatus = "纠偏已纳入模型请求。";
        }
        if (update.type === "no_progress") {
          state.feedback = {
            text: "连续两轮工具操作及结果相同，运行仍在继续。",
            level: "warning",
          };
        }
        if (update.type === "stage_start") turn.stageName = update.text;
        if (update.type === "stage_done") turn.stageName = null;
        if (update.type === "delta") turn.text += update.text;
        if (update.type === "final") turn.text = update.text;
        if (update.runId) {
          turn.runId = update.runId;
          turn.prompt ||=
            state.session.runs?.find((run) => run.id === update.runId)?.input ??
            "";
        }
        if (update.execution) {
          const index = turn.tools.findIndex(
            (tool) =>
              tool.sourceModelCallId === update.execution.sourceModelCallId &&
              tool.call.id === update.execution.call.id,
          );
          if (index === -1) turn.tools.push(update.execution);
          else turn.tools[index] = update.execution;
        }
        if (activeId === id) show(state);
      });
    });
    sessionStorage.removeItem(executionKey(id));
    state.feedback = null;
  } catch (error) {
    sessionStorage.removeItem(executionKey(id));
    if ((!turn.accepted || !turn.runId) && body?.text && !state.draft) state.draft = body.text;
    turn.status = "failed";
    turn.error = error.message;
  }

  try {
    state.session = await retryConnection(() => json("/sessions/" + id));
    if (body?.submissionId && state.session.runs.some(r =>
      r.interactions?.some(i => i.receipt?.submissionId === body.submissionId))) {
      // Execution streams are transient. The saved receipt survives a restart.
      if (turn.status === "failed" && !turn.runId) turn.status = "recorded";
    }
    state.feedback = null;
  } catch {
    state.feedback = {
      text: "暂时无法确认最新历史，请刷新会话。",
      level: "error",
    };
  }
  if (turn.status === "failed" || turn.status === "stopped") {
    turn.tools = turn.tools.map((tool) =>
      tool.status === "running" ? { ...tool, status: "unknown" } : tool,
    );
    state.attempts.push(turn);
  }
  state.steeringStatus = turn.pendingSteering
    ? "本次执行结束，待生效的纠偏已失效。"
    : turn.steeringStatus;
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
el("continue-run").onclick = () => {
  if (el("continue-run").disabled) return;
  const state = view(activeId);
  const run = state.session?.runs?.findLast((item) => item.status === "paused");
  if (run) void generate(activeId, state, "", { run });
};

el("composer").onsubmit = async (event) => {
  event.preventDefault();
  if (el("send").disabled) return;
  let id = activeId;
  let state = view(id);
  const submittedDraft = state.draft;
  const prompt = submittedDraft.trim();
  if (!prompt && !(state.attachments?.length)) return;
  if (state.turn) {
    const turn = state.turn;
    const appliedCount = turn.appliedCount ?? 0;
    turn.sendingSteering = true;
    state.draft = "";
    show(state);
    try {
      await request(executionPath(id, turn.executionId) + "/steer", "POST", {
        runId: turn.runId,
        text: prompt,
      });
      if ((turn.appliedCount ?? 0) === appliedCount) {
        turn.pendingSteering = true;
        turn.steeringStatus = "已接收，等待下一次模型请求。";
        if (state.turn !== turn)
          state.steeringStatus = "本次执行结束，待生效的纠偏已失效。";
      }
    } catch (error) {
      if (!state.draft) state.draft = submittedDraft;
      turn.steeringStatus = state.steeringStatus = error.message;
    } finally {
      turn.sendingSteering = false;
      show(state);
    }
    return;
  }
  state.draft = "";
  if (!id) {
    const draft = state;
    const sequence = navigation;
    draft.action = true;
    draft.feedback = { text: "正在创建会话…", level: "loading" };
    show(draft);
    try {
      const session = await json("/sessions", "POST", {
        modelId: selectedModelId,
        harnessId: draft.harnessId,
        reasoningEffort: selectedReasoningEffort || null,
        workspaceId:
          !el("workspace-select").hidden && workspaces.enabled
            ? state.workspaceId || null
            : null,
        title: Array.from(prompt).slice(0, 48).join(""),
      });
      id = session.id;
      state = view(id);
      state.session = session;
      state.pendingContextTokens = draft.contextByModel?.[session.modelId];
      state.attachments = draft.attachments;
      if (views.get(null) === draft) views.delete(null);
      if (activeId === null && sequence === navigation) {
        activeId = id;
        const path = sessionPath(id);
        history.pushState(null, "", path);
        sessionStorage.setItem("mingo.chatPath", path);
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
  if (state.pendingContextTokens) {
    state.action = true;
    show(state);
    try {
      state.session = await json(`/sessions/${encodeURIComponent(id)}/configuration`, "PATCH", {
        contextTokens: state.pendingContextTokens,
      });
      delete state.pendingContextTokens;
    } catch (error) {
      state.draft = submittedDraft;
      state.feedback = { text: error.message, level: "error" };
      return;
    } finally {
      state.action = false;
      show(state);
    }
  }
  await generate(id, state, submittedDraft);
};

export async function startChat(page) {
  window.setInterval(() => {
    if (!document.hidden) void refreshSessions().catch(() => {});
  }, 5000);
  const menu = el("new-harnesses");
  window.addEventListener("online", () => {
    if (activeId && !view(activeId).turn) void navigate(activeId);
  });
  window.addEventListener("popstate", () => {
    const target = resolvePage(location.pathname);
    void navigate(target.id ?? null);
  });
  history.replaceState(
    null,
    "",
    (page.id ? sessionPath(page.id) : "/") + location.search + location.hash,
  );
  void navigate(page.id ?? null);
  void refreshSessions().catch(() => {});
  void Promise.all([json("/harnesses"), json("/agents")])
    .then(([items, agents]) => {
      remoteAgents = agents;
      harnesses = items;
      const preferred = items.find(item => item.isDefault) ?? items[0];
      view(null).harnessId ??= preferred?.harnessId;
      selectProfileModel(items.find(item => item.harnessId === view(null).harnessId));
      menu.replaceChildren(
        ...items.map((item, index) => {
          const option = document.createElement("button");
          option.type = "button";
          option.textContent = item.name;
          option.autofocus = index === 0;
          option.onclick = () => {
            menu.hidePopover();
            views.delete(null);
            view(null).harnessId = item.harnessId;
            selectProfileModel(item);
            void navigate(null, activeId !== null);
            el("prompt").focus();
          };
          return option;
        }),
        ...agents.map(item => {
          const option = document.createElement("button");
          option.type = "button"; option.textContent = item.name + " · 远端 Agent";
          option.onclick = () => {
            menu.hidePopover(); views.delete(null); view(null).remoteBackendId = item.id;
            void navigate(null, activeId !== null);
            document.querySelector<HTMLTextAreaElement>('textarea[aria-label="远端消息"]')?.focus();
          };
          return option;
        }),
      );
      el("new").disabled = items.length === 0 && agents.length === 0;
      if (!items.length) harnessError = "当前没有可用的 Harness。";
      show(view(activeId));
    })
    .catch((error) => {
      harnessError = error.message;
      syncControls();
    });
  void json("/workspaces")
    .then((items) => {
      workspaces = items;
      syncControls();
    })
    .catch(() => {
      if (!el("workspace-select").hidden)
        el("harness-status").textContent = "无法加载工作区";
    });
  void json("/models")
    .then((items) => {
      models = items;
      modelsLoaded = true;
      selectedModelId = models[0]?.id ?? "";
      selectProfileModel(harnesses.find(item => item.harnessId === view(null).harnessId));
      syncControls();
    })
    .catch((error) => {
      const state = view(activeId);
      if (!state.feedback)
        state.feedback = { text: error.message, level: "error" };
      syncControls();
    });
}
