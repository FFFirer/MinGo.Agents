import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import MarkdownIt from "markdown-it";
export default function MarkdownMessage(props: { text: string }) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  const markdown = new MarkdownIt({
    html: false,
  });
  Object.defineProperty(raw, "html", {
    get: () => markdown.render(props.text),
  });
  return (
    <>
      {" "}
      <div class="message-markdown" innerHTML={state.html} />
    </>
  );
}
