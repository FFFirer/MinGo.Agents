<script>
  import { onMount, tick } from "svelte";
  import Icon from "./Icon.svelte";
  import { json } from "./api.js";
  import { confirmAction, notifySuccess } from "./notifications.js";

  let { onChange } = $props();
  const path = "/settings/tools/mcp";
  let entries = $state(null);
  let query = $state("");
  let pending = $state(null);
  let error = $state("");
  let errorId = $state(null);
  let editorOpen = $state(false);
  let editing = $state(null);
  let name = $state("");
  let transport = $state("http");
  let httpTarget = $state("");
  let command = $state("");
  let argumentsText = $state("");
  let nameInput = $state(null);
  let addButton = $state(null);
  let editorTrigger;
  const busy = $derived(pending !== null);
  const search = $derived(query.trim().toLowerCase());
  const matches = $derived((entries ?? []).filter(entry =>
    [entry.connection.name, entry.connection.target, ...entry.tools.map(tool => tool.description)]
      .some(value => value?.toLowerCase().includes(search))));
  const toolCount = $derived((entries ?? []).reduce((count, entry) => count + entry.tools.length, 0));

  onMount(() => {
    const controller = new AbortController();
    void update(path, "GET", undefined, "load", null, controller.signal);
    return () => controller.abort();
  });

  async function update(url, method = "GET", body, action = "load", id = null, signal) {
    if (busy) return false;
    pending = { action, id };
    error = "";
    errorId = null;
    try {
      entries = await json(url, method, body, signal);
      if (method !== "GET") onChange?.();
      return true;
    } catch (failure) {
      if (!signal?.aborted) { error = failure.message; errorId = id; }
      return false;
    } finally { pending = null; }
  }

  async function openEditor(connection, trigger) {
    editing = connection;
    editorTrigger = trigger;
    name = connection?.name ?? "";
    transport = connection?.transport ?? "http";
    httpTarget = connection?.transport === "http" ? connection.target : "";
    command = connection?.transport === "stdio" ? connection.target : "";
    argumentsText = connection?.arguments.join("\n") ?? "";
    error = "";
    editorOpen = true;
    await tick();
    nameInput?.focus();
  }

  async function closeEditor() {
    editorOpen = false;
    editing = null;
    error = "";
    await tick();
    (editorTrigger?.isConnected ? editorTrigger : addButton)?.focus();
  }

  async function save(event) {
    event.preventDefault();
    if (await update(editing ? `${path}/${editing.id}` : path, editing ? "PUT" : "POST", {
      name: name.trim(), transport, target: (transport === "http" ? httpTarget : command).trim(),
      arguments: transport === "stdio" && argumentsText !== "" ? argumentsText.replace(/\r/g, "").split("\n") : []
    }, "save", editing?.id ?? null)) {
      query = "";
      notifySuccess(editing ? "服务器配置已更新，工具已重新发现。" : "服务器已添加，工具已发现。");
      await closeEditor();
    }
  }

  async function refresh(connection) {
    if (await update(`${path}/${connection.id}/refresh`, "POST", {}, "refresh", connection.id))
      notifySuccess(`已重新发现 ${connection.name} 的工具。`);
  }

  async function remove(connection) {
    if (!await confirmAction(`移除 ${connection.name}？`, "移除后，其工具将不再可用。此操作不会删除本地程序或远程服务。", "移除服务器")) return;
    if (await update(`${path}/${connection.id}`, "DELETE", undefined, "remove", connection.id)) {
      notifySuccess("服务器已移除。");
      await tick();
      addButton?.focus();
    }
  }

  function toolLabel(tool, connection) {
    const prefix = `[${connection.name}] `;
    const description = tool.description ?? "";
    return description.startsWith(prefix) ? description.slice(prefix.length) : description || tool.name;
  }
</script>

