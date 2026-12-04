<script>
  import ComposerPicker from "./ComposerPicker.svelte";
  let { models, selectedId, disabled, onSelect } = $props();

</script>

<ComposerPicker items={models} selectedId={selectedId} disabled={disabled} onSelect={onSelect} kind="model" label="模型" searchLabel="搜索模型或提供商" />
