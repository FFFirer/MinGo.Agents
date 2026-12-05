<script>
  import DirectoryPicker from "./DirectoryPicker.svelte";

  let { title, onSelect, onCancel, busy = false, confirmLabel, error = "", status = "" } = $props();
  let dialog = $state(null);
  const titleId = $props.id();

  $effect(() => {
    if (!dialog) return;
    const element = dialog;
    element.showModal();
    return () => element.close();
  });
</script>

<dialog bind:this={dialog} class="workspace-dialog directory-picker-dialog" aria-labelledby={titleId} oncancel={event => {
  event.preventDefault();
  if (!busy) onCancel();
}}>
  <h2 id={titleId}>{title}</h2>
  {#if error}<p role="alert">{error}</p>{/if}
  <fieldset disabled={busy}>
    <DirectoryPicker {onSelect} {onCancel} {busy} {confirmLabel} />
  </fieldset>
  {#if status}<p role="status">{status}</p>{/if}
</dialog>
