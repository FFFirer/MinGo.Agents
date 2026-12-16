export class StreamDisconnected extends Error {}

export async function readTurn(response, onEvent) {
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  let pending = "";
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) throw new StreamDisconnected("事件流已断开。");
      pending += value;
      let end;
      while ((end = pending.indexOf("\n\n")) !== -1) {
        const frame = pending.slice(0, end);
        pending = pending.slice(end + 2);
        if (!frame.startsWith("data: ")) continue;
        const event = JSON.parse(frame.slice(6));
        if (event.type === "cursor_expired")
          throw new StreamDisconnected("事件游标已过期。");
        if (event.type === "done") return "completed";
        if (event.type === "stopped") return "stopped";
        if (event.type === "error") throw new Error(event.text);
        onEvent(event);
        if (event.type === "context_compression_failed")
          throw new Error(event.contextOperation?.errorCode === "summary_output_truncated"
            ? "摘要生成被输出上限截断，原上下文已保留。请增大上下文预算后重试。"
            : "自动压缩未完成，原上下文已保留。请重试手动压缩或调整预算。");
        if (event.type === "context_limit")
          throw new Error(event.text || "输入超出上下文预算。请压缩历史、调大预算或缩短当前消息和附件后重试。");
        if (event.type === "run_paused") return "paused";
        if (event.type === "approval_required" || event.type === "interaction_required") return "waiting_for_human";
        if (event.type === "reconciliation_required") return "needs_reconciliation";
      }
    }
  } finally {
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}
