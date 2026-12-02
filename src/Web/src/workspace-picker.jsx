import { useEffect, useRef, useState } from "preact/hooks";
import { createPortal } from "preact/compat";
import { ComposerPicker } from "./model-picker.jsx";
import { DirectoryPicker } from "./workspaces-page.jsx";
import { json } from "./api.js";

export function WorkspacePicker({ workspaces, selectedId, disabled, onSelect, onAdded }) {
  const [browsing, setBrowsing] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const dialog = useRef(null);
  useEffect(() => {
    const element = dialog.current;
    if (!browsing || !element) return;
    element.showModal();
    return () => element.close();
  }, [browsing]);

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

  return <>
    <ComposerPicker kind="workspace" label="工作区" searchLabel="按名称或目录筛选工作区"
      items={[{ id: "", name: "不使用工作区" },
        ...workspaces.items.map(item => ({ ...item, detail: item.root }))]}
      selectedId={selectedId} disabled={disabled} onSelect={onSelect}
      onAdd={disabled ? undefined : () => { setError(""); setBrowsing(true); }} />
    {browsing && createPortal(<dialog ref={dialog} class="workspace-dialog" aria-labelledby="workspace-dialog-title"
      onCancel={event => { event.preventDefault(); if (!saving) setBrowsing(false); }}>
      <h2 id="workspace-dialog-title">新增工作区</h2>
      {error && <p role="alert">{error}</p>}
      <fieldset disabled={saving}>
        <DirectoryPicker onSelect={add} onCancel={() => setBrowsing(false)}
          confirmLabel={workspaces.enabled ? "添加此工作区" : "启用并添加此工作区"} />
      </fieldset>
      {saving && <p role="status">正在添加工作区…</p>}
    </dialog>, document.body)}
  </>;
}
