<script>

  let { children, href = "/" } = $props();

</script>

<a class="brand" {href}><span class="mark">M</span> {@render children?.()}</a>
