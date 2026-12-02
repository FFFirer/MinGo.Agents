export function AgentMessage({ role, text, tools }) {
  const user = role === "user";
  return <article class={`message ${user ? "user" : "assistant"}`}>
    <strong>{user ? "你" : "Agent"}</strong>
    {tools.map((tool, index) => <div class="tool" key={index}>{tool}</div>)}
    <div>{text}</div>
  </article>;
}