<section class="mcp-settings" aria-labelledby="mcp-heading">
  <header class="mcp-heading">
    <div><h2 id="mcp-heading">MCP 服务器</h2><p>连接本地程序或远程服务，为通用会话扩展工具。</p></div>
    <button bind:this={addButton} class="primary" type="button" disabled={busy || editorOpen || entries === null}
      onclick={event => openEditor(null, event.currentTarget)}><Icon name="plus" />添加服务器</button>
  </header>
  {#if editorOpen}
    <form class="mcp-editor" onsubmit={save} aria-labelledby="mcp-editor-heading" aria-busy={pending?.action === "save"}>
      <div class="editor-heading"><h3 id="mcp-editor-heading">{editing ? "编辑服务器" : "添加服务器"}</h3>
        <button type="button" disabled={busy} aria-label="关闭服务器表单" onclick={closeEditor}><Icon name="close" /></button></div>
      <fieldset disabled={busy}>
        <label>名称<input bind:this={nameInput} bind:value={name} required placeholder="例如：文档检索" /></label>
        <label>连接方式<select bind:value={transport}><option value="http">远程服务 · HTTP</option><option value="stdio">本地程序 · stdio</option></select></label>
        {#if transport === "http"}
          <label class="wide">服务地址<input bind:value={httpTarget} type="url" required placeholder="https://example.com/mcp" aria-describedby="mcp-target-help" /></label>
          <p class="field-help wide" id="mcp-target-help">填写完整 MCP 地址，支持 HTTPS 或本机回环 HTTP。</p>
        {:else}
          <label class="wide">可执行程序<input bind:value={command} required placeholder="例如：node.exe" aria-describedby="mcp-command-help" /></label>
          <p class="field-help wide" id="mcp-command-help">填写可执行程序名称或路径，参数单独填写。</p>
          <label class="wide">命令参数（可选，每行一个）<textarea bind:value={argumentsText} rows="4" placeholder={"C:\\tools\\mcp-server.js\n--read-only"}></textarea></label>
        {/if}
      </fieldset>
      <p class="editor-note">{transport === "stdio" ? "连接时将在本机启动此程序。" : "连接后会发现此服务公开的工具。"}工具调用均需审批。</p>
      {#if error}<p class="mcp-error" role="alert">{error} {editing ? "原配置已保留，可修改后重试。" : "请检查配置后重试。"}</p>{/if}
      <div class="editor-actions"><button type="button" disabled={busy} onclick={closeEditor}>取消</button>
        <button class="primary" type="submit" disabled={busy}>{pending?.action === "save" ? "正在连接并发现工具…" : editing ? "连接并保存" : "连接并添加"}</button></div>
    </form>
  {/if}
  {#if entries === null}
    <div class="mcp-empty">
      {#if error && !editorOpen}<p class="mcp-error" role="alert">加载服务器失败。{error}</p><button type="button" disabled={busy} onclick={() => update(path)}>重新加载</button>
      {:else}<p role="status">正在加载服务器…</p>{/if}
    </div>
  {:else if entries.length === 0}
    <div class="mcp-empty"><strong>添加第一个 MCP 服务器</strong><p>使用远程 MCP 地址，或连接已安装的本地 MCP 程序。</p></div>
  {:else}
    <div class="mcp-toolbar">
      <label class="mcp-search">搜索服务器<input type="search" bind:value={query} placeholder="按名称、地址或工具筛选" /></label>
      <span class="mcp-count">{entries.length} 台服务器 · {toolCount} 个工具</span>
    </div>
    <ul class="mcp-list" aria-label="MCP 服务器列表">
      {#each matches as entry (entry.connection.id)}
        {@const connection = entry.connection}
        {@const refreshing = pending?.action === "refresh" && pending.id === connection.id}
        <li class="mcp-server" aria-busy={busy && pending?.id === connection.id}>
          <div class="server-row">
            <div class="server-info">
              <div class="server-title"><h3>{connection.name}</h3><span class="transport">{connection.transport === "stdio" ? "stdio" : "HTTP"}</span></div>
              <code class="server-target">{connection.target}</code>
              <div class="server-meta"><span class:failed={!!entry.error} class="discovery-status">{entry.error ? "发现失败" : "已发现"}</span><span>{entry.tools.length} 个工具</span></div>
            </div>
            <div class="server-actions">
              <button type="button" disabled={busy || editorOpen} onclick={() => refresh(connection)} aria-label={`重新发现 ${connection.name} 的工具`}><span class:spinning={refreshing}><Icon name="refresh" /></span>{refreshing ? "发现中…" : "重新发现"}</button>
              <button type="button" disabled={busy || editorOpen} onclick={event => openEditor(connection, event.currentTarget)} aria-label={`编辑 ${connection.name}`}>编辑</button>
              <button class="danger" type="button" disabled={busy || editorOpen} onclick={() => remove(connection)} aria-label={`移除 ${connection.name}`}>移除</button>
            </div>
          </div>
          {#if entry.error}<p class="mcp-error">{entry.error}</p>{/if}
          {#if error && errorId === connection.id && !editorOpen}<p class="mcp-error" role="alert">{error}</p>{/if}
          {#if entry.tools.length}
            <details class="server-tools"><summary>查看工具（{entry.tools.length}）</summary><ul>
              {#each entry.tools as tool (tool.name)}
                <li><p class="tool-description">{toolLabel(tool, connection)}</p><details class="tool-schema"><summary>参数定义与工具标识</summary><code>{tool.name}</code><pre>{JSON.stringify(tool.parameters, null, 2)}</pre></details></li>
              {/each}
            </ul></details>
          {:else if !entry.error}<p class="field-help">服务器未公开工具，可稍后重新发现。</p>{/if}
        </li>
      {/each}
    </ul>
    {#if matches.length === 0}<div class="mcp-empty" role="status"><p>没有匹配的服务器。</p><button type="button" onclick={() => query = ""}>清除搜索</button></div>{/if}
  {/if}
  <p class="mcp-footnote">工具按需连接；发现状态不代表实时在线。工具调用需审批。</p>
</section>

<style>
  .mcp-settings { margin-block: 2rem; max-width: 70rem; }
  .mcp-heading, .editor-heading, .server-row, .server-title, .server-actions, .mcp-toolbar, .server-meta, .editor-actions { display: flex; align-items: center; gap: .65rem; }
  .mcp-heading, .editor-heading, .mcp-toolbar { justify-content: space-between; }
  .mcp-heading { align-items: flex-start; margin-bottom: 1rem; }
  h2 { font-size: 1.15rem; margin: 0; }
  h3 { font-size: 1rem; margin: 0; overflow-wrap: anywhere; }
  .mcp-heading p, .mcp-footnote, .field-help, .editor-note, .mcp-count, .server-meta { color: #49665e; font-size: .875rem; }
  .mcp-heading p { margin: .4rem 0 0; }
  .primary { background: #205f4e; color: white; flex-shrink: 0; }
  .primary:hover:enabled { background: #194c3e; }
  .mcp-toolbar { margin-bottom: .75rem; flex-wrap: wrap; }
  .mcp-search { display: grid; gap: .35rem; flex: 1 1 15rem; max-width: 27rem; font-size: .875rem; }
  input, textarea { width: 100%; min-width: 0; padding: .6rem .7rem; border: 1px solid #d1ded6; border-radius: .45rem; font: inherit; background: white; }
  input:focus-visible, textarea:focus-visible, select:focus-visible, summary:focus-visible { outline: 2px solid #205f4e; outline-offset: 2px; }
  .mcp-list { list-style: none; margin: 0; padding: 0; border: 1px solid #dce7e0; border-radius: .75rem; background: white; overflow: hidden; }
  .mcp-server { padding: 1rem; }
  .mcp-server + .mcp-server { border-top: 1px solid #dce7e0; }
  .server-info { min-width: 0; flex: 1; }
  .server-title { flex-wrap: wrap; gap: .5rem; }
  .transport { padding: .15rem .4rem; border-radius: .3rem; background: #eef4f0; color: #49665e; font-size: .75rem; }
  .server-target { display: block; margin-top: .4rem; color: #49665e; font-size: .8rem; overflow-wrap: anywhere; }
  .server-meta { margin-top: .55rem; gap: .85rem; }
  .discovery-status { color: #205f4e; }
  .discovery-status::before { content: ""; display: inline-block; width: .4rem; height: .4rem; border-radius: 50%; background: currentColor; margin-inline-end: .4rem; vertical-align: middle; }
  .failed, .mcp-error { color: #9e2921; }
  .mcp-error { font-size: .875rem; overflow-wrap: anywhere; }
  .server-actions { flex-shrink: 0; gap: .15rem; flex-wrap: wrap; }
  .server-actions button { font-size: .875rem; }
  .server-actions button:first-child { display: inline-flex; align-items: center; }
  .server-actions button span { display: inline-flex; }
  .server-tools { margin-top: .85rem; font-size: .875rem; }
  summary { cursor: pointer; border-radius: .25rem; padding-block: .25rem; }
  .server-tools > ul { list-style: none; padding: 0; margin: .5rem 0 0; }
  .server-tools > ul > li { padding: .75rem; background: #f3f7f4; border-radius: .4rem; margin-top: .4rem; }
  .tool-description { margin: 0 0 .35rem; overflow-wrap: anywhere; white-space: pre-wrap; }
  .tool-schema { color: #49665e; font-size: .8rem; }
  .tool-schema code { display: block; margin-top: .5rem; overflow-wrap: anywhere; }
  pre { max-height: 20rem; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; }
  .mcp-editor { padding: 1rem; margin-bottom: 1rem; }
  .editor-heading { margin-bottom: 1rem; }
  fieldset { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: .85rem; border: 0; padding: 0; margin: 0; min-width: 0; }
  fieldset label { display: grid; gap: .4rem; }
  .wide { grid-column: 1 / -1; }
  .field-help { margin: -.4rem 0 0; }
  .mcp-server > .field-help { margin-top: .75rem; }
  .editor-note { margin-block: 1rem; }
  .editor-actions { justify-content: flex-end; flex-wrap: wrap; }
  .mcp-empty { padding: 1.75rem 1rem; text-align: center; border: 1px dashed #d1ded6; border-radius: .75rem; color: #49665e; font-size: .9rem; }
  .mcp-empty p { margin: .5rem 0; }
  .mcp-footnote { margin-bottom: 0; }
  @media (prefers-reduced-motion: no-preference) { .spinning { animation: mcp-spin 1s linear infinite; } }
  @keyframes mcp-spin { to { transform: rotate(360deg); } }
  @media (max-width: 650px) {
    .mcp-heading, .server-row { flex-direction: column; align-items: stretch; }
    .mcp-heading > button { align-self: flex-start; }
    .server-actions { margin-top: .25rem; }
    fieldset { grid-template-columns: minmax(0, 1fr); }
  }
</style>
