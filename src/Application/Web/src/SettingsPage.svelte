<script>
  import Icon from "./Icon.svelte";
  import { newProviderPath, providersPath } from "./routes.js";
  let { page, navigationToggle } = $props();
  const listing = $derived(page.kind === "provider-list");
  const title = $derived(listing ? "模型提供商" : page.kind === "provider-new" ? "新增提供商" : "编辑提供商");
</script>

<main id="settings">
      <div class="settings-heading">
        <div class="page-title">{@render navigationToggle?.()}<h1>{title}</h1></div>
        {#if listing}<a class="button-link" href={newProviderPath}><Icon name="plus" />添加提供商</a>{:else}<a class="button-link" data-providers-back href={providersPath}><Icon name="back" />返回列表</a>{/if}
      </div>
      <div id="settings-status" class="feedback"><span role="status"></span><span role="alert"></span></div>
      {#if listing}<section id="provider-list" aria-label="提供商列表"></section>{:else}<section class="provider-detail" aria-label="提供商详情"><form id="settings-form" hidden></form></section>{/if}
    </main>
