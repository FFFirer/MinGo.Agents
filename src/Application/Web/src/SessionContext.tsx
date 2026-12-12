import { createEffect, createMemo, createSignal, For, onCleanup, Show, untrack } from "solid-js";
import Button from "./Button.tsx";
import { autoUpdate, computePosition, flip, offset, shift, size } from "@floating-ui/dom";
import { json } from "./api.ts";
import { formatTokens } from "./format-tokens.ts";

export default function SessionContext(p: {
  sessionId: string | null; revision?: number; busy: boolean;
  onBusy: (busy: boolean) => void; onCompressed: (session: any) => void;
}) {
  const [snapshot, setSnapshot] = createSignal<any>();
  const [error, setError] = createSignal("");
  const [compressionMessage, setCompressionMessage] = createSignal("");
  const [compressionError, setCompressionError] = createSignal("");
  const [loading, setLoading] = createSignal(false);
  const [compressing, setCompressing] = createSignal(false);
  const [open, setOpen] = createSignal(false);
  let dialog: HTMLDivElement | undefined;
  let trigger: HTMLButtonElement | undefined;
  function closeDetails() {
    setOpen(false);
    dialog?.hidePopover();
  }
  createEffect(() => {
    if (!open() || !dialog || !trigger) return;
    const panel = dialog;
    let active = true;
    const stop = autoUpdate(trigger, panel, async () => {
      const { x, y } = await computePosition(trigger!, panel, {
        placement: "top-end", strategy: "fixed",
        middleware: [offset(8), flip({ padding: 8 }), shift({ padding: 8 }), size({ padding: 8,
          apply({ availableHeight, availableWidth }) {
            if (!active) return;
            panel.style.maxHeight = `${Math.max(0, availableHeight)}px`;
            panel.style.maxWidth = `${Math.max(0, availableWidth)}px`;
          } })],
      });
      if (active) Object.assign(panel.style, { left: `${x}px`, top: `${y}px`, opacity: "1" });
    });
    onCleanup(() => { active = false; stop(); });
  });
  let generation = 0;
  let snapshotSession: string | null | undefined;
  const sessionId = createMemo(() => p.sessionId);
  const refreshKey = createMemo(() => ({ id: p.sessionId, revision: p.revision, busy: p.busy }), undefined,
    { equals: (a, b) => a?.id === b.id && a?.revision === b.revision && a?.busy === b.busy });
  createEffect(() => { sessionId(); closeDetails(); setError(""); setCompressionMessage(""); setCompressionError(""); });
  async function refresh() {
    const id = p.sessionId;
    const ticket = ++generation;
    if (!id) { setSnapshot(undefined); setLoading(false); return; }
    setLoading(true);
    try {
      const value = await json(`/sessions/${encodeURIComponent(id)}/context`);
      if (ticket === generation && id === p.sessionId) { setSnapshot(value); setError(""); }
    } catch (e) {
      if (ticket === generation && id === p.sessionId) setError(e instanceof Error ? e.message : "读取上下文失败");
    } finally { if (ticket === generation) setLoading(false); }
  }
  createEffect(() => {
    const { id } = refreshKey();
    if (id !== snapshotSession) { setSnapshot(undefined); snapshotSession = id; }
    untrack(() => { void refresh(); });
  });
  const timer = setInterval(() => { if (open() && !compressing()) void refresh(); }, 5000);
  onCleanup(() => { ++generation; clearInterval(timer); dialog?.hidePopover(); });
  // Preserve expanded details when polling returns the same immutable operations.
  const history = createMemo(() => {
    const value = snapshot();
    return [...(value?.operations ?? (value?.lastOperation ? [value.lastOperation] : []))].reverse();
  }, [], { equals: (a, b) => a.length === b.length && a.every((item, i) => item.id === b[i].id) });
  const budget = () => snapshot()?.projection.before;
  const inputLimit = () => budget()?.inputLimit ?? ((budget()?.windowTokens ?? 0) - (budget()?.reservedOutputTokens ?? 0));
  const percent = () => budget() && inputLimit() > 0 ? Math.round(100 * budget().estimatedInputTokens / inputLimit()) : 0;
  const entries = () => {
    const d = snapshot()?.projection;
    return d ? [["系统提示与结构", d.systemTokens], ["工具定义", d.toolDefinitionTokens], ["消息与摘要", d.messageTokens]] as const : [];
  };
  const measured = (calls, field) => calls.every(call => call.usage?.[field] != null)
    ? formatTokens(calls.reduce((sum, call) => sum + call.usage[field], 0)) : "未完整返回";
  async function toggleAuto() {
    const id = p.sessionId;
    if (!id || p.busy || compressing() || !snapshot()?.canConfigure) return;
    const enabled = !snapshot().autoCompress;
    const onBusy = p.onBusy;
    const onCompressed = p.onCompressed;
    setCompressing(true); setCompressionMessage(""); setCompressionError(""); onBusy(true);
    try {
      const session = await json(`/sessions/${encodeURIComponent(id)}/context/policy`, "PATCH", { autoCompress: enabled });
      onCompressed(session);
      if (id === p.sessionId) setCompressionMessage(enabled ? "已启用自动压缩，接近预算时会调用模型整理历史。" : "已关闭自动压缩，超限时将停止发送。");
    } catch (e) { if (id === p.sessionId) setCompressionError(e instanceof Error ? e.message : "设置保存失败"); }
    finally { setCompressing(false); onBusy(false); void refresh(); }
  }
  async function compress() {
    const id = p.sessionId;
    if (!id || p.busy || compressing() || !snapshot()?.canCompress) return;
    const onCompressed = p.onCompressed;
    const onBusy = p.onBusy;
    setCompressing(true); setError(""); setCompressionError(""); setCompressionMessage(""); p.onBusy(true);
    try {
      const session = await json(`/sessions/${encodeURIComponent(id)}/context/compress`, "POST");
      onCompressed(session);
      if (id === p.sessionId) setCompressionMessage("上下文已压缩，后续请求将使用新摘要。");
    } catch (e) { if (id === p.sessionId) setCompressionError(e instanceof Error ? e.message : "压缩失败，原上下文已保留"); }
    finally { setCompressing(false); onBusy(false); void refresh(); }
  }
  return <Show when={p.sessionId}><div class="session-context">
    <Button ref={trigger} type="button" class="session-context-trigger" aria-label="查看上下文详情"
      aria-haspopup="dialog" aria-controls="session-context-dialog" aria-expanded={open()} popovertarget="session-context-dialog">
      <span class="session-context-usage" classList={{ "context-warning": percent() >= 80, "context-full": percent() >= 100 }}>
        <Show when={budget()}>
          <progress class="session-context-meter" max={100} value={Math.min(100, percent())}
            aria-label="上下文占用" aria-valuetext={`${percent()}%，${budget()?.estimatedInputTokens} / ${inputLimit()} 输入 tokens`}
            title={`${budget()?.estimatedInputTokens} / ${inputLimit()} 输入 tokens（本地估算）`} />
        </Show>
        <span class="session-context-percent">{budget() ? inputLimit() > 0 ? `${percent()}%` : "预算无效" : loading() ? "读取中…" : "暂不可用"}</span>
      </span>
    </Button>
    <div ref={dialog} id="session-context-dialog" popover="auto" role="dialog" class="session-context-dialog"
      aria-labelledby="session-context-title"
      onToggle={event => {
        const isOpen = event.newState === "open";
        setOpen(isOpen);
        if (isOpen) void refresh();
        else if (dialog) dialog.style.opacity = "0";
      }}
      onKeyDown={event => {
        if (event.key === "Escape") { event.preventDefault(); closeDetails(); trigger?.focus(); }
      }}>
    <header class="session-context-dialog-header">
      <h2 id="session-context-title">上下文详情</h2>
      <Button type="button" autofocus onClick={() => { closeDetails(); trigger?.focus(); }}>关闭</Button>
    </header>
    <div class="session-context-panel" aria-busy={loading() || compressing()}>
      <p>当前会话下一次请求的基础快照，不含未发送草稿及执行中的临时内容。Token 为本地估算，并非最终发送预检。</p>
      <Show when={budget() && inputLimit() <= 0}><p role="alert">当前预算未留出输入空间，请重新选择上下文档位。</p></Show>
      <Show when={budget()}>
        <progress max={100} value={Math.min(100, percent())} aria-label="上下文占用" />
        <p>{formatTokens(budget().estimatedInputTokens)} / {formatTokens(inputLimit())} 可用输入 tokens · 输出预留 {formatTokens(budget().reservedOutputTokens)}</p>
        <dl><For each={entries()}>{entry => <div><dt>{entry[0]}</dt><dd>{formatTokens(entry[1])} · {inputLimit() > 0 ? `${Math.round(100 * entry[1] / inputLimit())}%` : "—"}</dd></div>}</For></dl>
        <p>快照时间：{new Date(snapshot().createdAt).toLocaleTimeString()} · 版本 {snapshot().revision}</p>
        <details><summary>查看快照内容预览</summary>
          <p>每条内容最多预览 160 字符，完整消息保留在会话中。</p>
          <Show when={snapshot().projection.systemPreview}><details><summary>系统提示</summary><pre>{snapshot().projection.systemPreview}</pre></details></Show>
          <For each={snapshot().projection.messages}>{(message: any) => <details>
            <summary>{message.index + 1} · {message.role}</summary><pre>{message.preview}</pre>
          </details>}</For>
        </details>
        <Show when={snapshot()?.summary}><details><summary>当前压缩摘要</summary><pre>{snapshot().summary.text}</pre></details></Show>
      </Show>
      <Show when={snapshot()}>
        <Button type="button" disabled={p.busy || compressing() || !snapshot()?.canConfigure} aria-pressed={snapshot()?.autoCompress} onClick={toggleAuto}>
          自动压缩：{snapshot()?.autoCompress ? "已开启" : "已关闭"}
        </Button>
        <p>接近预算时，在新运行开始前整理早期对话。压缩有损且可能产生费用；工具循环和恢复期间不自动压缩。</p>
      </Show>
      <Show when={snapshot()}>
        <details>
          <summary>压缩历史 · {history().length} 次</summary>
          <For each={history()} fallback={<p>此会话暂无压缩记录。</p>}>{operation => <details>
            <summary>
              {new Date(operation.startedAt).toLocaleString()} · {operation.reason === "manual" ? "手动" : "自动"} ·
              {operation.status === "completed" ? " 成功" : operation.status === "cancelled" ? " 已取消" : " 失败"}
            </summary>
            <p>{formatTokens(operation.beforeTokens)} → {formatTokens(operation.afterTokens)} tokens（估算） · {operation.calls.length} 次模型调用</p>
            <p>实测输入 {measured(operation.calls, "input")} · 实测输出 {measured(operation.calls, "output")} tokens</p>
            <Show when={operation.errorCode === "summary_output_truncated"}><p>摘要生成被输出上限截断，未保存不完整摘要。请增大上下文预算后重试。</p></Show>
            <Show when={operation.status !== "completed"}><p>原消息与摘要已保留，可重试手动压缩或调整预算。</p></Show>
            <Show when={operation.summary}>
              <details>
                <summary>当次摘要 · 覆盖前 {operation.summary.messageCount} 条消息</summary>
                <pre>{operation.summary.text}</pre>
              </details>
            </Show>
            <Show when={operation.status === "completed" && !operation.summary}><p>此历史记录未保存当次摘要。</p></Show>
          </details>}</For>
        </details>
      </Show>
      <p>压缩将调用当前模型，可能产生费用。保留最近一轮和完整聊天记录，后续请求使用早期内容摘要。</p>
      <div class="session-context-actions">
        <Button type="button" disabled={p.busy || compressing() || !snapshot()?.canCompress} onClick={compress}>{compressing() ? "正在压缩…" : "压缩上下文"}</Button>
        <Button type="button" disabled={loading() || compressing()} onClick={() => void refresh()}>刷新快照</Button>
      </div>
      <Show when={snapshot() && !snapshot().canCompress && !compressing()}><p>执行中、等待审批或没有可压缩的早期对话时，暂不可压缩。</p></Show>
      <Show when={error()}><p role="alert">{error()}</p></Show>
      <Show when={compressionError()}><p role="alert">{compressionError()}</p></Show>
      <Show when={compressionMessage()}><p role="status">{compressionMessage()}</p></Show>
    </div>
    </div>
  </div></Show>;
}
