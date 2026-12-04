import { mount } from "svelte";
import Icon from "./Icon.svelte";
import { renderComponent } from "./render-component.js";
import { confirmAction } from "./notifications.js";
import { setFeedback, showFieldValidation } from "./feedback.js";
import { el, json, request } from "./api.js";
import ProviderList from "./ProviderList.svelte";
import { providersPath } from "./routes.js";

const protocolNames = {
  chat: "Chat Completions", responses: "OpenAI Responses",
  messages: "Anthropic Messages", "generate-content": "Google GenerateContent"
};
const providerTypes = {
  zen: { name: "OpenCode Zen", address: "https://opencode.ai/inference", protocols: ["chat", "responses", "messages", "generate-content"] },
  "opencode-go": { name: "OpenCode Go", address: "https://opencode.ai/inference/go", protocols: ["chat", "responses", "messages", "generate-content"] },
  openai: { name: "OpenAI", address: "https://api.openai.com/v1", protocols: ["responses", "chat"] },
  deepseek: { name: "DeepSeek", address: "https://api.deepseek.com", protocols: ["chat", "responses", "messages"] },
  compatible: { name: "OpenAI 兼容", protocols: ["chat"] }
};

const form = el("settings-form");
const status = el("settings-status");
let dirty = false;
let pending = false;

function node(tag, text) {
  const element = document.createElement(tag);
  if (text) element.textContent = text;
  return element;
}

function button(text, click) {
  const element = node("button", text);
  element.type = "button";
  element.onclick = click;
  return element;
}

function field(text, control, wide = false) {
  const label = node("label", text);
  if (wide) label.className = "wide";
  label.append(control);
  return label;
}

function select(options, value) {
  const element = node("select");
  for (const [id, name] of options) element.add(new Option(name, id));
  if (value !== undefined) element.value = value;
  return element;
}

function warnBeforeLeaving(event) {
  event.preventDefault();
  event.returnValue = "";
}

function setDirty(value) {
  dirty = value;
  const indicator = el("provider-dirty");
  if (indicator) indicator.hidden = !dirty;
  if (dirty) window.addEventListener("beforeunload", warnBeforeLeaving);
  else window.removeEventListener("beforeunload", warnBeforeLeaving);
}

async function perform(loading, errorLabel, action) {
  if (pending) return;
  pending = true;
  if (form) {
    form.inert = true;
    form.setAttribute("aria-busy", "true");
  }
  setFeedback(status, loading, "loading");
  try { await action(); }
  catch { setFeedback(status, errorLabel + "。请检查配置或稍后重试。", "error"); }
  finally {
    pending = false;
    if (status.dataset.state === "loading") setFeedback(status, "");
    if (form) {
      form.inert = false;
      form.removeAttribute("aria-busy");
    }
  }
}

