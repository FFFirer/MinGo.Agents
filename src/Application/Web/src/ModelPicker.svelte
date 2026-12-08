<script>
  import ComposerPicker from "./ComposerPicker.svelte";
  let { models, selectedId, selectedEffort, disabled, onSelect } = $props();

  const items = $derived(models.map(model => {
    const levels = model.reasoningEfforts ?? [];
    const defaultEffort = model.defaultReasoningEffort ?? "";
    const choices = [...new Set(levels.includes(defaultEffort) ? levels : [defaultEffort, ...levels])];
    return {
      ...model,
      options: levels.length ? choices.map(id => ({
        id, name: id || "默认", detail: id && id === defaultEffort ? "默认" : undefined
      })) : undefined
    };
  }));
  const selectedModel = $derived(items.find(model => model.id === selectedId));
  const effort = $derived(selectedEffort || selectedModel?.defaultReasoningEffort || "");
  const effortLabel = $derived(selectedModel?.options?.find(option => option.id === effort)?.name
    ?? (effort || (selectedModel?.options?.length ? "默认" : "不适用")));
  const selectionParts = $derived(selectedModel
    ? [selectedModel.name, effortLabel]
    : undefined);
</script>

<ComposerPicker {items} {selectedId} {selectionParts} selectedValue={effort} {disabled}
  onSelect={(id, level = "") => onSelect(id, level)} kind="model" label="模型与推理强度" searchLabel="搜索模型或提供商" />
