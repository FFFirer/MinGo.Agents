<script>
  import MarkdownIt from "markdown-it";
  let { text } = $props();

  const markdown = new MarkdownIt({ html: false });
  const html = $derived(markdown.render(text));
</script>

<div class="message-markdown">{@html html}</div>
