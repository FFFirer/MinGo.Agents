<script>
  import ComposerPicker from "./ComposerPicker.svelte";
  import DirectoryPickerDialog from "./DirectoryPickerDialog.svelte";
  import { json } from "./api.js";
  let { workspaces, selectedId, disabled, onSelect, onAdded } = $props();
  let browsing = $state.raw(false);
  function setBrowsing(value) { browsing = typeof value === "function" ? value(browsing) : value; }
  let saving = $state.raw(false);
  function setSaving(value) { saving = typeof value === "function" ? value(saving) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  function closeDirectoryPicker() {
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
  <DirectoryPickerDialog title="新增工作区" onSelect={add} onCancel={closeDirectoryPicker}
    busy={saving} {error} status={saving ? "正在添加工作区…" : ""}
    confirmLabel={workspaces.enabled ? "添加工作区" : "启用并添加"} />
{/if}
