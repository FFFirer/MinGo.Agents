import { createSignal } from "solid-js";
export function applyAppearance() {
  const preference = localStorage.getItem("mingo.appearance") ?? "system";
  document.documentElement.dataset.theme = preference === "dark" || preference === "system" && matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
}
export default function AppearancePage() {
  const [theme, setTheme] = createSignal(localStorage.getItem("mingo.appearance") ?? "system");
  return <section aria-label="外观设置"><h2>外观</h2>
    <label>主题 <select value={theme()} onChange={e => { const value = e.currentTarget.value; localStorage.setItem("mingo.appearance", value); setTheme(value); applyAppearance(); }}>
      <option value="system">跟随系统</option><option value="light">浅色</option><option value="dark">深色</option>
    </select></label><p>主题保存在当前浏览器，跟随系统时会自动响应系统主题变化。</p>
  </section>;
}
