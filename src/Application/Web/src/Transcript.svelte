<script>
  import AgentMessage from "./AgentMessage.svelte";
  let { messages } = $props();
</script>

{#each messages as message (message.key)}
  <AgentMessage tools={[]} {...message} />
{/each}
