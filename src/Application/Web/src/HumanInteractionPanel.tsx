import { createSignal, For, Show } from "solid-js";
import Button from "./Button.tsx";

type Question = {
  id: string; prompt: string; type: "text" | "single" | "multiple";
  required: boolean; allowCustom: boolean; min?: number; max?: number;
  options?: { id: string; label: string; description?: string; recommended: boolean }[];
};

export default function HumanInteractionPanel(props: {
  item: { id: string; question?: { questions: Question[] } };
  preview: string; busy: boolean; respond: (value: object) => void; cancel: () => void;
}) {
  const [error, setError] = createSignal("");
  let form!: HTMLFormElement;
  function submit(event: SubmitEvent) {
    event.preventDefault();
    if (props.busy) return;
    const data = new FormData(form);
    if (!props.item.question) {
      const kind = (event.submitter as HTMLButtonElement)?.value;
      if (kind === "approve" || kind === "reject") props.respond({ kind, reason: data.get("reason") });
      return;
    }
    const answers = [];
    for (const [i, q] of props.item.question.questions.entries()) {
      const selectedOptionIds = data.getAll("choice" + i);
      const text = String(data.get("text" + i) ?? "").trim();
      const count = selectedOptionIds.length + Number(!!text);
      if ((q.required || count) && (count < (q.min ?? 1) || count > (q.max ?? (q.type === "multiple" ? 7 : 1)))) {
        setError("请检查第 " + (i + 1) + " 题的回答数量。自定义回答也计为一项。");
        return;
      }
      answers.push({ questionId: q.id, selectedOptionIds, text, skipped: !count });
    }
    props.respond({ kind: "answer", answers });
  }
  return <form aria-label={props.item.question ? "回答问题" : "工具审批"} ref={form} class="human-interaction" onSubmit={submit}>
    <Show when={props.item.question} fallback={<>
      <strong>确认工具调用</strong>
      <pre>{props.preview}</pre>
      <label>说明（可选）<textarea name="reason" maxLength={2000} disabled={props.busy} /></label>
      <Button type="submit" value="approve" disabled={props.busy}>批准执行</Button>
      <Button type="submit" value="reject" disabled={props.busy}>拒绝执行</Button>
    </>}>{question => <>
      <For each={question().questions}>{(q, i) => <fieldset disabled={props.busy}>
        <legend>{q.prompt} · {q.required ? "必填" : "留空跳过"}</legend>
        <Show when={q.type === "multiple"}>选择 {q.min ?? 1} 至 {q.max ?? ((q.options?.length ?? 0) + Number(q.allowCustom))} 项</Show>
        <For each={q.options}>{option => <label>
          <input type={q.type === "single" ? "radio" : "checkbox"} name={"choice" + i()} value={option.id} />
          {option.label}{option.recommended ? "（推荐）" : ""} {option.description}
        </label>}</For>
        <Show when={q.type === "single" && (!q.required || q.allowCustom)}>
          <Button type="button" onClick={() => form.querySelectorAll<HTMLInputElement>('input[name="choice' + i() + '"]').forEach(input => input.checked = false)}>清除选择</Button>
        </Show>
        <Show when={q.type === "text" || q.allowCustom}>
          <label>{q.type === "text" ? "回答" : "自定义回答"}<textarea name={"text" + i()} maxLength={8000} /></label>
        </Show>
      </fieldset>}</For>
      <p role="alert">{error()}</p>
      <Button type="submit" disabled={props.busy}>提交回答</Button>
    </>}</Show>
    <Button type="button" disabled={props.busy} onClick={props.cancel}>取消本轮</Button>
  </form>;
}
