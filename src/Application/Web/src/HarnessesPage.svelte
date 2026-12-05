<script>
  import { json } from "./api.js";
  import { toolsPath } from "./routes.js";
  import { untrack } from "svelte";
const purposes = {
  research: "检索网页和只读工作区，交付带来源的调研结论。",
  "research-brief": "先收集证据，再根据证据撰写带来源的简报。",
  coding: "检查工作区代码，应用修改并报告验证结果。"
};
  let presets = $state.raw(null);
  function setPresets(value) { presets = typeof value === "function" ? value(presets) : value; }
  let selectedId = $state.raw(null);
  function setSelectedId(value) { selectedId = typeof value === "function" ? value(selectedId) : value; }
  let error = $state.raw("");
  function setError(value) { error = typeof value === "function" ? value(error) : value; }
  let attempt = $state.raw(0);
  function setAttempt(value) { attempt = typeof value === "function" ? value(attempt) : value; }
  $effect(() => {
    void attempt;
    return untrack(() => {
    const controller = new AbortController();
    json("/harnesses", "GET", undefined, controller.signal)
      .then(setPresets)
      .catch(error => {
        if (!controller.signal.aborted) setError(error.message);
      });
    return () => controller.abort();
  });
  });
  const selected = $derived(presets?.find(preset => preset.harnessId === selectedId) ?? presets?.[0]);
  let { navigationToggle } = $props();
</script>

<main id="settings">
    <div class="settings-heading"><div class="page-title">{@render navigationToggle?.()}<h1>Harness 清单</h1></div></div>
    <div class="tool-browser">
      <section class="tool-list-panel" aria-label="Harness 列表" aria-busy={!presets && !error}>
        <div class="tool-list-status" role="status">
          {#if !presets && !error}{"正在加载 Harness…"}{/if}
          {#if presets?.length === 0}{"当前没有 Harness 预设。"}{/if}
        </div>
        {#if error}
          <p role="alert">加载 Harness 失败。{error}</p>
          <button type="button" onclick={() => { setError(""); setAttempt(value => value + 1); }}>重试</button>
        {/if}
        {#if selected}<label class="tool-search">
          选择 Harness
          <select value={selected.harnessId} onchange={event => setSelectedId(event.currentTarget.value)}>
            {#each presets as preset (preset.harnessId)}<option value={preset.harnessId}>{preset.name}</option>{/each}
          </select>
        </label>{/if}
      </section>
      {#if selected}<section class="tool-details" aria-labelledby="harness-detail-title">
        <h2 id="harness-detail-title">{selected.name}</h2>
        {#if purposes[selected.harnessId]}<p>{purposes[selected.harnessId]}</p>{/if}
        <dl>
          <dt>Harness ID</dt><dd><code>{selected.harnessId}</code></dd>
          <dt>每轮对话的工具轮数上限</dt><dd>{selected.maxToolRounds}</dd>
        </dl>
        {#if selected.stages?.length > 0}
          <h3>执行顺序</h3>
          <ol>
            {#each selected.stages as stage (stage.id)}<li>
              {stage.name} · {stage.maxToolRounds > 0 ? "最多 " + stage.maxToolRounds + " 轮工具调用" : "仅生成文本"}
            </li>{/each}
          </ol>
        {/if}
        <h3>工具</h3>
        {#if selected.toolNames.length > 0}<p>
          {selected.toolNames.length - selected.missingTools.length}/{selected.toolNames.length} 个工具已配置
        </p>{/if}
        {#if selected.toolNames.length}<ul>
          {#each selected.toolNames as name (name)}<li>
            <code>{name}</code> · {selected.missingTools.includes(name) ? "未配置" : "已配置"}
          </li>{/each}
        </ul>{:else}<p>此预设没有工具。</p>{/if}
        <p><a href={toolsPath}>前往工具清单</a></p>
        <details>
          <summary>系统指令</summary>
          <pre>{selected.instructions}</pre>
        </details>
      </section>{/if}
    </div>
  </main>
