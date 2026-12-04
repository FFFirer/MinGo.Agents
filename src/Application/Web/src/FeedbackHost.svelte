<script>
  import { confirmation } from "./notifications.js";
  import Toaster from "./ui/sonner.svelte";
</script>

<Toaster />
{#if $confirmation}
  {#await import("./ui/alert-dialog.svelte") then { default: AlertDialog }}
    <AlertDialog />
  {/await}
{/if}
