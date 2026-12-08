<script>
  import Icon from "./Icon.svelte";
  import { untrack } from "svelte";
  import { autoUpdate, computePosition, flip, offset, shift, size } from "@floating-ui/dom";
  let { items, selectedId, disabled, onSelect, kind, label, searchLabel, describedBy, onAdd,
    selectedValue = "", selectionParts } = $props();
  let open = $state.raw(false);
  function setOpen(value) { open = typeof value === "function" ? value(open) : value; }
  let query = $state.raw("");
  function setQuery(value) { query = typeof value === "function" ? value(query) : value; }
  let root = $state(null);
  let trigger = $state(null);
  let panel = $state(null);
  let search = $state(null);
  const selected = $derived(items.find(item => item.id === selectedId));
  const expanded = $derived(open && !disabled);
  const showDisclosure = $derived(kind !== "model" || !disabled);
  const terms = $derived(query.trim().toLowerCase().split(/\s+/).filter(Boolean));
  const groups = $derived.by(() => {
    const groups = new Map();
    for (const item of items) {
      const group = item.provider ?? "";
      const searchable = `${item.name} ${item.id} ${group} ${item.detail ?? ""}`.toLowerCase();
      if (!terms.every(term => searchable.includes(term))) continue;
      if (!groups.has(group)) groups.set(group, []);
      groups.get(group).push(item);
    }
    return groups;
  });
  function close(restoreFocus = false) {
    setOpen(false);
    setQuery("");
    if (restoreFocus) trigger?.focus();
  }
  function choose(item) {
    if (kind === "model") {
      if (item.id !== selectedId) onSelect(item.id);
    } else {
      onSelect(item.id);
      close(true);
    }
  }
  $effect(() => {
    void disabled;
    return untrack(() => {
    if (disabled) close();
  });
  });
  $effect(() => {
    if (!expanded || !trigger || !panel) return;
    const anchor = trigger;
    const popup = panel;
    const padding = 8;
    return autoUpdate(anchor, popup, async () => {
      const { x, y } = await computePosition(anchor, popup, {
        strategy: "fixed",
        placement: "top-end",
        middleware: [
          offset(6),
          flip({ padding }),
          shift({ padding }),
          size({
            padding,
            apply({ availableWidth, availableHeight, rects }) {
              popup.style.setProperty("--picker-available-width", `${Math.max(0, availableWidth)}px`);
              popup.style.setProperty("--picker-available-height", `${Math.max(0, availableHeight)}px`);
              popup.style.setProperty("--picker-trigger-width", `${rects.reference.width}px`);
            }
          })
        ]
      });
      popup.style.left = `${x}px`;
      popup.style.top = `${y}px`;
    });
  });
  $effect(() => {
    void expanded;
    void search;
    void root;
    return untrack(() => {
    if (!expanded) return;
    const initialFocus = search
      ?? root?.querySelector('.model-picker-option[aria-pressed="true"]')
      ?? root?.querySelector(".model-picker-option");
    initialFocus?.focus({ preventScroll: true });
    function closeOutside(event) {
      if (!root?.contains(event.target)) close();
    }
    document.addEventListener("pointerdown", closeOutside);
    document.addEventListener("focusin", closeOutside);
    return () => {
      document.removeEventListener("pointerdown", closeOutside);
      document.removeEventListener("focusin", closeOutside);
    };
  });
  });
  function handleKey(event) {
    if (!expanded) return;
    if (event.key === "Escape") {
      event.preventDefault();
      close(true);
      return;
    }
    if (event.key === "Enter" && event.target === search && !event.isComposing) {
      event.preventDefault();
      root.querySelector(".model-picker-option")?.click();
      return;
    }
    if (event.target.type === "range" || (event.key !== "ArrowDown" && event.key !== "ArrowUp")) return;
    const options = [...root.querySelectorAll(".model-picker-option")];
    if (!options.length) return;
    event.preventDefault();
    const index = options.indexOf(event.target);
    if (event.key === "ArrowDown") options[Math.min(index + 1, options.length - 1)].focus();
    else if (index > 0) options[index - 1].focus();
    else if (index === 0) (search ?? options[0]).focus();
    else options.at(-1).focus();
  }
  const selection = $derived(selectionParts?.join("，") ?? selected?.name ?? (selectedId ? selectedId + "（不可用）" : `选择${label}`));
  const panelId = $derived(`${kind}-picker-panel`);
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Keyboard events delegate from the interactive descendants.) -->
<div class="model-picker" role="group" aria-label={label} bind:this={root} onkeydown={handleKey}>
    <button class="model-picker-trigger" type="button" bind:this={trigger} disabled={disabled} aria-label={`${label}：${selection}`} aria-expanded={showDisclosure ? expanded : undefined} aria-controls={showDisclosure ? panelId : undefined} aria-describedby={describedBy} onclick={() => expanded ? close() : setOpen(true)}>
      {#if selectionParts}
        <span class="model-picker-selection">
          {#each selectionParts as part}<span>{part}</span>{/each}
        </span>
      {:else}
        <span>{selection}</span>
        {#if selected?.provider}<small>{selected.provider}</small>{/if}
      {/if}
      {#if showDisclosure}<Icon name="chevron" />{/if}
    </button>
    <div class="model-picker-panel" id={panelId} role="group" aria-label={`${label}列表`} bind:this={panel} hidden={!expanded}>
      {#if searchLabel}<input type="search" bind:this={search} placeholder={searchLabel} aria-label={searchLabel} value={query} oninput={event => setQuery(event.currentTarget.value)} />{/if}
      <div class:model-picker-columns={kind === "model"}>
      <div class="model-picker-results" role="group" aria-label={kind === "model" ? "模型" : label}>
        {#if !groups.size}<p role="status">{items.length ? `没有匹配的${label}。` : `没有可用${label}。`}</p>{/if}
        {#each [...groups] as [provider, entries] (provider)}<div role={provider ? "group" : undefined} aria-label={provider || undefined}>
          {#if provider}<h3>{provider}</h3>{/if}
          {#each entries as model (model.id)}
              <button class="model-picker-option" type="button" aria-pressed={model.id === selectedId} onclick={() => choose(model)}>
                <span>{model.name}{#if model.detail}<small class="picker-option-detail">{model.detail}</small>{/if}</span>
                {#if model.id === selectedId}<Icon name="check" />{/if}
              </button>
          {/each}
        </div>{/each}
      </div>
      {#if kind === "model"}
        <div class="model-picker-efforts" role="group" aria-label="推理强度">
          <span>推理强度</span>
          {#if selected?.options?.length}
            {@const options = selected.options}
            {@const activeIndex = options.findIndex(option => option.id === selectedValue)}
            {@const defaultIndex = options.findIndex(option => option.id === (selected.defaultReasoningEffort ?? ""))}
            {@const index = activeIndex >= 0 ? activeIndex : Math.max(0, defaultIndex)}
            {@const option = options[index]}
            {@const valueLabel = option.detail ? `${option.name}（${option.detail}）` : option.name}
            <div class="model-picker-effort-scale">
              {#if options.length > 1}
                <input type="range" min="0" max={options.length - 1} step="1" value={index}
                  aria-label={`${selected.name} 的推理强度`} aria-orientation="vertical" aria-valuetext={valueLabel}
                  oninput={event => onSelect(selected.id, options[event.currentTarget.valueAsNumber].id)} />
              {/if}
              <div class="model-picker-effort-stops">
                {#each options.toReversed() as stop (stop.id)}
                  <button type="button" aria-pressed={stop.id === option.id} onclick={() => onSelect(selected.id, stop.id)}>
                    {stop.name}{#if stop.detail}（{stop.detail}）{/if}
                  </button>
                {/each}
              </div>
            </div>
          {:else}
            <small>{selected ? "不适用" : "请选择模型"}</small>
          {/if}
        </div>
      {/if}
      </div>
      {#if onAdd}<button class="picker-add" type="button" onclick={() => { close(true); onAdd(); }}>
        <Icon name="plus" />新增工作区
      </button>{/if}
    </div>
  </div>
