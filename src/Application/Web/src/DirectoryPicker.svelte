<script>
  import { json } from "./api.js";
  import { untrack } from "svelte";
  import Icon from "./Icon.svelte";
  let { onSelect, onCancel, busy = false, confirmLabel = "选择此目录" } = $props();
  let request = $state.raw({ path: null, fill: true });
  function setRequest(value) { request = typeof value === "function" ? value(request) : value; }
  let listing = $state.raw(null);
  function setListing(value) { listing = typeof value === "function" ? value(listing) : value; }
  let query = $state.raw("");
  function setQuery(value) { query = typeof value === "function" ? value(query) : value; }
  let typedPath = $state.raw("");
  function setTypedPath(value) { typedPath = typeof value === "function" ? value(typedPath) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  let list = $state(null);
  let searchBox = $state(null);
  function withTrailingSeparator(path) {
    const windowsPath = /^[a-z]:/i.test(path) || path.startsWith("\\\\");
    const separator = windowsPath ? "\\" : "/";
    if (path.endsWith(separator) || (windowsPath && path.endsWith("/"))) return path;
    return path + separator;
  }
  $effect(() => {
    void request;
    return untrack(() => {
    const controller = new AbortController();
    const suffix = request.path === null ? "" : "?path=" + encodeURIComponent(request.path);
    setListing(null);
    setError("");
    const timer = setTimeout(() => json("/settings/workspaces/directories" + suffix, "GET", undefined, controller.signal)
      .then(result => {
        if (controller.signal.aborted) return;
        setListing(result);
        if (request.fill) setTypedPath(withTrailingSeparator(result.path));
      }).catch(error => { if (!controller.signal.aborted) setError(error.message); }), request.fill ? 0 : 150);
    return () => { clearTimeout(timer); controller.abort(); };
  });
  });
  const terms = $derived(query.toLowerCase().trim().split(/\s+/).filter(Boolean));
  const matches = $derived(listing?.items.filter(item => {
    const name = item.name.toLowerCase();
    return terms.every(term => {
      let index = 0;
      for (const char of term) {
        index = name.indexOf(char, index) + 1;
        if (index === 0) return false;
      }
      return true;
    });
  }) ?? []);
  function navigate(next) {
    setTypedPath(withTrailingSeparator(next));
    setQuery("");
    setRequest({ path: next, fill: true });
  }
  function input(value) {
    setTypedPath(value);
    const separator = Math.max(value.lastIndexOf("/"), value.lastIndexOf("\\"));
    const parent = separator >= 0 ? value.slice(0, separator + 1) : listing?.path ?? request.path;
    setQuery(value.slice(separator + 1));
    if (parent !== request.path && parent !== listing?.path)
      setRequest({ path: parent, fill: false });
  }
  async function confirm() {
    const value = typedPath.trim();
    if (!value) return;
    if (listing && (listing.path === value || withTrailingSeparator(listing.path) === value)) {
      onSelect(withTrailingSeparator(listing.path));
      return;
    }
    try {
      const result = await json("/settings/workspaces/validate-directory?path=" + encodeURIComponent(value));
      onSelect(withTrailingSeparator(result.path));
    } catch (error) {
      setError(error.message);
    }
  }
  function handleKey(event) {
    if (busy || event.isComposing) return;
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      onCancel();
    } else if (event.key === "ArrowUp" && event.altKey && listing?.parent != null) {
      event.preventDefault();
      navigate(listing.parent);
    } else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      confirm();
    } else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      const rows = Array.from(list?.querySelectorAll("button") ?? []);
      const current = rows.indexOf(event.target);
      if (!rows.length || (current < 0 && event.target !== searchBox)) return;
      event.preventDefault();
      if (current === 0 && event.key === "ArrowUp") searchBox?.focus();
      else rows[Math.max(0, Math.min(rows.length - 1, current + (event.key === "ArrowDown" ? 1 : -1)))]?.focus();
    }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Keyboard events delegate from the interactive descendants.) -->
<div role="group" aria-label="目录选择" class="host-directory-picker" onkeydown={handleKey}>
    <div class="host-directory-row">
      <button class="directory-up" type="button" aria-label="上一级" title="上一级 (Alt+↑)" disabled={busy || listing?.parent == null} onclick={() => { searchBox?.focus(); navigate(listing.parent); }}>
        <Icon name="folderUp" />
      </button>
      <input bind:this={searchBox} aria-label="目录路径或筛选词" value={typedPath} placeholder="输入路径或筛选目录" autocomplete="off" oninput={event => input(event.currentTarget.value)} onkeydown={event => {
        if (event.key !== "Enter" || event.ctrlKey || event.metaKey || event.isComposing) return;
        event.preventDefault();
        if (query && matches.length) navigate(matches[0].path);
        else if (typedPath.trim()) navigate(typedPath.trim());
      }} />
    </div>
    <div class="directory-pane">
      <div class="directory-column">名称</div>
      <ul class="directory-list" bind:this={list} aria-label="当前目录列表">
        {#each matches as item (item.path)}
          <li>
            <button type="button" onclick={() => { searchBox?.focus(); navigate(item.path); }}>
              <span class="directory-icon" aria-hidden="true"></span>
              <span class="directory-name" title={item.name}>{item.name}</span>
            </button>
          </li>
        {/each}
      </ul>
      {#if error}<p class="directory-message" role="alert">{error}</p>
      {:else if !listing}<p class="directory-message" role="status">正在读取目录…</p>
      {:else if matches.length === 0}<p class="directory-message" role="status">{query ? "没有匹配的子目录。" : "此目录没有子目录。"}</p>{/if}
    </div>
    <footer class="directory-actions">
      <button type="button" disabled={busy} onclick={onCancel}>取消</button>
      <button class="directory-confirm" type="button" disabled={busy || !typedPath.trim()} onclick={confirm}>{confirmLabel}</button>
    </footer>
  </div>
