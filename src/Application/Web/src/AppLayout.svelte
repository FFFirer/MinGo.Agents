<script>
  import FeedbackHost from "./FeedbackHost.svelte";
  import Icon from "./Icon.svelte";
  import { onMount } from "svelte";
  let online = $state(navigator.onLine);
  let { Content, Sidebar, page } = $props();
  let narrow = $state(false);
  let drawer = $state();
  let drawerOpen = $state(false);

  onMount(() => {
    const viewport = matchMedia("(max-width: 760px)");
    function syncLayout() {
      narrow = viewport.matches;
      drawer.close();
      drawerOpen = false;
      if (!narrow) drawer.show();
    }
    syncLayout();
    viewport.addEventListener("change", syncLayout);
    return () => viewport.removeEventListener("change", syncLayout);
  });

  function openDrawer() {
    drawer.showModal();
    drawerOpen = true;
  }

  function handleDrawerClick(event) {
    if (!narrow || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    if (event.target === drawer || event.target.closest("a[href], #new-harnesses button")) drawer.close();
  }
</script>

<dialog id="app-navigation" class="app-navigation" aria-label="侧边栏" bind:this={drawer}
  onclick={handleDrawerClick} onclose={() => { drawerOpen = drawer.matches(":modal"); }}
  oncancel={(event) => { if (!narrow) event.preventDefault(); }}>
  <aside class="app-sidebar">
    <button class="drawer-close navigation-button" type="button" aria-label="关闭侧边栏" onclick={() => drawer.close()}><Icon name="close" /></button>
    <Sidebar {page} sessionId={page.id}>MinGo Agent</Sidebar>
  </aside>
</dialog>
<div class:chat-content={page.kind === "chat"} class="app-content">
  <header class="mobile-navigation">
    <button class="navigation-button" type="button" aria-label="打开侧边栏" aria-haspopup="dialog"
      aria-controls="app-navigation" aria-expanded={drawerOpen} onclick={openDrawer}><Icon name="menu" /></button>
    <span>MinGo Agent</span>
  </header>
  {#if !online}<p class="offline-banner" role="alert">当前处于离线状态。连接后可继续访问会话和设置数据。</p>{/if}
  <Content {page} />
</div>
<svelte:window ononline={() => { online = true; }} onoffline={() => { online = false; }} />
<FeedbackHost />
