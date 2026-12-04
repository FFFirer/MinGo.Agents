<script>
  import { providerEditPath } from "./routes.js";
  let { providers, typeNames } = $props();

</script>

{#if !providers.length}<p>还没有提供商。添加后可配置连接与可用模型。</p>{:else}<ul class="provider-list">
    {#each providers as provider (provider.id)}<li>
      <div><strong>{provider.name || provider.id}</strong><small>{typeNames[provider.kind]?.name ?? provider.kind} · {provider.models.filter(model => model.enabled !== false && !model.unavailable).length} / {provider.models.length} 个模型已启用</small></div>
      <a class="button-link" href={providerEditPath(provider.id)} aria-label={`编辑 ${provider.id}`}>编辑</a>
    </li>{/each}
  </ul>{/if}
