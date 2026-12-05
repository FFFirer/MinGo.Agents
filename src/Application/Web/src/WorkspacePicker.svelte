<script>
  import ComposerPicker from "./ComposerPicker.svelte";
  import DirectoryPicker from "./DirectoryPicker.svelte";
  import { json } from "./api.js";
  let { workspaces, selectedId, disabled, onSelect, onAdded } = $props();
  let browsing = $state.raw(false);
  function setBrowsing(value) { browsing = typeof value === "function" ? value(browsing) : value; }
  let dialog = $state(null);
  $effect(() => {
    dialog?.showModal();
  });
  let saving = $state.raw(false);
  function setSaving(value) { saving = typeof value === "function" ? value(saving) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  function closeDirectoryPicker() {
    dialog?.close();
    setBrowsing(false);
  }

  async function add(path) {
    setSaving(true);
    setError("");
    try {
      const result = await json("/settings/workspaces", "POST", { path, enable: !workspaces.enabled });
      onAdded(result);
      closeDirectoryPicker();
    } catch (error) {
      setError(error.message);
    } finally {
      setSaving(false);
    }
  }
</script>

<ComposerPicker kind="workspace" label="工作区" searchLabel="按名称或目录筛选工作区" items={[{ id: "", name: "不使用工作区" },
        ...workspaces.items.map(item => ({ ...item, detail: item.root }))]} selectedId={selectedId} disabled={disabled} onSelect={onSelect} onAdd={disabled ? undefined : () => { setError(""); setBrowsing(true); }} />
{#if browsing}
  <dialog bind:this={dialog} class="workspace-dialog composer-workspace-dialog" aria-labelledby="workspace-dialog-title" oncancel={event => {
    event.preventDefault();
    if (!saving) closeDirectoryPicker();
  }}>
    <h2 id="workspace-dialog-title">新增工作区</h2>
    {#if error}<p role="alert">{error}</p>{/if}
    <fieldset disabled={saving}>
      <DirectoryPicker onSelect={add} onCancel={closeDirectoryPicker} busy={saving} confirmLabel={workspaces.enabled ? "添加工作区" : "启用并添加"} />
    </fieldset>
    {#if saving}<p role="status">正在添加工作区…</p>{/if}
  </dialog>
{/if}
