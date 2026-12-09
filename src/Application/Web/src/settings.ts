import { mount } from "./render-component.tsx";
import Icon from "./Icon.tsx";
import { renderComponent } from "./render-component.tsx";
import { confirmAction } from "./notifications.ts";
import { setFeedback, showFieldValidation } from "./feedback.ts";
import { el, json, request } from "./api.ts";
import ProviderList from "./ProviderList.tsx";
import { providersPath } from "./routes.ts";

const protocolNames = {
  chat: "Chat Completions",
  responses: "OpenAI Responses",
  messages: "Anthropic Messages",
  "generate-content": "Google GenerateContent",
};
const authenticationNames = {
  auto: "自动（有密钥时使用 Bearer）",
  none: "匿名",
  bearer: "Bearer API 密钥",
  "api-key": "x-api-key 请求头",
};
const protocolName = (id) => protocolNames[id] ?? id;
let providerTypes: Record<string, any>;

const form = el("settings-form");
const status = el("settings-status");
let dirty = false;
let pending = false;

function node(tag: string, text?: string): any {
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

function select(options, value = undefined) {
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
  try {
    await action();
  } catch (error) {
    setFeedback(status, error.message || errorLabel, "error");
  } finally {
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
  const displayName = node("input");
  displayName.value = provider.name ?? "";
  displayName.maxLength = 120;
  const kind = select(
    Object.entries(providerTypes).map(([value, type]) => [value, type.name]),
    provider.kind,
  );
  kind.disabled = !provider.draft;
  const address = node("input");
  address.type = "url";
  const baseAddress = node("input");
  baseAddress.type = "checkbox";
  baseAddress.checked = provider.useBaseAddress ?? Boolean(provider.draft);
  const baseLabel = field(
    "使用基础地址（支持 Chat Completions 和 Responses）",
    baseAddress,
    true,
  );
  const discover = node("input");
  discover.type = "checkbox";
  discover.checked = provider.discoverModels !== false;
  const discoverLabel = field("启用模型清单接口", discover, true);
  const modelsEndpoint = node("input");
  modelsEndpoint.type = "url";
  modelsEndpoint.value = provider.modelsEndpoint ?? "";
  const modelsEndpointLabel = field(
    "模型清单地址（可选）",
    modelsEndpoint,
    true,
  );
  const chatEndpoint = node("input");
  chatEndpoint.type = "url";
  chatEndpoint.value = provider.chatEndpoint ?? "";
  const chatEndpointLabel = field(
    "Chat Completions 地址（可选）",
    chatEndpoint,
    true,
  );
  const responsesEndpoint = node("input");
  responsesEndpoint.type = "url";
  responsesEndpoint.value = provider.responsesEndpoint ?? "";
  const responsesEndpointLabel = field(
    "Responses 地址（可选）",
    responsesEndpoint,
    true,
  );
  const apiPaths = node("small");
  const enableTools = node("input");
  enableTools.type = "checkbox";
  enableTools.checked = provider.enableTools !== false;
  const key = node("input");
  const authentication = select([]);
  const authenticationLabel = field("认证方式", authentication, true);
  const keyLabel = field("API 密钥", key, true);
  key.type = "password";
  key.maxLength = 4096;
  key.autocomplete = "off";
  const clear = node("input");
  clear.type = "checkbox";
  const clearLabel = field("移除已保存密钥", clear);
  const fields = node("div");
  fields.className = "provider-fields";
  fields.append(
    field("提供商 ID", id),
    field("类型", kind),
    field("显示名称", displayName),
    field("API 地址", address, true),
    baseLabel,
    discoverLabel,
    modelsEndpointLabel,
    chatEndpointLabel,
    responsesEndpointLabel,
    apiPaths,
    authenticationLabel,
    keyLabel,
    clearLabel,
    field("启用工具调用", enableTools),
  );

  function allowedProtocols() {
    const type = providerTypes[kind.value];
    return (
      (!baseAddress.checked && type.directEndpointProtocols) || type.protocols
    );
  }

  const rows = node("tbody");
  const table = node("table");
  table.className = "model-table";
  const head = table.createTHead().insertRow();
  for (const title of ["启用", "模型", "默认协议", "默认推理强度", "最大上下文 (tokens)", "操作"]) {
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
  const enabledFilter = select(
    [
      ["all", "全部模型"],
      ["on", "已启用"],
      ["off", "未启用"],
    ],
    "all",
  );
  enabledFilter.setAttribute("aria-label", "按启用状态筛选");
  const filters = node("div");
  filters.className = "model-filters";
  filters.append(modelSearch, enabledFilter);

  function updateModelCount() {
    const terms = modelSearch.value
      .trim()
      .toLowerCase()
      .split(/\s+/)
      .filter(Boolean);
    const filter = enabledFilter.value;
    const count = rows.childElementCount;
    let selected = 0;
    let visible = 0;
    let showActions = false;
    for (const row of rows.children) {
      const model = row.readModel();
      if (model.enabled) selected++;
      const matchesStatus =
        filter === "all" || model.enabled === (filter === "on");
      const searchable = `${model.name ?? ""} ${model.id}`.toLowerCase();
      row.hidden =
        !matchesStatus || !terms.every((term) => searchable.includes(term));
      if (row.hidden && row.contains(document.activeElement))
        enabledFilter.focus();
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
    if (testInference.checked) updateInferenceModels();
  }

  modelSearch.oninput = updateModelCount;
  enabledFilter.onchange = updateModelCount;
  modelSearch.onkeydown = (event) => {
    if (event.key === "Enter" && !event.isComposing) event.preventDefault();
  };

  function updateConnection() {
    const compatible = providerTypes[kind.value].editableEndpoints;
    address.readOnly = !compatible;
    address.required = compatible;
    baseLabel.hidden = discoverLabel.hidden = !compatible;
    modelsEndpointLabel.hidden = modelsEndpoint.disabled =
      !compatible || !discover.checked;
    chatEndpointLabel.hidden =
      responsesEndpointLabel.hidden =
      chatEndpoint.disabled =
      responsesEndpoint.disabled =
        !compatible || !baseAddress.checked;
    apiPaths.hidden =
      !compatible || !baseAddress.checked || !address.value.trim();
    const base = address.value.trim().replace(/\/+$/, "");
    apiPaths.textContent = [
      chatEndpoint.value.trim() || base + "/chat/completions",
      responsesEndpoint.value.trim() || base + "/responses",
      ...(discover.checked
        ? [modelsEndpoint.value.trim() || base + "/models"]
        : []),
    ].join(" · ");
    refreshModels.disabled = compatible && !discover.checked;
    authenticationLabel.hidden = !compatible;
    const anonymous = compatible && authentication.value === "none";
    keyLabel.hidden = anonymous;
    const sameScope =
      kind.value === provider.kind &&
      (!compatible ||
        (address.value.trim() === provider.endpoint &&
          authentication.value === (provider.authentication ?? "auto")));
    const hasKey = !anonymous && sameScope && provider.hasCredential;
    clearLabel.hidden = !hasKey;
    if (!hasKey) clear.checked = false;
    key.disabled = anonymous || clear.checked;
    key.placeholder = hasKey
      ? "已保存密钥，留空则继续使用"
      : compatible && authentication.value === "auto"
        ? "可选"
        : "输入此提供商的 API 密钥";
  }

  function updateType() {
    const type = providerTypes[kind.value];
    const modes = type.authenticationModes ?? ["bearer"];
    const preferredMode =
      kind.value === provider.kind
        ? (provider.authentication ?? modes[0])
        : modes[0];
    authentication.replaceChildren(
      ...modes.map(
        (mode) => new Option(authenticationNames[mode] ?? mode, mode),
      ),
    );
    authentication.value = preferredMode;
    address.value = type.address ?? provider.endpoint ?? "";
    address.placeholder = "https://example.com/v1/chat/completions";
    updateConnection();
    for (const row of rows.children) row.syncProtocol();
  }
  kind.onchange = updateType;
  authentication.onchange = updateConnection;
  address.oninput = updateConnection;
  baseAddress.onchange = () => {
    updateConnection();
    for (const row of rows.children) row.syncProtocol();
  };
  discover.onchange = updateConnection;
  modelsEndpoint.oninput = updateConnection;
  chatEndpoint.oninput = responsesEndpoint.oninput = updateConnection;
  clear.onchange = updateConnection;

  function addModel(
    model: Record<string, any> = {
      id: "",
      protocol: allowedProtocols()[0],
      discovered: false,
    },
  ) {
    const row = node("tr");
    const discovered =
      model.discovered ??
      (model.protocolSource === "provider" || Boolean(model.name));
    row.canRemoveModel = !discovered;
    const enabled = node("input");
    enabled.type = "checkbox";
    enabled.checked = model.enabled !== false;
    enabled.setAttribute(
      "aria-label",
      model.id ? "启用 " + model.id : "启用手动添加的模型",
    );
    const name = node("input");
    name.type = "text";
    name.value = model.id;
    name.required = true;
    name.setAttribute("aria-label", "模型 ID");
    name.oninput = () =>
      enabled.setAttribute(
        "aria-label",
        name.value ? "启用 " + name.value : "启用手动添加的模型",
      );
    const protocol = select([]);
    protocol.setAttribute(
      "aria-label",
      model.id ? model.id + " 的默认协议" : "默认协议",
    );
    const effort = select([]);
    effort.classList.add("model-effort-select");
    effort.setAttribute(
      "aria-label",
      model.id ? model.id + " 的默认推理强度" : "默认推理强度",
    );
    let effortOverride = model.reasoningEffortOverride ?? "";
    effort.onchange = () => {
      effortOverride = effort.value;
    };
    function syncEffort() {
      const routes = (model.protocols ?? []).filter(
        (route) =>
          allowedProtocols().includes(route.id) &&
          route.streaming !== false &&
          (!route.inputModalities?.length ||
            route.inputModalities.includes("text")),
      );
      const levels = (routes[0]?.reasoningEfforts ?? []).filter((level) =>
        routes.every((route) => route.reasoningEfforts?.includes(level)),
      );
      const upstream = (
        routes.find((route) => route.id === protocol.value) ?? routes[0]
      )?.defaultReasoningEffort;
      effort.replaceChildren(
        new Option(
          upstream && levels.includes(upstream)
            ? `默认（${upstream}）`
            : "默认",
          "",
        ),
        ...levels.map((level) => new Option(level, level)),
      );
      if (effortOverride && !levels.includes(effortOverride)) {
        effort.append(
          new Option(`${effortOverride}（不可用）`, effortOverride),
        );
      }
      effort.value = effortOverride;
      effort.disabled = !levels.length && !effortOverride;
    }
    const context = node("input");
    context.type = "number";
    context.min = "1024";
    context.max = "2147483647";
    context.step = "1";
    context.value = model.contextWindowOverride?.toString() ?? "";
    context.setAttribute("aria-label", (model.id || "模型") + " 的最大上下文大小");
    function syncContext() {
      const upstream = model.protocols?.find(route => route.id === protocol.value)?.contextWindow;
      context.readOnly = Boolean(upstream);
      context.value = (upstream ?? model.contextWindowOverride)?.toString() ?? "";
      context.placeholder = "未知";
    }
    protocol.onchange = () => { syncEffort(); syncContext(); };
    row.syncProtocol = () => {
      const allowed = allowedProtocols();
      const supplied =
        kind.value === "compatible" && model.protocolSource !== "provider"
          ? []
          : (model.protocols?.filter((route) => allowed.includes(route.id)) ??
            []);
      const choices = supplied.length
        ? supplied.map((route) => route.id)
        : allowed;
      const preferred = protocol.value || model.protocol;
      protocol.replaceChildren(
        ...choices.map((value) => new Option(protocolName(value), value)),
      );
      protocol.value = choices.includes(preferred) ? preferred : choices[0];
      syncEffort();
      syncContext();
    };
    row.readModel = () => {
      const routes = model.protocols?.filter((route) =>
        allowedProtocols().includes(route.id),
      );
      return {
        ...model,
        id: name.value.trim(),
        protocol: protocol.value,
        enabled: enabled.checked,
        reasoningEffortOverride: effortOverride || null,
        contextWindowOverride: !context.readOnly && context.value ? context.valueAsNumber : null,
        protocols: routes?.some((route) => route.id === protocol.value)
          ? routes
          : undefined,
      };
    };
    const modelCell = row.insertCell(0);
    modelCell.append(enabled);
    const nameCell = row.insertCell();
    if (discovered) {
      nameCell.append(node("strong", model.name || model.id));
      if (model.name && model.name !== model.id)
        nameCell.append(node("small", model.id));
    } else {
      nameCell.append(name);
    }
    if (model.unavailable) nameCell.append(node("small", "上游已移除"));
    if (model.protocols?.length) {
      const details = node("details");
      details.className = "model-capabilities";
      details.append(node("summary", "协议能力"));
      const capabilities = node("ul");
      for (const route of model.protocols) {
        const tokens = (value) => value.toLocaleString();
        const values = [
          route.streaming === false ? "不可流式输出" : "可流式输出",
          route.tools === true
            ? "支持工具"
            : route.tools === false
              ? "禁用工具"
              : "工具能力未知",
          ...(route.inputModalities?.length
            ? ["输入 " + route.inputModalities.join("、")]
            : []),
          ...(route.contextWindow
            ? ["上下文 " + tokens(route.contextWindow)]
            : []),
          ...(route.maxOutputTokens
            ? ["最大输出 " + tokens(route.maxOutputTokens)]
            : []),
        ];
        capabilities.append(
          node("li", [protocolName(route.id), ...values].join(" · ")),
        );
      }
      details.append(capabilities);
      if (model.protocolSource)
        details.append(
          node(
            "small",
            model.protocolSource === "provider" ? "上游声明" : "适配器推断",
          ),
        );
      nameCell.append(details);
    }
    row.insertCell().append(protocol);
    row.insertCell().append(effort);
    row.insertCell().append(context);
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
    const editable = providerTypes[kind.value].editableEndpoints;
    return {
      provider: {
        id: id.value.trim(),
        kind: kind.value,
        endpoint: editable ? address.value.trim() : null,
        useBaseAddress: Boolean(editable && baseAddress.checked),
        authentication:
          editable && authentication.value !== "auto"
            ? authentication.value
            : null,
        discoverModels: !editable || discover.checked,
        modelsEndpoint:
          editable && discover.checked
            ? modelsEndpoint.value.trim() || null
            : null,
        chatEndpoint:
          editable && baseAddress.checked
            ? chatEndpoint.value.trim() || null
            : null,
        responsesEndpoint:
          editable && baseAddress.checked
            ? responsesEndpoint.value.trim() || null
            : null,
        name: displayName.value.trim() || null,
        enableTools: enableTools.checked,
        models: includeModels
          ? Array.from(rows.children, (row: any) => row.readModel())
          : [],
      },
      apiKey: !key.disabled && key.value.trim() ? key.value.trim() : null,
      clearCredential: clear.checked,
    };
  }

  function validConnection() {
    return [
      id,
      address,
      modelsEndpoint,
      chatEndpoint,
      responsesEndpoint,
      key,
    ].every((input) => input.reportValidity());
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
    if (
      !id.value.trim() ||
      !id.validity.valid ||
      !address.validity.valid ||
      !modelsEndpoint.validity.valid ||
      !key.validity.valid
    )
      return false;
    if (
      draft.provider.kind === "compatible" &&
      draft.provider.authentication !== "bearer" &&
      draft.provider.authentication !== "api-key"
    )
      return true;
    return Boolean(
      draft.apiKey ||
      (!draft.clearCredential &&
        provider.hasCredential &&
        draft.provider.kind === provider.kind &&
        draft.provider.endpoint === provider.endpoint &&
        draft.provider.authentication === (provider.authentication ?? null)),
    );
  }

  async function loadModels(manual = false) {
    clearRefreshTimer();
    if (pending) return;
    const draft = payload(false);
    if (!draft.provider.discoverModels) return;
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
      const savedConnection =
        !provider.draft &&
        !draft.apiKey &&
        !draft.clearCredential &&
        draft.provider.endpoint === provider.endpoint &&
        draft.provider.authentication === (provider.authentication ?? null) &&
        draft.provider.modelsEndpoint === (provider.modelsEndpoint ?? null) &&
        draft.provider.useBaseAddress === Boolean(provider.useBaseAddress) &&
        draft.provider.discoverModels === (provider.discoverModels !== false);
      const remote = savedConnection
        ? await json(
            "/settings/providers/" +
              encodeURIComponent(provider.id) +
              "/models",
            "GET",
            undefined,
            controller.signal,
          )
        : await json(
            "/settings/providers/discover",
            "POST",
            draft,
            controller.signal,
          );
      if (controller.signal.aborted) return;
      const configured = new Map<string, any>(
        Array.from(rows.children, (row: any) => [row.readModel().id, row]),
      );
      const remoteIds = new Set(remote.map((model) => model.id));
      for (const [id, row] of configured) {
        const model = row.readModel();
        if (
          model.discovered === true &&
          !remoteIds.has(id) &&
          !model.unavailable
        ) {
          row.replaceWith(addModel({ ...model, unavailable: true }));
        }
      }
      for (const model of remote) {
        const row = configured.get(model.id);
        if (!row) {
          addModel({ ...model, enabled: false, discovered: true });
          continue;
        }
        const previous = row.readModel();
        const next = {
          ...(previous.discovered === false ? previous : model),
          protocol: previous.protocol,
          enabled: previous.enabled,
          reasoningEffortOverride: previous.reasoningEffortOverride,
          discovered: previous.discovered ?? true,
        };
        if (previous.discovered === false) {
          next.protocols =
            previous.protocols?.map((route) => {
              const discovered = model.protocols?.find(
                (item) => item.id === route.id,
              );
              return discovered?.reasoningEfforts == null
                ? route
                : {
                    ...route,
                    reasoningEfforts: discovered.reasoningEfforts,
                    defaultReasoningEffort: discovered.defaultReasoningEffort,
                  };
            }) ??
            model.protocols?.filter((route) => route.id === previous.protocol);
        }
        if (
          !(
            kind.value === "compatible" && next.protocolSource !== "provider"
          ) &&
          next.protocols?.length &&
          !next.protocols.some((protocol) => protocol.id === next.protocol)
        )
          next.protocol = next.protocols[0].id;
        if (JSON.stringify(previous) === JSON.stringify(next)) continue;
        const focused = row.contains(document.activeElement)
          ? document.activeElement
          : null;
        const selector = focused?.matches("select")
          ? `td:nth-child(${focused.closest("td").cellIndex + 1}) select`
          : focused?.matches('input[type="checkbox"]')
            ? 'input[type="checkbox"]'
            : focused?.matches("button")
              ? "button"
              : null;
        const updated = addModel(next);
        row.replaceWith(updated);
        if (selector) updated.querySelector(selector)?.focus();
      }
      updateModelCount();
      setFeedback(
        modelStatus,
        `已刷新 · ${remote.length} 个上游模型`,
        "success",
      );
    } catch (error) {
      if (!controller.signal.aborted) {
        if (pending) setFeedback(modelStatus, "");
        else
          setFeedback(modelStatus, error.message || "刷新模型失败。", "error");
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

  const testInference = node("input");
  testInference.type = "checkbox";
  const inferenceModel = select([]);
  const inferenceModelField = field("推理测试模型", inferenceModel);
  inferenceModelField.hidden = true;
  function testableModels() {
    return Array.from(rows.children, (row: any) => row.readModel()).filter(
      (model) => model.enabled && model.id && !model.unavailable,
    );
  }
  function updateInferenceModels() {
    const previous = inferenceModel.value;
    const models = testableModels();
    inferenceModel.replaceChildren(
      ...models.map(
        (model) =>
          new Option(
            `${model.name || model.id} · ${protocolName(model.protocol)}`,
            model.id,
          ),
      ),
    );
    if (models.some((model) => model.id === previous))
      inferenceModel.value = previous;
  }
  testInference.onchange = () => {
    inferenceModelField.hidden = !testInference.checked;
    if (testInference.checked) updateInferenceModels();
  };
  const test = button("测试连接", () => {
    if (!validConnection()) return;
    const draft = payload(false);
    updateInferenceModels();
    const model = testableModels().find(
      (item) => item.id === inferenceModel.value,
    );
    if (
      (!draft.provider.discoverModels && !testInference.checked) ||
      (testInference.checked && !model)
    ) {
      setFeedback(
        status,
        "测试推理前，请添加并启用一个模型，再勾选推理测试。",
        "error",
      );
      return;
    }
    stopRefresh();
    perform("正在测试连接…", "测试连接失败", async () => {
      const result = await json("/settings/providers/test", "POST", {
        ...draft,
        testModel: testInference.checked ? model : null,
      });
      const results = [];
      if (result.modelCount !== null)
        results.push(`模型清单返回 ${result.modelCount} 个模型`);
      if (result.inferenceTested) results.push(`${model.id} 推理成功`);
      setFeedback(status, results.join(" · "), "success");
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
    refreshModels.disabled =
      value || (kind.value === "compatible" && !discover.checked);
    if (value) refreshModels.setAttribute("aria-busy", "true");
    else refreshModels.removeAttribute("aria-busy");
  }

  const remove = button("移除提供商", async () => {
    if (
      !(await confirmAction(
        `移除提供商「${provider.id}」？`,
        "此操作会删除所有已保存凭据，并丢弃未保存的修改。",
        "移除提供商",
      ))
    )
      return;
    stopRefresh();
    perform("正在移除提供商…", "移除提供商失败", async () => {
      await request(
        "/settings/providers/" + encodeURIComponent(provider.id),
        "DELETE",
      );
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
  operations.append(
    test,
    field("同时发送一次推理请求", testInference),
    inferenceModelField,
  );
  const modelHeading = node("h3", "模型");
  modelHeading.className = "model-heading";
  const modelActions = node("div");
  modelActions.className = "actions";
  modelActions.append(
    refreshModels,
    button("手动添加", () => {
      const row = addModel();
      modelSearch.value = "";
      enabledFilter.value = "all";
      updateModelCount();
      row.querySelector('input[type="text"]')?.focus();
      setDirty(true);
    }),
  );
  const actions = node("div");
  actions.className = "provider-actions";
  const cancel = node("a", "取消");
  cancel.href = providersPath;
  cancel.className = "button-link";
  cancel.onclick = returnToProviders;
  actions.append(indicator, cancel, save);

  showFieldValidation(form);
  form.append(
    fields,
    operations,
    modelHeading,
    modelActions,
    modelStatus,
    filters,
    modelCount,
    empty,
    tableContainer,
    danger,
    actions,
  );
  for (const model of provider.models ?? []) addModel(model);
  updateModelCount();
  updateType();
  if (provider.refresh?.lastSuccess)
    setFeedback(
      modelStatus,
      "上次成功刷新 " + new Date(provider.refresh.lastSuccess).toLocaleString(),
    );

  form.oninput = (event) => {
    if (filters.contains(event.target)) return;
    if (operations.contains(event.target)) return;
    setDirty(true);
    if (rows.contains(event.target)) updateModelCount();
    if (fields.contains(event.target) || event.target === clear) stopRefresh();
  };
  form.onfocusout = (event) => {
    if (pending) return;
    const leftForm = !form.contains(event.relatedTarget);
    const leftConnection =
      fields.contains(event.target) && !fields.contains(event.relatedTarget);
    if (!leftForm && !leftConnection) return;
    clearRefreshTimer();
    refreshTimer = window.setTimeout(() => startModelRefresh(), 200);
  };
  form.onsubmit = (event) => {
    event.preventDefault();
    // A blur-triggered refresh may still be queued when Save is clicked.
    const refresh =
      refreshTimer !== undefined
        ? (activeRefresh ?? startModelRefresh())
        : activeRefresh;
    clearRefreshTimer();
    perform("正在保存提供商…", "保存提供商失败", async () => {
      if (refresh) await refresh;
      await json(
        provider.draft
          ? "/settings/providers"
          : "/settings/providers/" + encodeURIComponent(provider.id),
        provider.draft ? "POST" : "PUT",
        payload(true),
      );
      setDirty(false);
      location.replace(providersPath);
    });
  };
  return startModelRefresh;
}

async function returnToProviders(event) {
  if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
  event.preventDefault();
  if (
    pending ||
    (dirty &&
      !(await confirmAction(
        "放弃未保存的修改？",
        "返回列表会丢弃当前提供商的修改。",
        "放弃修改",
      )))
  )
    return;
  setDirty(false);
  location.assign(providersPath);
}

export async function startSettings(page) {
  if (page.kind === "provider-list") {
    perform("正在加载提供商列表…", "加载提供商列表失败", async () => {
      const [types, providers] = await Promise.all([
        json("/settings/provider-types"),
        json("/settings/providers"),
      ]);
      providerTypes = types;
      renderComponent(el("provider-list"), ProviderList, {
        providers,
        typeNames: providerTypes,
      });
    });
    return;
  }

  document.querySelector<HTMLElement>("[data-providers-back]").onclick =
    returnToProviders;

  let refreshOnOpen;
  await perform("正在加载提供商配置…", "加载提供商配置失败", async () => {
    providerTypes = await json("/settings/provider-types");
    const provider =
      page.kind === "provider-new"
        ? { draft: true, id: "", kind: "zen", models: [] }
        : (await json("/settings/providers")).find(
            (item) => item.id === page.id,
          );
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
