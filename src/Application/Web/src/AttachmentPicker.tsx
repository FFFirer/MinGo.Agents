import { createSignal, For } from "solid-js";
import Button from "./Button.tsx";
export default function AttachmentPicker(p: { files: any[]; disabled: boolean; allowed: string[]; onChange: (files: any[]) => void; onBusy: (busy: boolean) => void }) {
  let input!: HTMLInputElement;
  const [error, setError] = createSignal("");
  async function upload(list: FileList | null) {
    if (!list) return;
    const changed = p.onChange, busy = p.onBusy;
    busy(true); setError("");
    let files = [...p.files];
    try {
      for (const file of Array.from(list)) {
        if (files.length >= 10 || file.size > 5 * 1024 * 1024 || files.reduce((sum, f) => sum + f.size, 0) + file.size > 10 * 1024 * 1024)
          throw new Error("每条消息最多 10 个附件，总计 10 MB，单文件最多 5 MB。");
        const response = await fetch(`/api/attachments?name=${encodeURIComponent(file.name)}`, { method: "POST", body: file });
        if (!response.ok) throw new Error((await response.json().catch(() => ({}))).message ?? `附件上传失败 (${response.status})`);
        files = [...files, await response.json()]; changed(files);
      }
    } catch (e: any) { setError(e.message); }
    finally { busy(false); }
  }
  return <section aria-label="消息附件">
    <Button type="button" disabled={p.disabled} onClick={() => input.click()}>添加文件或图片</Button><input ref={input} hidden aria-label="添加文件或图片" type="file" multiple disabled={p.disabled} accept={["text/*,.cs,.js,.ts,.tsx,.json,.md,.py,.razor,.xml,.yaml,.yml,.csv", ...p.allowed.filter(m => m.startsWith("image/") || m === "application/pdf"), ...(p.allowed.includes("image") ? ["image/png,image/jpeg,image/gif,image/webp"] : []), ...(p.allowed.includes("file") || p.allowed.includes("pdf") ? ["application/pdf"] : [])].join(",")} onChange={e => { void upload(e.currentTarget.files); e.currentTarget.value = ""; }} />
    <For each={p.files}>{file => <div>{file.name} · {file.size} 字节 <Button type="button" disabled={p.disabled} aria-label={`移除附件 ${file.name}`} onClick={() => p.onChange(p.files.filter(f => f.id !== file.id))}>移除</Button></div>}</For>
    <p role="alert">{error()}</p>
  </section>;
}
