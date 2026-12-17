import { createEffect, createMemo, createSignal, For, JSX, onCleanup, onMount, Show } from "solid-js";
import { json, request } from "./api.ts";
import Button from "./Button.tsx";
import RegistrySkills from "./RegistrySkills.tsx";
import GitHubSkillPreview from "./GitHubSkillPreview.tsx";
import PackageVersions from "./PackageVersions.tsx";
import { confirmAction } from "./notifications.ts";
import {
  importSkill, managementPath, ManagedSkill, SkillPreview, SkillStatus,
  skillErrorMessage, skillOrigin, skillStatuses, skillValidationMessage,
} from "./skills.ts";

type WorkspaceChoice = { id: string; name: string };
type LibraryDiagnostic = { id: string; name: string; errorCode: string | null; limit: string | null };

export default function SkillsPage(props: { navigationToggle: () => JSX.Element }) {
  const [workspaces, setWorkspaces] = createSignal<WorkspaceChoice[]>([]);
  const [workspaceError, setWorkspaceError] = createSignal("");
  const [workspace, setWorkspace] = createSignal("");
  const [source, setSource] = createSignal("");
  const [status, setStatus] = createSignal<SkillStatus | "">("");
  const [entries, setEntries] = createSignal<ManagedSkill[]>([]);
  const [libraries, setLibraries] = createSignal<LibraryDiagnostic[]>([]);
  const [loading, setLoading] = createSignal(true);
  const [listError, setListError] = createSignal("");
  const [notice, setNotice] = createSignal("");
  const [error, setError] = createSignal("");
  const [selected, setSelected] = createSignal<string>();
  const [preview, setPreview] = createSignal<SkillPreview>();
  const [previewError, setPreviewError] = createSignal("");
  const [saving, setSaving] = createSignal(false);
  const [file, setFile] = createSignal<File>();
  let dialog!: HTMLDialogElement;
  let refresh!: HTMLButtonElement;
  let input!: HTMLInputElement;
  let opener: HTMLElement | undefined;
  let list: AbortController | undefined;
  let detail: AbortController | undefined;
  const lifetime = new AbortController();
  onCleanup(() => { lifetime.abort(); list?.abort(); detail?.abort(); });

  const visible = createMemo(() => entries().filter((item) =>
    (!source() || item.source === source()) && (!status() || item.status === status())));

  async function loadWorkspaces() {
    setWorkspaceError("");
    try {
      const result: { enabled: boolean; items: WorkspaceChoice[] } =
        await json("/workspaces", "GET", undefined, lifetime.signal);
      if (!lifetime.signal.aborted) setWorkspaces(result.enabled ? result.items : []);
    } catch (cause) {
      if (!lifetime.signal.aborted) setWorkspaceError(skillErrorMessage(cause));
    }
  }

  onMount(() => { void loadWorkspaces(); });

  async function reload(scope: string) {
    list?.abort();
    const query = new AbortController();
    list = query;
    setLoading(true);
    setListError("");
    try {
      const [items, diagnostics]: [ManagedSkill[], LibraryDiagnostic[]] = await Promise.all([
        json(managementPath(scope), "GET", undefined, query.signal),
        json(`${managementPath(scope)}/libraries`, "GET", undefined, query.signal),
      ]);
      if (!query.signal.aborted) { setEntries(items); setLibraries(diagnostics); }
    } catch (cause) {
      if (!query.signal.aborted) setListError(skillErrorMessage(cause));
    } finally {
      if (!query.signal.aborted) setLoading(false);
    }
  }

  createEffect(() => { void reload(workspace()); });

  async function loadPreview(id: string) {
    detail?.abort();
    const query = new AbortController();
    detail = query;
    setPreview(undefined);
    setPreviewError("");
    try {
      const data: SkillPreview = await json(managementPath(workspace(), id), "GET", undefined, query.signal);
      if (!query.signal.aborted) setPreview(data);
    } catch (cause) {
      if (!query.signal.aborted) setPreviewError(skillErrorMessage(cause));
    }
  }

  function openPreview(id: string, trigger?: HTMLElement) {
    opener = trigger;
    setSelected(id);
    void loadPreview(id);
    dialog.showModal();
  }

  function closePreview() {
    detail?.abort();
    setSelected(undefined);
    setPreview(undefined);
    (opener?.isConnected ? opener : refresh).focus();
  }

  async function upload(event: SubmitEvent) {
    event.preventDefault();
    const uploadFile = file();
    if (!uploadFile || saving()) return;
    setSaving(true);
    setError("");
    setNotice("");
    try {
      const imported = await importSkill(uploadFile, lifetime.signal);
      if (lifetime.signal.aborted) return;
      input.value = "";
      setFile(undefined);
      setSource("application");
      setStatus("");
      setNotice("技能已导入，可预览后启用。");
      void reload("");
      openPreview(imported.id, input);
    } catch (cause) {
      if (!lifetime.signal.aborted) setError(skillErrorMessage(cause));
    } finally {
      if (!lifetime.signal.aborted) setSaving(false);
    }
  }

  async function update(item: SkillPreview, action: "enable" | "disable" | "remove") {
    if (saving() || !item.digest) return;
    setSaving(true);
    setError("");
    try {
      if (action === "remove" && !await confirmAction(
        `移除 ${item.name}？`, "移除会删除应用库的技能文件。只需暂停使用时，可改为禁用。", "移除技能",
      )) return;
      const scope = workspace();
      const path = managementPath(scope, item.id);
      setNotice("");
      if (action === "remove") {
        await request(path + "?digest=" + encodeURIComponent(item.digest), "DELETE", undefined, lifetime.signal);
        if (lifetime.signal.aborted) return;
        dialog.close();
        setNotice("技能已移除。");
      } else {
        await request(path + "/state", "PUT", {
          enabled: action === "enable", digest: item.digest, revision: item.registryRevision,
        }, lifetime.signal);
        if (lifetime.signal.aborted) return;
        setNotice(action === "enable" ? "技能已启用。" : "技能已禁用。");
        void loadPreview(item.id);
      }
      void reload(scope);
    } catch (cause) {
      if (lifetime.signal.aborted) return;
      if (cause instanceof Error && "status" in cause && (cause.status === 409 || cause.status === 404)) {
        setPreview(undefined);
        setPreviewError("技能已变更或移除。请重新读取预览，确认当前版本。");
        void reload(workspace());
      } else {
        setError(skillErrorMessage(cause));
      }
    } finally {
      if (!lifetime.signal.aborted) setSaving(false);
    }
  }

  return (
    <main id="settings" class="skills-settings">
      <div class="settings-heading">
        <div class="page-title">
          {props.navigationToggle()}
          <h1>技能</h1>
        </div>
        <Button ref={refresh} type="button" disabled={saving()} onClick={async () => { const scope = workspace(); try { await json(`${managementPath(scope)}/refresh`, "POST"); if (scope === workspace()) await reload(scope); } catch (error) { if (scope === workspace()) setListError(skillErrorMessage(error)); } }}>
          刷新清单
        </Button>
      </div>
      <div class="workspace-toolbar">
        <label>
          技能库
          <select value={workspace()} disabled={saving()} onChange={(event) => {
            setEntries([]);
            setSource("");
            setError("");
            setNotice("");
            setWorkspace(event.currentTarget.value);
          }}>
            <option value="">应用库和内置技能</option>
            <For each={workspaces()}>{(item) => <option value={item.id}>项目 · {item.name}</option>}</For>
          </select>
        </label>
        <Show when={!workspace()}>
          <label>
            来源
            <select value={source()} onChange={(event) => setSource(event.currentTarget.value)}>
              <option value="">全部</option>
              <option value="application">应用库</option>
              <option value="mounted">挂载库</option>
              <option value="registry">已安装包</option>
              <option value="inline">内置</option>
            </select>
          </label>
        </Show>
        <label>
          状态
          <select value={status()} onChange={(event) => {
            const value = event.currentTarget.value;
            setStatus(value && value in skillStatuses ? value as SkillStatus : "");
          }}>
            <option value="">全部</option>
            <For each={Object.entries(skillStatuses)}>{([id, label]) => <option value={id}>{label}</option>}</For>
          </select>
        </label>
      </div>
      <Show when={!workspace()}><RegistrySkills /><GitHubSkillPreview onChanged={() => void reload(workspace())} /></Show>
      <For each={libraries().filter(item => item.errorCode)}>{(item) => <p role="alert">{item.name || item.id}：{skillValidationMessage(item.errorCode!)}{item.limit ? ` (${item.limit})` : ""}</p>}</For>
      <Show when={workspaceError()}>
        <p role="alert">无法读取项目清单。{workspaceError()}</p>
        <Button type="button" onClick={() => void loadWorkspaces()}>重试读取项目</Button>
      </Show>
      <Show when={!workspace()}>
        <form class="skills-import" onSubmit={upload}>
          <label for="skill-file">导入 SKILL.md</label>
          <input ref={input} id="skill-file" type="file" accept=".md,text/markdown" required disabled={saving()}
            onChange={(event) => setFile(event.currentTarget.files?.[0])} />
          <Button type="submit" disabled={saving() || !file()}>导入技能</Button>
        </form>
      </Show>
      <Show when={!selected() && notice()}><p role="status">{notice()}</p></Show>
      <Show when={!selected() && error()}><p role="alert">{error()}</p></Show>
      <Show when={loading()}><p role="status">正在读取技能清单…</p></Show>
      <Show when={listError()}>
        <p role="alert">{listError()}</p>
        <Button type="button" onClick={() => void reload(workspace())}>重试读取清单</Button>
      </Show>
      <Show when={!loading() && !listError()}>
        <Show when={visible().length} fallback={<p>没有符合条件的技能。</p>}>
          <ul class="provider-list" aria-label="技能清单">
            <For each={visible()}>{(item) => (
              <li>
                <div>
                  <strong>{item.name}</strong>
                  <small>{skillOrigin(item)} · {skillStatuses[item.status]}</small>
                  <Show when={item.description}><small>{item.description}</small></Show>
                </div>
                <Button type="button" aria-label={`预览 ${item.name}`} aria-haspopup="dialog"
                  onClick={(event) => { setError(""); setNotice(""); openPreview(item.id, event.currentTarget); }}>
                  预览
                </Button>
              </li>
            )}</For>
          </ul>
        </Show>
      </Show>
      <dialog ref={dialog} class="workspace-dialog skill-preview" aria-labelledby="skill-preview-title"
        onClose={closePreview} onCancel={(event) => { if (saving()) event.preventDefault(); }}>
        <div class="settings-heading">
          <h2 id="skill-preview-title">{preview()?.name ?? "技能预览"}</h2>
          <Button type="button" autofocus disabled={saving()} onClick={() => dialog.close()}>关闭预览</Button>
        </div>
        <Show when={notice()}><p role="status">{notice()}</p></Show>
        <Show when={error()}><p role="alert">{error()}</p></Show>
        <Show when={previewError()}>
          <p role="alert">{previewError()}</p>
          <Button type="button" onClick={() => { const id = selected(); if (id) void loadPreview(id); }}>重新读取预览</Button>
        </Show>
        <Show when={selected() && !preview() && !previewError()}><p role="status">正在读取预览…</p></Show>
        <Show when={preview()}>{(item) => (
          <>
            <p>{skillOrigin(item())} · {skillStatuses[item().status]}</p>
            <Show when={item().description}><p>{item().description}</p></Show>
            <Show when={item().digest}><p>版本 <code>{item().digest}</code></p></Show>
            <Show when={item().errorCode}>{(code) => <p role="alert">{skillValidationMessage(code())}</p>}</Show>
            <p>{item().requiresWorkspace ? "要求绑定工作区。" : "无需工作区。"}</p>
            <Show when={item().requiredTools.length}><p>所需工具 {item().requiredTools.join("、")}</p></Show>
            <Show when={item().compatibility}><p>兼容性声明 {item().compatibility}。请核对声明中的外部依赖。</p></Show>
            <Show when={item().allowedTools}><p>工具声明 {item().allowedTools}。运行权限由会话配置决定。</p></Show>
            <Show when={item().source === "registry"}><PackageVersions id={item().id.slice(9)} onChanged={() => { dialog.close(); closePreview(); void reload(workspace()); }} /></Show>
            <Show when={item().source === "mounted"}><p>当前只加载正文，未加载附属资源。</p></Show>
            <Show when={item().text}>
              <p>选用后，正文会发送给本轮使用的模型。请确认正文和模型的数据使用范围。</p>
              <pre aria-label="技能正文" tabIndex={0}>{item().text}</pre>
            </Show>
            <div class="provider-actions">
              <Show when={item().canEnable && item().text && item().status !== "enabled"}>
                <Button type="button" disabled={saving()} onClick={() => void update(item(), "enable")}>启用此版本</Button>
              </Show>
              <Show when={item().canEnable && (item().status === "enabled" || item().status === "changed")}>
                <Button type="button" disabled={saving()} onClick={() => void update(item(), "disable")}>禁用技能</Button>
              </Show>
              <Show when={item().canRemove && item().digest}>
                <Button type="button" disabled={saving()} onClick={() => void update(item(), "remove")}>移除技能</Button>
              </Show>
            </div>
          </>
        )}</Show>
      </dialog>
    </main>
  );
}
