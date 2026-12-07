<script>
  import { onMount } from "svelte";
  import { json } from "./api.js";

  let { onChange } = $props();
  const path = "/settings/tools/mcp";
  let entries = $state(null);
  let transport = $state("http");
  let busy = $state(false);
  let error = $state("");
  let removeId = $state(null);
  let editing = $state(null);

  function selectConnection(connection) {
    editing = connection;
    transport = connection?.transport ?? "http";
    removeId = null;
    error = "";
  }

  onMount(() => { void update(path); });

  async function update(url, method = "GET", body) {
    busy = true;
    error = "";
    try {
      entries = await json(url, method, body);
      if (method !== "GET") onChange();
      return true;
    } catch (failure) {
      error = failure.message;
      return false;
    } finally {
      busy = false;
    }
  }

  async function save(event) {
    event.preventDefault();
    const form = event.currentTarget;
    const data = new FormData(form);
    const argumentsText = String(data.get("arguments") ?? "").replace(/\r/g, "");
    const url = editing ? `${path}/${editing.id}` : path;
    if (await update(url, editing ? "PUT" : "POST", {
      name: data.get("name"), transport, target: data.get("target"),
      arguments: argumentsText === "" ? [] : argumentsText.split("\n")
    })) {
      form.reset();
      selectConnection(null);
    }
  }
</script>

<section class="mcp-settings" aria-labelledby="mcp-heading" aria-busy={busy}>
  <h2 id="mcp-heading">MCP 服务器</h2>
  {#if error}<p role="alert">{error}</p>{/if}
  {#if entries === null && error}
    <button type="button" onclick={() => update(path)} disabled={busy}>重试加载</button>
  {:else if entries?.length === 0}
    <p>尚未添加服务器。</p>
  {/if}
  {#each entries ?? [] as entry (entry.connection.id)}
    {@const connection = entry.connection}
    <article>
      <h3>{connection.name}</h3>
      <p>{connection.transport === "stdio" ? "本地命令" : "远程 HTTP"} · {entry.tools.length} 个工具</p>
      <p><code>{connection.target}</code></p>
      {#if entry.error}<p role="status">{entry.error}</p>{/if}
      {#if entry.tools.length}
        <details>
          <summary>查看工具</summary>
          <ul>{#each entry.tools as tool (tool.name)}<li>{tool.description}</li>{/each}</ul>
        </details>
      {/if}
      <button type="button" disabled={busy} onclick={() => selectConnection(connection)}>编辑</button>
      <button type="button" disabled={busy} onclick={() => update(`${path}/${connection.id}/refresh`, "POST", {})}>重新发现</button>
      {#if removeId === connection.id}
        <button type="button" disabled={busy} onclick={async () => {
          if (await update(`${path}/${connection.id}`, "DELETE")) removeId = null;
        }}>确认移除</button>
        <button type="button" disabled={busy} onclick={() => { removeId = null; }}>取消</button>
      {:else}
        <button type="button" disabled={busy} onclick={() => { removeId = connection.id; }}>移除</button>
      {/if}
    </article>
  {/each}

  {#key editing}
    <form onsubmit={save}>
      <h3>{editing ? "编辑 MCP 服务器" : "添加 MCP 服务器"}</h3>
      <label>名称 <input name="name" value={editing?.name ?? ""} required /></label>
      <label>连接方式
        <select bind:value={transport}>
          <option value="http">远程 HTTP</option>
          <option value="stdio">本地命令（stdio）</option>
        </select>
      </label>
      {#key transport}
        {#if transport === "stdio"}
          <label>可执行程序 <input name="target" value={editing?.transport === transport ? editing.target : ""} placeholder="node.exe" required /></label>
          <label>命令参数（每行一个） <textarea name="arguments" value={editing?.transport === transport ? editing.arguments.join("\n") : ""} rows="3"></textarea></label>
          <p>保存时会在本机启动此程序并发现工具。</p>
        {:else}
          <label>服务地址 <input name="target" value={editing?.transport === transport ? editing.target : ""} type="url" placeholder="https://example.com/mcp" required /></label>
        {/if}
      {/key}
      <div>
        <button type="submit" disabled={busy}>{editing ? "连接并保存" : "连接并添加"}</button>
        {#if editing}
          <button type="button" disabled={busy} onclick={() => selectConnection(null)}>取消编辑</button>
        {/if}
      </div>
    </form>
  {/key}
</section>

<style>
  .mcp-settings { margin-block: 1.5rem; }
  article, form { margin-block: 1rem; }
  form { display: grid; gap: .75rem; max-width: 36rem; }
  form label { display: grid; gap: .25rem; }
  form button { justify-self: start; }
  code { overflow-wrap: anywhere; }
</style>
