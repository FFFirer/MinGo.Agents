<script>
  import ComposerPicker from "./ComposerPicker.svelte";
  let { models, selectedId, selectedEffort, disabled, onSelect } = $props();

  const items = $derived(models.map(model => {
    const levels = model.reasoningEfforts ?? [];
    const defaultEffort = model.defaultReasoningEffort ?? "";
    const choices = [...new Set([defaultEffort, ...levels])];
    return {
      ...model,
      options: levels.length ? choices.map(id => ({
        id, name: id || "默认", detail: id && id === defaultEffort ? "默认" : undefined
      })) : undefined
    };
  }));
  const selectedModel = $derived(models.find(model => model.id === selectedId));
  const effort = $derived(selectedEffort === "" ? selectedModel?.defaultReasoningEffort ?? "" : selectedEffort ?? "");
  const selectionLabel = $derived(selectedModel && effort ? `${selectedModel.name} · ${effort}` : undefined);
</script>

<ComposerPicker {items} {selectedId} {selectionLabel} selectedValue={effort} {disabled}
  onSelect={(id, level = "") => onSelect(id, level)} kind="model" label="模型与推理强度" searchLabel="搜索模型或提供商" />
