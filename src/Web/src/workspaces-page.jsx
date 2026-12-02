import { useEffect, useRef, useState } from "preact/hooks";
import { createPortal } from "preact/compat";
import { json } from "./api.js";
import { Icon } from "./icon.jsx";

export function DirectoryPicker({ onSelect, onCancel, busy = false, confirmLabel = "选择此目录" }) {
  const [request, setRequest] = useState({ path: null, fill: true });
  const [listing, setListing] = useState(null);
  const [query, setQuery] = useState("");
  const [typedPath, setTypedPath] = useState("");
  const [error, setError] = useState("");
  const [expanded, setExpanded] = useState(false);
  const list = useRef(null);
  const searchBox = useRef(null);
  useEffect(() => {
    const controller = new AbortController();
    const suffix = request.path === null ? "" : "?path=" + encodeURIComponent(request.path);
    setListing(null);
    setError("");
    const timer = setTimeout(() => json("/settings/workspaces/directories" + suffix, "GET", undefined, controller.signal)
      .then(result => {
        if (controller.signal.aborted) return;
        setListing(result);
        if (request.fill) setTypedPath(result.path);
      }).catch(error => { if (!controller.signal.aborted) setError(error.message); }), request.fill ? 0 : 150);
    return () => { clearTimeout(timer); controller.abort(); };
  }, [request]);

  const terms = query.toLowerCase().trim().split(/\s+/).filter(Boolean);
  const matches = listing?.items.filter(item => {
    const name = item.name.toLowerCase();
    return terms.every(term => {
      let index = 0;
      for (const char of term) {
        index = name.indexOf(char, index) + 1;
        if (index === 0) return false;
      }
      return true;
    });
  }) ?? [];
  function navigate(next) {
    setTypedPath(next);
    setQuery("");
    setRequest({ path: next, fill: true });
  }

  function input(value) {
    setTypedPath(value);
    const separator = Math.max(value.lastIndexOf("/"), value.lastIndexOf("\\"));
    const parent = separator >= 0 ? value.slice(0, separator + 1) : listing?.path ?? request.path;
    setQuery(value.slice(separator + 1));
    if (parent !== request.path && parent !== listing?.path)
      setRequest({ path: parent, fill: false });
  }

  async function confirm() {
    const value = typedPath.trim();
    if (!value) return;
    if (listing?.path === value) {
      onSelect(listing.path);
      return;
    }
    try {
      const result = await json("/settings/workspaces/validate-directory?path=" + encodeURIComponent(value));
      onSelect(result.path);
    } catch (error) {
      setError(error.message);
    }
  }

  function handleKey(event) {
    if (busy || event.isComposing) return;
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      onCancel();
    } else if (event.key === "ArrowUp" && event.altKey && listing?.parent != null) {
      event.preventDefault();
      navigate(listing.parent);
    } else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      confirm();
    } else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      const rows = Array.from(list.current?.querySelectorAll("button") ?? []);
      const current = rows.indexOf(event.target);
      if (!rows.length || (current < 0 && event.target !== searchBox.current)) return;
      event.preventDefault();
      if (current === 0 && event.key === "ArrowUp") searchBox.current?.focus();
      else rows[Math.max(0, Math.min(rows.length - 1, current + (event.key === "ArrowDown" ? 1 : -1)))]?.focus();
    }
  }

  return <section aria-label="目录选择" class="tool-config host-directory-picker" onKeyDown={handleKey}
    onFocusOut={event => { if (!event.currentTarget.contains(event.relatedTarget)) setExpanded(false); }}>
    <div class="host-directory-row">
      <button type="button" disabled={busy || listing?.parent == null}
        onClick={() => { searchBox.current?.focus(); navigate(listing.parent); }}>上一级</button>
      <input ref={searchBox} aria-label="Host 目录路径或筛选词" value={typedPath}
        placeholder="输入路径或筛选目录" autoComplete="off"
      onFocus={() => setExpanded(true)}
      onInput={event => input(event.currentTarget.value)}
      onKeyDown={event => {
        if (event.key !== "Enter" || event.ctrlKey || event.metaKey || event.isComposing) return;
        event.preventDefault();
        if (query && matches.length) navigate(matches[0].path);
        else confirm();
      }} />
    </div>
    {error && <p role="alert">{error}</p>}
    {!listing && !error && <p role="status">正在读取目录…</p>}
    {listing && expanded && <>
      <ul class="tool-list" ref={list} aria-label="当前目录列表">
        {matches.map(item => <li key={item.path}><button type="button"
          onClick={() => { searchBox.current?.focus(); navigate(item.path); }}>{item.name}</button></li>)}
      </ul>
      {matches.length === 0 && <p role="status">没有匹配的子目录。</p>}
    </>}
    <footer class="workspace-dialog-footer">
      <button type="button" disabled={busy} onClick={onCancel}>取消选择</button>
      <button type="button" disabled={busy || !typedPath.trim()} onClick={confirm}>{confirmLabel}</button>
    </footer>
  </section>;
}

