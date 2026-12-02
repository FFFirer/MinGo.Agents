export function AppLayout({ sidebar, children }) {
  return <>
    <aside class="app-sidebar" aria-label="侧边栏">{sidebar}</aside>
    {children}
  </>;
}

export function SidebarHome({ children }) {
  return <a class="brand" href="/" aria-label={children}><span class="mark">M</span> {children}</a>;
}