function renderProvider(provider) {
  const id = node("input");
  id.value = provider.id;
  id.placeholder = "例如 team-openai";
  id.required = true;
  id.maxLength = 64;
  id.pattern = "[A-Za-z0-9_\\-]+";
  id.readOnly = !provider.draft;
  const kind = select(Object.entries(providerTypes).map(([value, type]) => [value, type.name]), provider.kind);
  kind.disabled = !provider.draft;
  const address = node("input");
  address.type = "url";
  const key = node("input");
  key.type = "password";
  key.maxLength = 4096;
  key.autocomplete = "off";
  const clear = node("input");
  clear.type = "checkbox";
  const clearLabel = field("移除已保存密钥", clear);
  const fields = node("div");
  fields.className = "provider-fields";
  fields.append(field("提供商 ID", id), field("类型", kind),
    field("API 地址", address, true), field("API 密钥", key, true), clearLabel);

  const rows = node("tbody");
  const table = node("table");
  table.className = "model-table";
  const head = table.createTHead().insertRow();
  for (const title of ["启用", "模型", "默认协议", "操作"]) {
    const cell = node("th", title);
    cell.scope = "col";
    head.append(cell);
  }
  const actionHeader = head.lastElementChild;
  table.append(rows);
  const tableContainer = node("div");
  tableContainer.className = "model-table-container";
  tableContainer.tabIndex = 0;
  tableContainer.setAttribute("role", "region");
  tableContainer.setAttribute("aria-label", "模型表格");
  tableContainer.append(table);
  const empty = node("p", "暂无模型。");
  empty.className = "model-empty";
  const modelCount = node("p");
  modelCount.className = "model-count";

  const modelSearch = node("input");
  modelSearch.type = "search";
  modelSearch.placeholder = "搜索模型名称或 ID";
  modelSearch.setAttribute("aria-label", modelSearch.placeholder);
  const enabledFilter = select([["all", "全部模型"], ["on", "已启用"], ["off", "未启用"]], "all");
  enabledFilter.setAttribute("aria-label", "按启用状态筛选");
  const filters = node("div");
  filters.className = "model-filters";
  filters.append(modelSearch, enabledFilter);

  function updateModelCount() {
    const terms = modelSearch.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const filter = enabledFilter.value;
    const count = rows.childElementCount;
    let selected = 0;
    let visible = 0;
    let showActions = false;
    for (const row of rows.children) {
      const model = row.readModel();
      if (model.enabled) selected++;
      const matchesStatus = filter === "all" || model.enabled === (filter === "on");
      const searchable = `${model.name ?? ""} ${model.id}`.toLowerCase();
      row.hidden = !matchesStatus || !terms.every(term => searchable.includes(term));
      if (row.hidden && row.contains(document.activeElement)) enabledFilter.focus();
      if (!row.hidden) {
        visible++;
        if (row.canRemoveModel) showActions = true;
      }
    }
    actionHeader.hidden = !showActions;
    for (const row of rows.children) row.lastElementChild.hidden = !showActions;
    modelCount.textContent = `显示 ${visible} / ${count} 个模型 · 已启用 ${selected} 个`;
    filters.hidden = count === 0;
    empty.hidden = visible > 0;
    empty.textContent = count ? "没有符合筛选条件的模型。" : "暂无模型。";
    tableContainer.hidden = !visible;
  }

  modelSearch.oninput = updateModelCount;
  enabledFilter.onchange = updateModelCount;
  modelSearch.onkeydown = event => {
    if (event.key === "Enter" && !event.isComposing) event.preventDefault();
  };

  function updateConnection() {
    const compatible = kind.value === "compatible";
    address.readOnly = !compatible;
    address.required = compatible;
    const sameScope = kind.value === provider.kind && (!compatible || address.value.trim() === provider.endpoint);
    const hasKey = sameScope && provider.hasCredential;
    clearLabel.hidden = !hasKey;
    if (!hasKey) clear.checked = false;
    key.disabled = clear.checked;
    key.placeholder = hasKey
      ? "已保存密钥，留空则继续使用"
      : compatible ? "可选，按服务端要求填写" : "输入此提供商的 API 密钥";
  }

  function updateType() {
    const type = providerTypes[kind.value];
    address.value = type.address ?? provider.endpoint ?? "";
    address.placeholder = "https://example.com/v1/chat/completions";
    updateConnection();
    for (const row of rows.children) row.syncProtocol();
  }
  kind.onchange = updateType;
  address.oninput = updateConnection;
  clear.onchange = updateConnection;

  function addModel(model = { id: "", protocol: providerTypes[kind.value].protocols[0], discovered: false }) {
    const row = node("tr");
    const discovered = model.discovered ?? (model.protocolSource === "provider" || Boolean(model.name));
    row.canRemoveModel = !discovered;
    const enabled = node("input");
    enabled.type = "checkbox";
    enabled.checked = model.enabled !== false;
    enabled.setAttribute("aria-label", model.id ? "启用 " + model.id : "启用手动添加的模型");
    const name = node("input");
    name.type = "text";
    name.value = model.id;
    name.required = true;
    name.setAttribute("aria-label", "模型 ID");
    name.oninput = () => enabled.setAttribute("aria-label", name.value ? "启用 " + name.value : "启用手动添加的模型");
    const protocol = select([]);
    protocol.setAttribute("aria-label", model.id ? model.id + " 的默认协议" : "默认协议");
    row.syncProtocol = () => {
      const allowed = providerTypes[kind.value].protocols;
      const supplied = model.protocols?.filter(route => allowed.includes(route.id)) ?? [];
      const choices = supplied.length ? supplied.map(route => route.id) : allowed;
      const preferred = protocol.value || model.protocol;
      protocol.replaceChildren(...choices.map(value => new Option(protocolNames[value], value)));
      protocol.value = choices.includes(preferred) ? preferred : choices[0];
    };
    row.readModel = () => ({ ...model, id: name.value.trim(), protocol: protocol.value, enabled: enabled.checked });
    const modelCell = row.insertCell(0);
    modelCell.append(enabled);
    const nameCell = row.insertCell();
    if (discovered) {
      nameCell.append(node("strong", model.name || model.id));
      if (model.name && model.name !== model.id) nameCell.append(node("small", model.id));
    } else {
      nameCell.append(name);
    }
    row.insertCell().append(protocol);
    const action = row.insertCell();
    if (row.canRemoveModel) {
      const remove = button("移除", () => {
        row.remove();
        updateModelCount();
        setDirty(true);
      });
      remove.className = "danger";
      action.append(remove);
    }
    row.syncProtocol();
    rows.append(row);
    return row;
  }

  function payload(includeModels) {
    return {
      provider: {
        id: id.value.trim(),
        kind: kind.value,
        endpoint: kind.value === "compatible" ? address.value.trim() : null,
        enableTools: provider.enableTools !== false,
        models: includeModels ? Array.from(rows.children, row => row.readModel()) : []
      },
      apiKey: !clear.checked && key.value.trim() ? key.value.trim() : null,
      clearCredential: clear.checked
    };
  }

  function validConnection() {
    return id.reportValidity() && address.reportValidity() && key.reportValidity();
  }

  const modelStatus = node("p");
  modelStatus.className = "model-status";
  modelStatus.classList.add("feedback");
  const modelNotice = node("span");
  modelNotice.setAttribute("role", "status");
  const modelAlert = node("span");
  modelAlert.setAttribute("role", "alert");
  modelStatus.append(modelNotice, modelAlert);
  let refreshTimer;
  let refreshController;
  let activeRefresh;
  let lastAttempt;

  function clearRefreshTimer() {
    window.clearTimeout(refreshTimer);
    refreshTimer = undefined;
  }

  function stopRefresh() {
    clearRefreshTimer();
    setFeedback(modelStatus, "");
    if (!refreshController) return;
    refreshController.abort();
    refreshController = undefined;
    activeRefresh = undefined;
    lastAttempt = undefined;
    setRefreshing(false);
    tableContainer.removeAttribute("aria-busy");
  }

  function connectionReady(draft) {
    if (!id.value.trim() || !id.validity.valid || !address.validity.valid || !key.validity.valid) return false;
    if (draft.provider.kind === "compatible") return true;
    return Boolean(draft.apiKey || (!draft.clearCredential && provider.hasCredential &&
      draft.provider.kind === provider.kind));
  }

  async function loadModels(manual = false) {
    clearRefreshTimer();
    if (pending) return;
    const draft = payload(false);
    if (!manual && !connectionReady(draft)) return;
    const signature = JSON.stringify(draft);
    if (!manual && signature === lastAttempt) return;
    stopRefresh();
    lastAttempt = signature;
    const controller = new AbortController();
    refreshController = controller;
    setRefreshing(true);
    tableContainer.setAttribute("aria-busy", "true");
    try {
      const remote = await json("/settings/providers/discover", "POST", draft, controller.signal);
      if (controller.signal.aborted) return;
      const configured = new Map(Array.from(rows.children, row => [row.readModel().id, row]));
      for (const model of remote) {
        const row = configured.get(model.id);
        if (!row) {
          addModel({ ...model, enabled: false, discovered: true });
          setDirty(true);
          continue;
        }
        const previous = row.readModel();
        const next = { ...model, protocol: previous.protocol, enabled: previous.enabled,
          discovered: previous.discovered ?? true };
        if (next.protocols?.length && !next.protocols.some(protocol => protocol.id === next.protocol))
          next.protocol = next.protocols[0].id;
        if (JSON.stringify(previous) === JSON.stringify(next)) continue;
        const focused = row.contains(document.activeElement) ? document.activeElement : null;
        const selector = focused?.matches("select") ? "select" : focused?.matches('input[type="checkbox"]')
          ? 'input[type="checkbox"]' : focused?.matches("button") ? "button" : null;
        const updated = addModel(next);
        row.replaceWith(updated);
        if (selector) updated.querySelector(selector)?.focus();
        setDirty(true);
      }
      updateModelCount();
    } catch {
      if (!controller.signal.aborted) {
        if (pending) setFeedback(modelStatus, "");
        else setFeedback(modelStatus, "刷新模型失败。请检查连接配置后重试刷新。", "error");
        return false;
      }
    } finally {
      if (refreshController === controller) {
        refreshController = undefined;
        setRefreshing(false);
        tableContainer.removeAttribute("aria-busy");
      }
    }
  }

  function startModelRefresh(manual = false) {
    const refresh = loadModels(manual);
    activeRefresh = refresh;
    refresh.finally(() => {
      if (activeRefresh === refresh) activeRefresh = undefined;
    });
    return refresh;
  }

  const test = button("测试连接", () => {
    if (!validConnection()) return;
    stopRefresh();
    perform("正在测试连接…", "测试连接失败", async () => {
      const result = await json("/settings/providers/test", "POST", payload(false));
      setFeedback(status, `连接成功，模型清单接口返回了 ${result.modelCount} 个可用模型。`, "success");
    });
  });

  const refreshModels = button("", () => {
    if (validConnection()) startModelRefresh(true);
  });
  refreshModels.className = "model-refresh";
  refreshModels.replaceChildren();
  mount(Icon, { target: refreshModels, props: { name: "refresh" } });
  refreshModels.append("刷新模型");

  function setRefreshing(value) {
    refreshModels.disabled = value;
    if (value) refreshModels.setAttribute("aria-busy", "true");
    else refreshModels.removeAttribute("aria-busy");
  }

  const remove = button("移除提供商", async () => {
    if (!await confirmAction(`移除提供商「${provider.id}」？`, "此操作会删除所有已保存凭据，并丢弃未保存的修改。", "移除提供商")) return;
    stopRefresh();
    perform("正在移除提供商…", "移除提供商失败", async () => {
      await request("/settings/providers/" + encodeURIComponent(provider.id), "DELETE");
      setDirty(false);
      location.replace(providersPath);
    });
  });
  remove.hidden = Boolean(provider.draft);
  remove.className = "danger";
  const danger = node("section");
  danger.className = "danger-zone";
  danger.append(node("h3", "危险操作"), remove);
  danger.hidden = Boolean(provider.draft);

  const save = node("button", "保存提供商");
  save.type = "submit";
  const indicator = node("small", "有未保存的修改");
  indicator.id = "provider-dirty";
  indicator.className = "provider-dirty";
  const operations = node("div");
  operations.className = "provider-options";
  operations.append(test);
  const modelHeading = node("h3", "模型");
  modelHeading.className = "model-heading";
  const modelActions = node("div");
  modelActions.className = "actions";
  modelActions.append(refreshModels, button("手动添加", () => {
    const row = addModel();
    modelSearch.value = "";
    enabledFilter.value = "all";
    updateModelCount();
    row.querySelector('input[type="text"]')?.focus();
    setDirty(true);
  }));
  const actions = node("div");
  actions.className = "provider-actions";
  const cancel = node("a", "取消");
  cancel.href = providersPath;
  cancel.className = "button-link";
  cancel.onclick = returnToProviders;
  actions.append(indicator, cancel, save);

  showFieldValidation(form);
  form.append(fields, operations, modelHeading, modelActions, modelStatus, filters, modelCount, empty, tableContainer, danger, actions);
  for (const model of provider.models ?? []) addModel(model);
  updateModelCount();
  updateType();

  form.oninput = event => {
    if (filters.contains(event.target)) return;
    setDirty(true);
    if (rows.contains(event.target)) updateModelCount();
    if (fields.contains(event.target) || event.target === clear) stopRefresh();
  };
  form.onfocusout = event => {
    if (pending) return;
    const leftForm = !form.contains(event.relatedTarget);
    const leftConnection = fields.contains(event.target) && !fields.contains(event.relatedTarget);
    if (!leftForm && !leftConnection) return;
    clearRefreshTimer();
    refreshTimer = window.setTimeout(() => startModelRefresh(), 200);
  };
  form.onsubmit = event => {
    event.preventDefault();
    // A blur-triggered refresh may still be queued when Save is clicked.
    const refresh = refreshTimer !== undefined ? (activeRefresh ?? startModelRefresh()) : activeRefresh;
    clearRefreshTimer();
    perform("正在保存提供商…", "保存提供商失败", async () => {
      if (refresh && await refresh === false) {
        setFeedback(status, "模型刷新失败，未保存。可重试刷新，或再次保存已有清单。", "error");
        return;
      }
      await json(provider.draft ? "/settings/providers" : "/settings/providers/" + encodeURIComponent(provider.id),
        provider.draft ? "POST" : "PUT", payload(true));
      setDirty(false);
      location.replace(providersPath);
    });
  };
  return startModelRefresh;
}

