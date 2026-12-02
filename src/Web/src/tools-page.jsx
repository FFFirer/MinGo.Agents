import { useEffect, useState } from "preact/hooks";
import { json } from "./api.js";
import { workspacesPath } from "./routes.js";

export function ToolsPage() {
  const [tools, setTools] = useState(null);
  const [error, setError] = useState("");
  const [attempt, setAttempt] = useState(0);
  const [query, setQuery] = useState("");
  const [selectedName, setSelectedName] = useState(null);
  const [config, setConfig] = useState(null);
  const [saving, setSaving] = useState(false);
  const [notice, setNotice] = useState(null);

  useEffect(() => {
    const controller = new AbortController();
    Promise.all(["/settings/tools", "/settings/tools/configuration"]
      .map(path => json(path, "GET", undefined, controller.signal)))
      .then(([items, options]) => { setTools(items); setConfig(options); })
      .catch(error => {
        if (!controller.signal.aborted) setError(error.message);
      });
    return () => controller.abort();
  }, [attempt]);

  const search = query.trim().toLowerCase();
  const matches = (tools ?? []).filter(tool =>
    [tool.name, tool.description].some(value => value?.toLowerCase().includes(search)));
  const selected = matches.find(tool => tool.name === selectedName) ?? matches[0];
  const research = selected?.name === "web_search" || selected?.name === "web_fetch";
  const coding = selected?.name.startsWith("workspace_");

  async function save(event) {
    event.preventDefault();
    const form = event.currentTarget;
    const data = new FormData(form);
    const lines = name => String(data.get(name) ?? "").split(/\r?\n/);
    const options = {
      ...config, braveApiKey: data.get("braveApiKey"), clearBraveKey: data.has("clearBraveKey"),
      allowedHosts: lines("allowedHosts").map(host => host.trim()).filter(Boolean)
    };
    setSaving(true);
    setNotice(null);
    try {
      const next = await json("/settings/tools/configuration", "PUT", options);
      if (research) {
        form.elements.braveApiKey.value = "";
        form.elements.clearBraveKey.checked = false;
      }
      setConfig(next);
      setAttempt(value => value + 1);
      setNotice({ text: "工具配置已保存。" });
    } catch (error) {
      setNotice({ text: error.message, error: true });
    } finally {
      setSaving(false);
    }
  }

  return <main id="settings">
    <div class="settings-heading"><h1>工具清单</h1></div>
    <p>模型能否调用这些工具，取决于提供商的工具调用设置和模型协议支持。</p>
    <div class="tool-browser">
      <section class="tool-list-panel" aria-label="工具列表" aria-busy={!tools && !error}>
        <label class="tool-search">
          搜索工具
          <input type="search" disabled={saving} value={query} onInput={event => setQuery(event.currentTarget.value)}
            placeholder="按名称或描述筛选" />
        </label>
        <div class="tool-list-status" role="status">
          {!tools && !error && "正在加载工具…"}
          {tools?.length === 0 && "当前没有已注册的工具。"}
          {tools?.length > 0 && (matches.length ? `${matches.length} 个工具` : "没有匹配的工具。")}
        </div>
        {error && <>
          <p role="alert">加载工具失败。{error}</p>
          <button type="button" onClick={() => { setError(""); setAttempt(attempt + 1); }}>重试</button>
        </>}
        {matches.length > 0 && <ul class="tool-list">
          {matches.map(tool => <li key={tool.name}>
            <button type="button" aria-current={selected?.name === tool.name ? "true" : undefined}
              disabled={saving} onClick={() => { setSelectedName(tool.name); setNotice(null); }}>
              <code>{tool.name}</code> <small>{tool.featureDisabled ? "Workspace 已关闭" : tool.configured ? "可用" : "未配置"}</small>
            </button>
          </li>)}
        </ul>}
      </section>
      {selected && <section class="tool-details" aria-labelledby="tool-detail-title">
        <h2 id="tool-detail-title"><code>{selected.name}</code></h2>
        {selected.description && <p>{selected.description}</p>}
        {selected.parameters && <><h3>参数定义</h3>
          <pre>{JSON.stringify(selected.parameters, null, 2)}</pre></>}
        {coding && <a href={workspacesPath}>管理 Workspace 和工具权限</a>}
        {config && research && <form onSubmit={save}>
          <h3>Research 设置</h3>
          <fieldset disabled={saving} class="tool-config">
              <label>Brave API 密钥
                <input name="braveApiKey" type="password" autoComplete="new-password"
                  placeholder={config.hasBraveKey ? "已设置，留空保留" : "输入密钥"} />
              </label>
              <label><input name="clearBraveKey" type="checkbox" /> 清除已保存的密钥</label>
              <label>允许读取的 HTTPS 主机（每行一个）
                <textarea name="allowedHosts" defaultValue={config.allowedHosts.join("\n")} />
              </label>
            <button type="submit">{saving ? "保存中…" : "保存配置"}</button>
          </fieldset>
        </form>}
        {notice && <p role={notice.error ? "alert" : "status"}>{notice.text}</p>}
      </section>}
    </div>
  </main>;
}
