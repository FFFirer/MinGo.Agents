import { Icon } from "./icon.jsx";
import { useEffect, useRef, useState } from "preact/hooks";

export function ModelPicker({ models, selectedId, disabled, onSelect }) {
  return <ComposerPicker items={models} selectedId={selectedId} disabled={disabled} onSelect={onSelect}
    kind="model" label="模型" searchLabel="搜索模型或提供商" />;
}

export function ComposerPicker({ items, selectedId, disabled, onSelect, kind, label, searchLabel, describedBy, onAdd }) {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const root = useRef(null);
  const trigger = useRef(null);
  const search = useRef(null);
  const selected = items.find(item => item.id === selectedId);
  const expanded = open && !disabled;
  const terms = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const groups = new Map();
  for (const item of items) {
    const group = item.provider ?? "";
    const searchable = `${item.name} ${item.id} ${group} ${item.detail ?? ""}`.toLowerCase();
    if (!terms.every(term => searchable.includes(term))) continue;
    if (!groups.has(group)) groups.set(group, []);
    groups.get(group).push(item);
  }

  function close(restoreFocus = false) {
    setOpen(false);
    setQuery("");
    if (restoreFocus) trigger.current?.focus();
  }

  useEffect(() => {
    if (disabled) close();
  }, [disabled]);

  useEffect(() => {
    if (!expanded) return;
    const initialFocus = search.current
      ?? root.current?.querySelector('.model-picker-option[aria-pressed="true"]')
      ?? root.current?.querySelector(".model-picker-option");
    initialFocus?.focus();
    function closeOutside(event) {
      if (!root.current?.contains(event.target)) close();
    }
    document.addEventListener("pointerdown", closeOutside);
    document.addEventListener("focusin", closeOutside);
    return () => {
      document.removeEventListener("pointerdown", closeOutside);
      document.removeEventListener("focusin", closeOutside);
    };
  }, [expanded]);

  function handleKey(event) {
    if (!expanded) return;
    if (event.key === "Escape") {
      event.preventDefault();
      close(true);
      return;
    }
    if (event.key === "Enter" && event.target === search.current && !event.isComposing) {
      event.preventDefault();
      root.current.querySelector(".model-picker-option")?.click();
      return;
    }
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    const options = [...root.current.querySelectorAll(".model-picker-option")];
    if (!options.length) return;
    event.preventDefault();
    const index = options.indexOf(event.target);
    if (event.key === "ArrowDown") options[Math.min(index + 1, options.length - 1)].focus();
    else if (index > 0) options[index - 1].focus();
    else if (index === 0) (search.current ?? options[0]).focus();
    else options.at(-1).focus();
  }

  const selection = selected?.name ?? (selectedId ? selectedId + "（不可用）" : `选择${label}`);
  const panelId = `${kind}-picker-panel`;
  return <div class="model-picker" ref={root} onKeyDown={handleKey}>
    <button class="model-picker-trigger" type="button" ref={trigger} disabled={disabled}
      aria-label={`${label}：${selection}`} aria-expanded={expanded} aria-controls={panelId} aria-describedby={describedBy}
      onClick={() => expanded ? close() : setOpen(true)}>
      <span>{selection}</span>
      {selected?.provider && <small>{selected.provider}</small>}
      <Icon name="chevron" />
    </button>
    <div class="model-picker-panel" id={panelId} role="group" aria-label={`${label}列表`} hidden={!expanded}>
      {searchLabel && <input type="search" ref={search} placeholder={searchLabel} aria-label={searchLabel}
        value={query} onInput={event => setQuery(event.currentTarget.value)} />}
      <div class="model-picker-results">
        {!groups.size && <p role="status">{items.length ? `没有匹配的${label}。` : `没有可用${label}。`}</p>}
        {[...groups].map(([provider, entries]) => <div key={provider} role={provider ? "group" : undefined} aria-label={provider || undefined}>
          {provider && <h3>{provider}</h3>}
          {entries.map(model => <button class="model-picker-option" key={model.id} type="button"
            aria-pressed={model.id === selectedId} onClick={() => { onSelect(model.id); close(true); }}>
            <span>{model.name}{model.detail && <small class="picker-option-detail">{model.detail}</small>}</span>
            {model.id === selectedId && <Icon name="check" />}
          </button>)}
        </div>)}
      </div>
      {onAdd && <button class="picker-add" type="button" onClick={() => { close(true); onAdd(); }}>
        <Icon name="plus" />新增工作区
      </button>}
    </div>
  </div>;
}
