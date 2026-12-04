<script>
  import ComposerPicker from "./ComposerPicker.svelte";
  import DirectoryPicker from "./DirectoryPicker.svelte";
  import { json } from "./api.js";
  let { workspaces, selectedId, disabled, onSelect, onAdded } = $props();
  let browsing = $state.raw(false);
  function setBrowsing(value) { browsing = typeof value === "function" ? value(browsing) : value; }
  let saving = $state.raw(false);
  function setSaving(value) { saving = typeof value === "function" ? value(saving) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  async function add(path) {
    setSaving(true);
    setError("");
    try {
      const result = await json("/settings/workspaces", "POST", { path, enable: !workspaces.enabled });
      onAdded(result);
      setBrowsing(false);
    } catch (error) {
      setError(error.message);
    } finally {
      setSaving(false);
    }
  }
</script>

<ComposerPicker kind="workspace" label="工作区" searchLabel="按名称或目录筛选工作区" items={[{ id: "", name: "不使用工作区" },
        ...workspaces.items.map(item => ({ ...item, detail: item.root }))]} selectedId={selectedId} disabled={disabled} onSelect={onSelect} onAdd={disabled ? undefined : () => { setError(""); setBrowsing(true); }} />
    {#if browsing}<section class="workspace-dialog inline-directory" aria-label="目录选择">
      <h2 id="workspace-dialog-title">新增工作区</h2>
      {#if error}<p role="alert">{error}</p>{/if}
      <fieldset disabled={saving}>
        <DirectoryPicker onSelect={add} onCancel={() => setBrowsing(false)} confirmLabel={workspaces.enabled ? "添加此工作区" : "启用并添加此工作区"} />
      </fieldset>
      {#if saving}<p role="status">正在添加工作区…</p>{/if}
    </section>{/if}
