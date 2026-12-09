import { createSignal, For, Show } from "solid-js";
import { Portal } from "solid-js/web";
import Button from "./Button.tsx";
import Icon from "./Icon.tsx";
import ComposerDropdown from "./ComposerDropdown.tsx";
export default function AttachmentPicker(p: { previewHost: HTMLElement; files: any[]; disabled: boolean; allowed: string[]; onChange: (files: any[]) => void; onBusy: (busy: boolean) => void }) {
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
    <ComposerDropdown label="添加附件" trigger={<Icon name="plus" />} disabled={p.disabled}>
      <p class="dropdown-heading">添加</p>
      <Button type="button" disabled={p.disabled} onClick={e => { e.currentTarget.closest<HTMLElement>("[popover]")?.hidePopover(); input.click(); }}>文件或图片</Button>
    </ComposerDropdown><input ref={input} hidden aria-label="添加文件或图片" type="file" multiple disabled={p.disabled} accept={["text/*,.cs,.js,.ts,.tsx,.json,.md,.py,.razor,.xml,.yaml,.yml,.csv", ...p.allowed.filter(m => m.startsWith("image/") || m === "application/pdf"), ...(p.allowed.includes("image") ? ["image/png,image/jpeg,image/gif,image/webp"] : []), ...(p.allowed.includes("file") || p.allowed.includes("pdf") ? ["application/pdf"] : [])].join(",")} onChange={e => { void upload(e.currentTarget.files); e.currentTarget.value = ""; }} />
    <Portal mount={p.previewHost}>
      <Show when={p.files.length}>
        <section class="composer-attachment-list" aria-label="已上传附件">
          <For each={p.files}>{file => <div class="composer-attachment-card">
            <Icon name="file" />
            <div class="composer-attachment-info">
              <span class="composer-attachment-name" title={file.name}>{file.name}</span>
              <small>{file.size < 1024 ? `${file.size} B` : file.size < 1048576 ? `${+(file.size / 1024).toFixed(1)} KB` : `${+(file.size / 1048576).toFixed(1)} MB`}</small>
            </div>
            <Button class="composer-attachment-remove" type="button" disabled={p.disabled}
              aria-label={`移除附件 ${file.name}`} title="移除附件" onClick={() => p.onChange(p.files.filter(f => f.id !== file.id))}><Icon name="close" /></Button>
          </div>}</For>
        </section>
      </Show>
      <Show when={error()}><p class="composer-attachment-error" role="alert">{error()}</p></Show>
    </Portal>
  </section>;
}
