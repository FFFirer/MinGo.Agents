import { Icon } from "./icon.jsx";
import { useEffect, useRef, useState } from "preact/hooks";

export function ModelPicker({ models, selectedId, disabled, onSelect }) {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const root = useRef(null);
  const trigger = useRef(null);
  const search = useRef(null);
  const selected = models.find(model => model.id === selectedId);
  const expanded = open && !disabled;
  const terms = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const groups = new Map();
  for (const model of models) {
    const searchable = `${model.name} ${model.id} ${model.provider}`.toLowerCase();
    if (!terms.every(term => searchable.includes(term))) continue;
    if (!groups.has(model.provider)) groups.set(model.provider, []);
    groups.get(model.provider).push(model);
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
    search.current?.focus();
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
    else if (index === 0) search.current?.focus();
    else options.at(-1).focus();
  }

  const label = selected?.name ?? (selectedId ? selectedId + "（不可用）" : "选择模型");
  return <div class="model-picker" ref={root} onKeyDown={handleKey}>
    <button class="model-picker-trigger" type="button" ref={trigger} disabled={disabled}
      aria-label={`模型：${label}`} aria-expanded={expanded} aria-controls="model-picker-panel"
      onClick={() => expanded ? close() : setOpen(true)}>
      <span>{label}</span>
      {selected && <small>{selected.provider}</small>}
      <Icon name="chevron" />
    </button>
    <div class="model-picker-panel" id="model-picker-panel" role="group" aria-label="模型列表" hidden={!expanded}>
      <input type="search" ref={search} placeholder="搜索模型或提供商" aria-label="搜索模型或提供商"
        value={query} onInput={event => setQuery(event.currentTarget.value)} />
      <div class="model-picker-results">
        {!groups.size && <p role="status">{models.length ? "没有匹配的模型。" : "没有可用模型。"}</p>}
        {[...groups].map(([provider, entries]) => <section key={provider} aria-label={provider}>
          <h3>{provider}</h3>
          {entries.map(model => <button class="model-picker-option" key={model.id} type="button"
            aria-pressed={model.id === selectedId} onClick={() => { onSelect(model.id); close(true); }}>
            <span>{model.name}</span>
            {model.id === selectedId && <Icon name="check" />}
          </button>)}
        </section>)}
      </div>
    </div>
  </div>;
}
