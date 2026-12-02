import { useEffect, useState } from "preact/hooks";
import { json } from "./api.js";

export function ToolsPage() {
  const [tools, setTools] = useState(null);
  const [error, setError] = useState("");
  const [attempt, setAttempt] = useState(0);
  const [query, setQuery] = useState("");
  const [selectedName, setSelectedName] = useState(null);

  useEffect(() => {
    const controller = new AbortController();
    json("/settings/tools", "GET", undefined, controller.signal)
      .then(setTools)
      .catch(error => {
        if (!controller.signal.aborted) setError(error.message);
      });
    return () => controller.abort();
  }, [attempt]);

  const search = query.trim().toLowerCase();
  const matches = (tools ?? []).filter(tool =>
    [tool.name, tool.description].some(value => value?.toLowerCase().includes(search)));
  const selected = matches.find(tool => tool.name === selectedName) ?? matches[0];

  return <main id="settings">
    <div class="settings-heading"><h1>工具清单</h1></div>
    <p>模型能否调用这些工具，取决于提供商的工具调用设置和模型协议支持。</p>
    <div class="tool-browser">
      <section class="tool-list-panel" aria-label="已注册工具" aria-busy={!tools && !error}>
        <label class="tool-search">
          搜索工具
          <input type="search" value={query} onInput={event => setQuery(event.currentTarget.value)}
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
              onClick={() => setSelectedName(tool.name)}><code>{tool.name}</code></button>
          </li>)}
        </ul>}
      </section>
      {selected && <section class="tool-details" aria-labelledby="tool-detail-title">
        <h2 id="tool-detail-title"><code>{selected.name}</code></h2>
        {selected.description && <p>{selected.description}</p>}
        <h3>参数定义</h3>
        <pre>{JSON.stringify(selected.parameters, null, 2)}</pre>
      </section>}
    </div>
  </main>;
}
