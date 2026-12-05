<script>
  import Icon from "./Icon.svelte";
  import { providersPath } from "./routes.js";
  let { sessionId } = $props();

</script>

<div class="brand"><span class="mark">M</span><select id="harness-selector" aria-label="切换 Harness" disabled><option>正在加载 Harness…</option></select></div>
    <nav class="primary-nav" aria-label="会话导航">
      <a class="sidebar-link" id="new" href="/" aria-current={!sessionId ? "page" : undefined}><Icon name="plus" />新会话</a>
    </nav>
    <nav aria-label="会话列表" id="sessions"></nav>
    <div class="sidebar-footer">
      <a class="sidebar-link sidebar-settings" href={providersPath} aria-label="模型设置" title="模型设置">
        <Icon name="settings" />
      </a>
    </div>
