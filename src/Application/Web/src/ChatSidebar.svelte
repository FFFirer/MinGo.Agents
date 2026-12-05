<script>
  import Icon from "./Icon.svelte";
  import { providersPath } from "./routes.js";
</script>

<div class="brand"><span class="mark">M</span>MinGo Agent</div>
    <nav class="primary-nav" aria-label="会话导航">
      <button class="sidebar-link" id="new" type="button" popovertarget="new-harnesses" disabled><Icon name="plus" />新会话</button>
      <div id="new-harnesses" popover aria-label="选择 Harness" role="group"></div>
    </nav>
    <nav aria-label="会话列表" id="sessions"></nav>
    <div class="sidebar-footer">
      <a class="sidebar-link sidebar-settings" href={providersPath} aria-label="模型设置" title="模型设置">
        <Icon name="settings" />
      </a>
    </div>
