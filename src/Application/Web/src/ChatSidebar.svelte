<script>
  import Icon from "./Icon.svelte";
  import SidebarHome from "./SidebarHome.svelte";
  import { providersPath } from "./routes.js";
  let { sessionId } = $props();

</script>

<SidebarHome>MinGo Agent</SidebarHome>
    <nav class="primary-nav" aria-label="会话导航">
      <a class="sidebar-link" id="new" href="/" aria-current={!sessionId ? "page" : undefined}><Icon name="plus" />新会话</a>
    </nav>
    <nav aria-label="会话列表" id="sessions"></nav>
    <div class="sidebar-footer">
      <a class="sidebar-link sidebar-settings" href={providersPath} aria-label="模型设置" title="模型设置">
        <Icon name="settings" />
      </a>
    </div>
