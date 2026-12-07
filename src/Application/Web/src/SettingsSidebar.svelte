<script>
  import SidebarHome from "./SidebarHome.svelte";
  import { harnessesPath, newProviderPath, providerEditPath, providersPath, toolsPath, usagePath, workflowsPath, workspacesPath } from "./routes.js";
  let { page } = $props();

</script>

<SidebarHome href={sessionStorage.getItem("mingo.chatPath") ?? "/"}>返回会话</SidebarHome>
    <nav class="primary-nav" aria-label="设置项">
      <a class="sidebar-link" href={providersPath} aria-current={page.kind === "provider-list" ? "page" : page.kind.startsWith("provider-") ? "location" : undefined}>模型提供商</a>
      <a class="sidebar-link" href={toolsPath} aria-current={page.kind === "tools" ? "page" : undefined}>工具清单</a>
      <a class="sidebar-link" href={workspacesPath} aria-current={page.kind === "workspaces" ? "page" : undefined}>工作区</a>
      <a class="sidebar-link" href={harnessesPath} aria-current={page.kind === "harnesses" ? "page" : undefined}>Harness 清单</a>
      <a class="sidebar-link" href={workflowsPath} aria-current={page.kind === "workflows" ? "page" : undefined}>工作流</a>
      <a class="sidebar-link" href={usagePath} aria-current={page.kind === "usage" ? "page" : undefined}>用量分析</a>
    </nav>
