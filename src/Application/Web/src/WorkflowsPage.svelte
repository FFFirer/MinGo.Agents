<script>
  import { onMount } from "svelte";
  import { json } from "./api.js";
  import { sessionPath } from "./routes.js";

  let { navigationToggle } = $props();
  const endpoint = "/settings/workflows";
  let runId = $state(new URLSearchParams(location.search).get("run") ?? "");
  let plan = $state("");
  let snapshot = $state(null);
  let error = $state("");
  let busy = $state(false);

  async function update(action) {
    busy = true;
    error = "";
    try {
      snapshot = await action();
      runId = snapshot.id;
      history.replaceState(null, "", "?run=" + encodeURIComponent(runId));
    } catch (failure) {
      error = failure.message;
    } finally {
      busy = false;
    }
  }

  const load = () => update(() => json(endpoint + "/" + encodeURIComponent(runId.trim())));
  onMount(() => { if (runId) void load(); });
  const advance = () => update(() => json(endpoint + "/" + snapshot.id + "/advance", "POST"));
  const resume = step => update(() => json(endpoint + "/" + snapshot.id + "/resume", "POST", {
    stepId: step.stepId, revision: step.invocation.revision
  }));
</script>

<main id="settings">
  <div class="settings-heading"><div class="page-title">{@render navigationToggle?.()}<h1>工作流</h1></div></div>
  <form onsubmit={event => { event.preventDefault(); update(() => json(endpoint, "POST", JSON.parse(plan))); }}>
    <label for="workflow-plan">步骤计划（JSON 数组）</label>
    <p>每步填写 id、sessionId 和 prompt。用 dependsOn 指定前置步骤，用 inputFrom 将其输出填入 prompt 中的 { "{output}" }。用 routeFrom 和 routeEquals 按主管输出选择分支。</p>
    <textarea id="workflow-plan" bind:value={plan} rows="6" required></textarea>
    <button type="submit" disabled={busy}>创建工作流</button>
  </form>
  <form onsubmit={event => { event.preventDefault(); load(); }}>
    <label for="workflow-id">工作流 ID</label>
    <input id="workflow-id" bind:value={runId} required />
    <button type="submit" disabled={busy}>查看运行</button>
  </form>
  {#if error}<p role="alert">{error}</p>{/if}
  {#if snapshot}
    <section aria-label="运行详情" aria-busy={busy}>
      <h2>运行详情</h2>
      <code>{snapshot.id}</code>
      <button type="button" onclick={advance} disabled={busy || snapshot.steps.every(step => ["completed", "skipped"].includes(step.state))}>推进并刷新状态</button>
      <ol>
        {#each snapshot.steps as step, index (step.stepId)}
          <li>
            <strong>{step.stepId}</strong> · {step.state}
            <a href={sessionPath(snapshot.plan[index].sessionId)}>会话详情</a>
            {#if step.invocation?.runId}<div>Run <code>{step.invocation.runId}</code></div>{/if}
            {#if step.invocation?.output}<p>{step.invocation.output}</p>{/if}
            {#if step.state === "paused" && step.invocation?.revision != null}
              <button type="button" disabled={busy} onclick={() => resume(step)}>继续此步骤</button>
            {/if}
          </li>
        {/each}
      </ol>
    </section>
  {/if}
</main>
