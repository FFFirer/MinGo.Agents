<script>
  import McpSettings from "./McpSettings.svelte";
  import { json } from "./api.js";
  import { workspacesPath } from "./routes.js";
  import { untrack } from "svelte";
  let tools = $state.raw(null);
  function setTools(value) { tools = typeof value === "function" ? value(tools) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  let attempt = $state.raw(0);
  function setAttempt(value) { attempt = typeof value === "function" ? value(attempt) : value; }
  let query = $state.raw("");
  function setQuery(value) { query = typeof value === "function" ? value(query) : value; }
  let selectedName = $state.raw(null);
  function setSelectedName(value) { selectedName = typeof value === "function" ? value(selectedName) : value; }
  let config = $state.raw(null);
  function setConfig(value) { config = typeof value === "function" ? value(config) : value; }
  let saving = $state.raw(false);
  function setSaving(value) { saving = typeof value === "function" ? value(saving) : value; }
  let notice = $state.raw(null);
  function setNotice(value) { notice = typeof value === "function" ? value(notice) : value; }
  $effect(() => {
    void attempt;
    return untrack(() => {
    const controller = new AbortController();
    Promise.all(["/settings/tools", "/settings/tools/configuration"]
      .map(path => json(path, "GET", undefined, controller.signal)))
      .then(([items, options]) => { setTools(items); setConfig(options); })
      .catch(error => {
        if (!controller.signal.aborted) setError(error.message);
      });
    return () => controller.abort();
  });
  });
  const search = $derived(query.trim().toLowerCase());
  const matches = $derived((tools ?? []).filter(tool =>
    [tool.name, tool.description].some(value => value?.toLowerCase().includes(search))));
  const selected = $derived(matches.find(tool => tool.name === selectedName) ?? matches[0]);
  const research = $derived(selected?.name === "web_search" || selected?.name === "web_fetch");
  const coding = $derived(selected?.name.startsWith("workspace_"));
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
  let { navigationToggle } = $props();
</script>

<main id="settings">
    <div class="settings-heading"><div class="page-title">{@render navigationToggle?.()}<h1>工具清单</h1></div></div>
    <p>模型能否调用这些工具，取决于提供商的工具调用设置和模型协议支持。</p>
    <div class="tool-browser">
      <section class="tool-list-panel" aria-label="工具列表" aria-busy={!tools && !error}>
        <label class="tool-search">
          搜索工具
          <input type="search" disabled={saving} value={query} oninput={event => setQuery(event.currentTarget.value)} placeholder="按名称或描述筛选" />
        </label>
        <div class="tool-list-status" role="status">
          {#if !tools && !error}{"正在加载工具…"}{/if}
          {#if tools?.length === 0}{"当前没有已注册的工具。"}{/if}
          {#if tools?.length > 0}{(matches.length ? `${matches.length} 个工具` : "没有匹配的工具。")}{/if}
        </div>
        {#if error}
          <p role="alert">加载工具失败。{error}</p>
          <button type="button" onclick={() => { setError(""); setAttempt(attempt + 1); }}>重试</button>
        {/if}
        {#if matches.length > 0}<ul class="tool-list">
          {#each matches as tool (tool.name)}<li>
            <button type="button" aria-current={selected?.name === tool.name ? "true" : undefined} disabled={saving} onclick={() => { setSelectedName(tool.name); setNotice(null); }}>
              <code>{tool.name}</code> <small>{tool.featureDisabled ? "Workspace 已关闭" : tool.configured ? "可用" : "未配置"}</small>
            </button>
          </li>{/each}
        </ul>{/if}
      </section>
      {#if selected}<section class="tool-details" aria-labelledby="tool-detail-title">
        <h2 id="tool-detail-title"><code>{selected.name}</code></h2>
        {#if selected.description}<p>{selected.description}</p>{/if}
        {#if selected.parameters}<h3>参数定义</h3>
          <pre>{JSON.stringify(selected.parameters, null, 2)}</pre>{/if}
        {#if coding}<a href={workspacesPath}>管理 Workspace 和工具权限</a>{/if}
        {#if config && research}<form onsubmit={save}>
          <h3>Research 设置</h3>
          <fieldset disabled={saving} class="tool-config">
              <label>Brave API 密钥
                <input name="braveApiKey" type="password" autoComplete="new-password" placeholder={config.hasBraveKey ? "已设置，留空保留" : "输入密钥"} />
              </label>
              <label><input name="clearBraveKey" type="checkbox" /> 清除已保存的密钥</label>
              <label>允许读取的 HTTPS 主机（每行一个）
                <textarea name="allowedHosts" defaultValue={config.allowedHosts.join("\n")}></textarea>
              </label>
            <button type="submit">{saving ? "保存中…" : "保存配置"}</button>
          </fieldset>
        </form>{/if}
        {#if notice}<p role={notice.error ? "alert" : "status"}>{notice.text}</p>{/if}
      </section>{/if}
    </div>
      <McpSettings onChange={() => setAttempt(attempt + 1)} />
</main>
