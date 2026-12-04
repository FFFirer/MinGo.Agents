<script>
  import "./usage.css";
  let { headers, rows, onInspect, onFilter } = $props();

</script>

{#if rows.length}<div class="usage-table"><table><thead><tr>
    {#each headers as label (label)}<th scope="col">{label}</th>{/each}
  </tr></thead><tbody>{#each rows as { id, cells } (id)}<tr>
    {#each cells as cell, index (index)}<td>{#if cell?.inspect}<button onclick={() => onInspect(cell.inspect)}>Inspect</button>{:else}{#if cell?.group}<span class="usage-group">{#if cell.session}<a href={cell.session.href}>{cell.session.label}</a>{/if}<button onclick={() => onFilter(cell.group.select)}>{cell.session ? "筛选" : cell.group.label}</button></span>{:else}{#if cell?.href}<a href={cell.href}>{cell.label}</a>{:else}{cell}{/if}{/if}{/if}</td>{/each}
  </tr>{/each}</tbody></table></div>{:else}<p>当前条件下没有记录。</p>{/if}
