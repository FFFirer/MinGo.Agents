import MarkdownIt from "markdown-it";
import { useMemo } from "preact/hooks";

const markdown = new MarkdownIt({ html: false });

function MarkdownMessage({ text }) {
  const html = useMemo(() => markdown.render(text ?? ""), [text]);
  return <div class="message-markdown" dangerouslySetInnerHTML={{ __html: html }} />;
}

export function AgentMessage({ role, text, tools }) {
  const user = role === "user";
  return <article class={`message ${user ? "user" : "assistant"}`}>
    <strong class="message-author">{user ? "你" : "Agent"}</strong>
    {tools.map((tool, index) => <div class="tool" key={index}>{tool}</div>)}
    {user ? <div>{text}</div> : <MarkdownMessage text={text} />}
  </article>;
}
