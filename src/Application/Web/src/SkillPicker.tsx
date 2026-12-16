import { createMemo, Show } from "solid-js";
import Button from "./Button.tsx";
import ComposerPicker from "./ComposerPicker.tsx";
import Icon from "./Icon.tsx";
import { skillsPath } from "./routes.ts";
import { sameSkill, SessionSkill, skillSources } from "./skills.ts";

export default function SkillPicker(props: {
  items: SessionSkill[];
  selected?: SessionSkill;
  sessionId: string;
  loading: boolean;
  error: string;
  disabled: boolean;
  canManage: boolean;
  onOpen: () => void;
  onSelect: (skill?: SessionSkill) => void;
}) {
  const valid = createMemo(() => {
    const current = props.selected;
    return current && props.items.some((item) => item.available && sameSkill(current, item));
  });
  const items = createMemo(() => props.items.map((item) => ({
    id: item.digest + ":" + item.id,
    name: item.name,
    provider: skillSources[item.source],
    unavailable: !item.available,
    detail: [item.description, reason(item), item.digest.slice(0, 8)].filter(Boolean).join(" · "),
  })));
  return (
    <div class="skill-picker">
      <ComposerPicker kind="skill" label="技能" searchLabel="搜索技能"
        items={items()} selectedId={valid() ? props.selected?.digest + ":" + props.selected?.id : undefined}
        selectionParts={props.selected ? [props.selected.name, valid() ? skillSources[props.selected.source] : "需重新校验"] : undefined}
        viewKey={props.sessionId} disabled={props.disabled}
        onOpen={props.onOpen} hideEmpty={props.loading || Boolean(props.error)}
        onSelect={(key: string) => {
          const skill = props.items.find((item) => item.digest + ":" + item.id === key);
          if (skill?.available) props.onSelect(skill);
        }}>
        <Show when={props.loading}><p role="status">正在读取会话技能…</p></Show>
        <Show when={props.error}>
          <p role="alert">{props.error}</p>
          <Button type="button" onClick={props.onOpen}>重试读取技能</Button>
        </Show>
        <Show when={!props.loading && !props.error && !props.items.length && props.canManage}>
          <a href={skillsPath} class="button-link">管理技能</a>
        </Show>
      </ComposerPicker>
      <Show when={props.selected}>
        <Button type="button" disabled={props.disabled}
          aria-label="移除本轮技能" title="移除本轮技能"
          onClick={(event) => {
            const trigger = event.currentTarget.parentElement?.querySelector<HTMLButtonElement>(".model-picker-trigger");
            props.onSelect(undefined);
            trigger?.focus();
          }}>
          <Icon name="close" />
        </Button>
      </Show>
    </div>
  );
}

function reason(item: SessionSkill) {
  if (item.available) return "";
  switch (item.unavailableReason) {
    case "skill_version_changed": return "内容已变更，需在设置中确认新版本";
    case "workspace_required": return "需要绑定工作区";
    case "tool_required": return item.requiredTools.length
      ? "缺少所需工具，要求 " + item.requiredTools.join("、")
      : "缺少所需工具";
    default: return "此会话不可用";
  }
}
