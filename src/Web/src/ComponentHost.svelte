<script>
  let { initial } = $props();
  let current = $state.raw(null);
  const entry = $derived(current ?? initial);
  const Component = $derived(entry.component);

  export function update(next) {
    current = next;
  }
</script>

<Component {...entry.props} />
