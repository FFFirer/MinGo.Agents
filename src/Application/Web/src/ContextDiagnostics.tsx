import { For, Show } from "solid-js";
export default function ContextDiagnostics(props: { projection: any }) {
  const p = () => props.projection;
  return <Show when={p()}><details>
    <summary>上下文诊断</summary>
    <p>本地估算：{p().before.estimatedInputTokens} → {p().after.estimatedInputTokens} tokens；总预算 {p().after.windowTokens}，输出预留 {p().after.reservedOutputTokens}，有效输入上限 {p().after.inputLimit ?? p().after.windowTokens - p().after.reservedOutputTokens}。</p>
    <p>系统与结构 {p().systemTokens} · 工具定义 {p().toolDefinitionTokens} · 消息 {p().messageTokens}。工具片段上限 {p().toolPreviewCharacters} 字符。</p>
    <p>裁剪仅影响本次模型请求，完整会话和工具结果继续保留。实际用量见上方供应商记录。</p>
    <details><summary>系统提示预览</summary><pre>{p().systemPreview ?? "—"}</pre></details>
    <For each={p().messages}>{(message: any) => <details>
      <summary>{message.removed ? "已移除" : "保留"} · {message.index + 1} · {message.role}</summary>
      <pre>{message.preview}</pre>
    </details>}</For>
  </details></Show>;
}