async function returnToProviders(event) {
  if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
  event.preventDefault();
  if (pending || (dirty && !await confirmAction("放弃未保存的修改？", "返回列表会丢弃当前提供商的修改。", "放弃修改"))) return;
  setDirty(false);
  location.assign(providersPath);
}

export async function startSettings(page) {
  if (page.kind === "provider-list") {
    perform("正在加载提供商列表…", "加载提供商列表失败", async () => {
      const providers = await json("/settings/providers");
      renderComponent(el("provider-list"), ProviderList, { providers, typeNames: providerTypes });
    });
    return;
  }

  document.querySelector("[data-providers-back]").onclick = returnToProviders;

  let refreshOnOpen;
  await perform("正在加载提供商配置…", "加载提供商配置失败", async () => {
    const provider = page.kind === "provider-new"
      ? { draft: true, id: "", kind: "zen", models: [] }
      : (await json("/settings/providers")).find(item => item.id === page.id);
    if (!provider) {
      setFeedback(status, "提供商不存在，请返回列表重新选择。", "error");
      return;
    }
    const refresh = renderProvider(provider);
    if (!provider.draft) refreshOnOpen = refresh;
    form.hidden = false;
    setDirty(false);
    if (provider.draft) form.querySelector("input").focus();
  });
  refreshOnOpen?.();
}
