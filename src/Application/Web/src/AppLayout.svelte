<script>
  import FeedbackHost from "./FeedbackHost.svelte";
  let online = $state(navigator.onLine);
  let { Content, Sidebar, page } = $props();
</script>

<aside class="app-sidebar" aria-label="侧边栏"><Sidebar {page} sessionId={page.id}>MinGo Agent</Sidebar></aside>
<div class="app-content">
  {#if !online}<p class="offline-banner" role="alert">当前处于离线状态。连接后可继续访问会话和设置数据。</p>{/if}
  <Content {page} />
</div>
<svelte:window ononline={() => { online = true; }} onoffline={() => { online = false; }} />
<FeedbackHost />