export function WorkspacesPage() {
  const [config, setConfig] = useState(null);
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState(null);
  const [query, setQuery] = useState("");
  const [selectedId, setSelectedId] = useState(null);
  const [original, setOriginal] = useState(null);
  const [picking, setPicking] = useState(false);
  const directoryDialog = useRef(null);
  const [validating, setValidating] = useState(false);

  useEffect(() => {
    const dialog = directoryDialog.current;
    if (!picking || !dialog) return;
    dialog.showModal();
    return () => dialog.close();
  }, [picking]);

  useEffect(() => {
    const controller = new AbortController();
    json("/settings/workspaces", "GET", undefined, controller.signal).then(setConfig)
      .catch(error => { if (!controller.signal.aborted) setNotice({ text: error.message, error: true }); });
    return () => controller.abort();
  }, []);

  const search = query.trim().toLowerCase();
  const matches = (config?.items ?? []).filter(item =>
    [item.name, item.root].some(value => value.toLowerCase().includes(search)));
  const selected = config?.items.find(item => item.id === selectedId);

  function back() {
    if (selected?.isNew) {
      setConfig(current => ({ ...current, items: current.items.filter(item => item.id !== selected.id) }));
    } else if (original) {
      change(original.id, original);
    }
    setOriginal(null);
    setSelectedId(null);
    setPicking(false);
    setNotice(null);
  }

  function change(id, fields) {
    setConfig(current => ({ ...current, items: current.items.map(item =>
      item.id === id ? { ...item, ...fields } : item) }));
  }

  function add() {
    const id = crypto.randomUUID();
    setConfig(current => ({ ...current, items: [...current.items,
      { id, name: "", root: "", isNew: true }
    ] }));
    setQuery("");
    setSelectedId(id);
  }

  async function save(event) {
    event.preventDefault();
    const missingDirectory = config.items.find(item => !item.root.trim());
    if (missingDirectory) {
      setQuery("");
      setSelectedId(missingDirectory.id);
      setNotice({ text: "请选择工作区目录。", error: true });
      return;
    }
    setSaving(true);
    setNotice(null);
    try {
      setConfig(await json("/settings/workspaces", "PUT", config));
      setSelectedId(null);
      setOriginal(null);
      setPicking(false);
      setNotice({ text: "工作区设置已保存。" });
    } catch (error) {
      setNotice({ text: error.message, error: true });
    } finally {
      setSaving(false);
    }
  }

  async function validateDirectory() {
    setValidating(true);
    setNotice(null);
    try {
      const result = await json("/settings/workspaces/validate-directory?path=" + encodeURIComponent(selected.root));
      change(selected.id, { root: result.path });
      setNotice({ text: "目录有效，已转换为 Host 绝对路径。" });
    } catch (error) {
      setNotice({ text: error.message, error: true });
    } finally {
      setValidating(false);
    }
  }

  return <main id="settings">
    <div class="settings-heading">
      <h1>{selected ? selected.isNew ? "新增工作区" : "编辑工作区" : "工作区"}</h1>
      {selected ? <button type="button" disabled={saving || validating} onClick={back}><Icon name="back" />返回列表</button>
        : config?.enabled && <button type="button" disabled={saving} onClick={add}><Icon name="plus" />添加工作区</button>}
    </div>
    <div id="settings-status" class="feedback">
      <span role="status">{notice?.error ? "" : notice?.text ?? (!config ? "正在加载工作区…" : "")}</span>
      <span role="alert">{notice?.error ? notice.text : ""}</span>
    </div>
    {config && !selected && <section class="provider-detail" aria-label="工作区列表">
      <form class="workspace-toolbar" onSubmit={save}>
        <label><input type="checkbox" checked={config.enabled} disabled={saving}
          onChange={event => setConfig({ ...config, enabled: event.currentTarget.checked })} /> 启用 Workspace</label>
        <button type="submit" disabled={saving}>{saving ? "保存中…" : "保存设置"}</button>
      </form>
      {config.enabled && <>
        <label class="tool-search">筛选工作区<input type="search" value={query} placeholder="按名称或目录筛选"
          onInput={event => setQuery(event.currentTarget.value)} /></label>
        <ul class="provider-list">
          {matches.map(item => <li key={item.id}>
            <div><strong>{item.name}</strong><small>{item.root}</small></div>
            <button type="button" disabled={saving} aria-label={`编辑 ${item.name}`} onClick={() => {
              setOriginal(item);
              setSelectedId(item.id);
              setNotice(null);
            }}>编辑</button>
          </li>)}
        </ul>
        {matches.length === 0 && <p role="status">{search ? "没有匹配的工作区。" : "尚未添加工作区。"}</p>}
      </>}
    </section>}
    {selected && <section class="provider-detail" aria-label="工作区详情">
      <form id="settings-form" class="workspace-form" onSubmit={save}>
        <fieldset class="provider-fields" disabled={saving || validating}>
            <label>名称<input value={selected.name} placeholder={selected.isNew ? "可留空" : undefined}
              onInput={event => change(selected.id, { name: event.currentTarget.value })} /></label>
            <div class="workspace-directory">
              <label htmlFor="workspace-root">目录</label>
              <div class="workspace-path-field">
                <input id="workspace-root" value={selected.root} readOnly={!selected.isNew}
                  onInput={event => change(selected.id, { root: event.currentTarget.value })} />
                {selected.isNew && <button type="button" aria-haspopup="dialog"
                  onClick={() => setPicking(true)}>浏览</button>}
              </div>
              {selected.isNew &&
              <button type="button" disabled={!selected.root.trim()} onClick={validateDirectory}>校验路径</button>
              }
            </div>
        </fieldset>
        <div class="provider-actions">
          <button type="button" disabled={saving || validating} onClick={back}>取消</button>
          <button type="submit" disabled={saving || validating}>{saving ? "保存中…" : "保存工作区"}</button>
        </div>
      </form>
    </section>}
    {picking && selected?.isNew && createPortal(
      <dialog ref={directoryDialog} class="workspace-dialog" aria-labelledby="workspace-directory-title"
        onCancel={event => { event.preventDefault(); setPicking(false); }}>
        <h2 id="workspace-directory-title">选择文件夹</h2>
        <DirectoryPicker onCancel={() => setPicking(false)} onSelect={root => {
          change(selected.id, { root });
          setPicking(false);
        }} />
      </dialog>, document.body)}
  </main>;
}
