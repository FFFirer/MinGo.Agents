<script>
  import { json } from "./api.js";
  import Icon from "./Icon.svelte";
  import DirectoryPicker from "./DirectoryPicker.svelte";
  import { untrack } from "svelte";
  let config = $state.raw(null);
  function setConfig(value) { config = typeof value === "function" ? value(config) : value; }
  let saving = $state.raw(false);
  function setSaving(value) { saving = typeof value === "function" ? value(saving) : value; }
  let notice = $state.raw(null);
  function setNotice(value) { notice = typeof value === "function" ? value(notice) : value; }
  let query = $state.raw("");
  function setQuery(value) { query = typeof value === "function" ? value(query) : value; }
  let selectedId = $state.raw(null);
  function setSelectedId(value) { selectedId = typeof value === "function" ? value(selectedId) : value; }
  let original = $state.raw(null);
  function setOriginal(value) { original = typeof value === "function" ? value(original) : value; }
  let picking = $state.raw(false);
  function setPicking(value) { picking = typeof value === "function" ? value(picking) : value; }
  let validating = $state.raw(false);
  function setValidating(value) { validating = typeof value === "function" ? value(validating) : value; }
  $effect(() => {
    return untrack(() => {
    const controller = new AbortController();
    json("/settings/workspaces", "GET", undefined, controller.signal).then(setConfig)
      .catch(error => { if (!controller.signal.aborted) setNotice({ text: error.message, error: true }); });
    return () => controller.abort();
  });
  });
  const search = $derived(query.trim().toLowerCase());
  const matches = $derived((config?.items ?? []).filter(item =>
    [item.name, item.root].some(value => value.toLowerCase().includes(search))));
  const selected = $derived(config?.items.find(item => item.id === selectedId));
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
</script>

<main id="settings">
    <div class="settings-heading">
      <h1>{selected ? selected.isNew ? "新增工作区" : "编辑工作区" : "工作区"}</h1>
      {#if selected}<button type="button" disabled={saving || validating} onclick={back}><Icon name="back" />返回列表</button>{:else}{#if config?.enabled}<button type="button" disabled={saving} onclick={add}><Icon name="plus" />添加工作区</button>{/if}{/if}
    </div>
    <div id="settings-status" class="feedback">
      <span role="status">{notice?.error ? "" : notice?.text ?? (!config ? "正在加载工作区…" : "")}</span>
      <span role="alert">{notice?.error ? notice.text : ""}</span>
    </div>
    {#if config && !selected}<section class="provider-detail" aria-label="工作区列表">
      <form class="workspace-toolbar" onsubmit={save}>
        <label><input type="checkbox" checked={config.enabled} disabled={saving} onchange={event => setConfig({ ...config, enabled: event.currentTarget.checked })} /> 启用 Workspace</label>
        <button type="submit" disabled={saving}>{saving ? "保存中…" : "保存设置"}</button>
      </form>
      {#if config.enabled}
        <label class="tool-search">筛选工作区<input type="search" value={query} placeholder="按名称或目录筛选" oninput={event => setQuery(event.currentTarget.value)} /></label>
        <ul class="provider-list">
          {#each matches as item (item.id)}<li>
            <div><strong>{item.name}</strong><small>{item.root}</small></div>
            <button type="button" disabled={saving} aria-label={`编辑 ${item.name}`} onclick={() => {
              setOriginal(item);
              setSelectedId(item.id);
              setNotice(null);
            }}>编辑</button>
          </li>{/each}
        </ul>
        {#if matches.length === 0}<p role="status">{search ? "没有匹配的工作区。" : "尚未添加工作区。"}</p>{/if}
      {/if}
    </section>{/if}
    {#if selected}<section class="provider-detail" aria-label="工作区详情">
      <form id="settings-form" class="workspace-form" onsubmit={save}>
        <fieldset class="provider-fields" disabled={saving || validating}>
            <label>名称<input value={selected.name} placeholder={selected.isNew ? "可留空" : undefined} oninput={event => change(selected.id, { name: event.currentTarget.value })} /></label>
            <div class="workspace-directory">
              <label for="workspace-root">目录</label>
              <div class="workspace-path-field">
                <input id="workspace-root" value={selected.root} readOnly={!selected.isNew} oninput={event => change(selected.id, { root: event.currentTarget.value })} />
                {#if selected.isNew}<button type="button" aria-expanded={picking} aria-controls="workspace-directory-picker" onclick={() => setPicking(true)}>浏览</button>{/if}
              </div>
              {#if selected.isNew}<button type="button" disabled={!selected.root.trim()} onclick={validateDirectory}>校验路径</button>{/if}
            </div>
        </fieldset>
        <div class="provider-actions">
          <button type="button" disabled={saving || validating} onclick={back}>取消</button>
          <button type="submit" disabled={saving || validating}>{saving ? "保存中…" : "保存工作区"}</button>
        </div>
      </form>
    </section>{/if}
    {#if picking && selected?.isNew}<section id="workspace-directory-picker" class="workspace-dialog inline-directory" aria-label="目录选择">
        <h2 id="workspace-directory-title">选择文件夹</h2>
        <DirectoryPicker onCancel={() => setPicking(false)} onSelect={root => {
          change(selected.id, { root });
          setPicking(false);
        }} />
      </section>{/if}
  </main>
