import { Icon } from "./icon.jsx";
import { SidebarHome } from "./layout.jsx";
import { harnessesPath, newProviderPath, providerEditPath, providersPath, toolsPath, usagePath, workspacesPath } from "./routes.js";

export function SettingsSidebar({ page }) {
  return <>
    <SidebarHome>返回会话</SidebarHome>
    <nav class="primary-nav" aria-label="设置项">
      <a class="sidebar-link" href={providersPath} aria-current={page.kind === "provider-list" ? "page" : page.kind.startsWith("provider-") ? "location" : undefined}>模型提供商</a>
      <a class="sidebar-link" href={toolsPath} aria-current={page.kind === "tools" ? "page" : undefined}>工具清单</a>
      <a class="sidebar-link" href={workspacesPath} aria-current={page.kind === "workspaces" ? "page" : undefined}>工作区</a>
      <a class="sidebar-link" href={harnessesPath} aria-current={page.kind === "harnesses" ? "page" : undefined}>Harness 清单</a>
      <a class="sidebar-link" href={usagePath} aria-current={page.kind === "usage" ? "page" : undefined}>用量分析</a>
    </nav>
  </>;
}

export function SettingsPage({ page }) {
  const listing = page.kind === "provider-list";
  const title = listing ? "模型提供商" : page.kind === "provider-new" ? "新增提供商" : "编辑提供商";
  return <main id="settings">
      <div class="settings-heading">
        <h1>{title}</h1>
        {listing ? <a class="button-link" href={newProviderPath}><Icon name="plus" />添加提供商</a>
          : <a class="button-link" data-providers-back href={providersPath}><Icon name="back" />返回列表</a>}
      </div>
      <div id="settings-status" class="feedback"><span role="status" /><span role="alert" /></div>
      {listing ? <section id="provider-list" aria-label="提供商列表" />
        : <section class="provider-detail" aria-label="提供商详情"><form id="settings-form" hidden /></section>}
    </main>;
}

export function ProviderList({ providers, typeNames }) {
  if (!providers.length) return <p>还没有提供商。添加后可配置连接与可用模型。</p>;
  return <ul class="provider-list">
    {providers.map(provider => <li key={provider.id}>
      <div><strong>{provider.id}</strong><small>{typeNames[provider.kind]?.name ?? provider.kind} · {provider.models.filter(model => model.enabled !== false).length} / {provider.models.length} 个模型已启用</small></div>
      <a class="button-link" href={providerEditPath(provider.id)} aria-label={`编辑 ${provider.id}`}>编辑</a>
    </li>)}
  </ul>;
}
