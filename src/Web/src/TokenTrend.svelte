<script>
  import "./usage.css";
  let { rows } = $props();
  const number = new Intl.NumberFormat("zh-CN");
  const n = value => value == null ? "—" : number.format(value);
  const max = $derived(rows.reduce((peak, { usage }) => Math.max(peak, usage.input + usage.output), 1));
</script>

{#if !rows.length}<p>当前时间范围内没有模型请求。</p>{:else}<figure class="usage-trend">
    <figcaption><span class="trend-input">输入 Token</span><span class="trend-output">输出 Token</span></figcaption>
    <div class="trend-scroll">
      <ol class="trend-bars" aria-label="按时间分组的 Token 用量">
        {#each rows as { key, usage } (key)}<li>
          <div class="trend-track" tabIndex={0} role="img" aria-label={`${key}，输入 ${n(usage.input)}，输出 ${n(usage.output)}`}>
            <div class="trend-input" style:height={`${100 * usage.input / max}%`}></div>
            <div class="trend-output" style:height={`${100 * usage.output / max}%`}></div>
            <span class="trend-value">{n(usage.input)} / {n(usage.output)}</span>
          </div>
          <small>{key}</small>
        </li>{/each}
      </ol>
    </div>
  </figure>{/if}
