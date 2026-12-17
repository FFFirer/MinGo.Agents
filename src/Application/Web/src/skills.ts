import { apiError, json } from "./api.ts";

export type SkillSource = "inline" | "application" | "project" | "mounted" | "registry";
export type SkillStatus = "disabled" | "enabled" | "changed" | "invalid";
export interface SkillSelection { id: string; digest: string }
interface SkillIdentity {
  name: string;
  source: SkillSource;
  libraryId?: string | null;
  libraryName?: string | null;
  relativePath?: string | null;
}
export interface SkillRequirements {
  requiresWorkspace: boolean;
  requiredTools: string[];
}
export type RunSkill = SkillIdentity & SkillSelection;
export interface SessionSkill extends RunSkill, SkillRequirements {
  description: string;
  available: boolean;
  unavailableReason?: string | null;
}
export interface ManagedSkill extends SkillIdentity, SkillRequirements {
  id: string;
  description: string | null;
  digest: string | null;
  status: SkillStatus;
  errorCode?: string | null;
  canEnable: boolean;
  canRemove: boolean;
  registryRevision?: string | null;
}
export interface SkillPreview extends ManagedSkill {
  text: string | null;
  allowedTools?: string | null;
  compatibility?: string | null;
}

export const skillSources: Record<SkillSource, string> = {
  inline: "内置", application: "应用库", project: "项目", mounted: "挂载库", registry: "已安装包",
};
export function skillOrigin(item: SkillIdentity) {
  return item.source === "mounted" ? [item.libraryName || "挂载库", item.relativePath].filter(Boolean).join(" · ") : skillSources[item.source];
}
export const skillStatuses: Record<SkillStatus, string> = {
  disabled: "未启用", enabled: "已启用", changed: "内容已变更", invalid: "解析失败",
};

const skillErrors: Record<string, string> = {
  skill_not_found: "当前会话无法使用此技能。请刷新清单。",
  skill_version_changed: "技能版本已变更。请查看当前版本并重新选择。",
  skill_unavailable: "当前会话缺少此技能所需的能力。",
  skill_capability_missing: "当前会话缺少此技能所需的能力。",
};
const validationErrors: Record<string, string> = {
  skill_empty_body: "正文为空。",
  skill_file_missing: "找不到 SKILL.md。",
  skill_invalid_description: "请填写有效的技能描述。",
  skill_invalid_format: "技能文件格式无效，请检查 UTF-8 编码、YAML 头和正文。",
  skill_invalid_library: "技能库配置无效。",
  skill_catalog_limit: "技能库超过扫描上限，请缩小范围。",
  skill_invalid_metadata: "技能头部包含无效字段。",
  skill_invalid_name: "技能名称无效。",
  skill_invalid_yaml: "无法解析 YAML 头。",
  skill_name_mismatch: "YAML 中的名称与目录名不一致。",
  skill_read_failed: "暂时无法读取技能文件。",
  skill_too_large: "技能文件不能超过 128 KiB。",
  skill_unsafe_path: "技能目录或文件使用了链接。",
};

export function skillValidationMessage(code: string) {
  return validationErrors[code] ?? code;
}

export function skillErrorMessage(error: unknown) {
  if (!(error instanceof Error)) return "技能请求失败。";
  const code = "code" in error ? error.code : null;
  return (typeof code === "string" && skillErrors[code]) || error.message;
}

export function sameSkill(left: SkillSelection | undefined, right: SkillSelection) {
  return left?.id === right.id && left.digest === right.digest;
}

export function managementPath(workspace: string, skill?: string) {
  const base = workspace ? `/workspaces/${encodeURIComponent(workspace)}/skills` : "/skills";
  return skill ? `${base}/${encodeURIComponent(skill)}` : base;
}

export function sessionSkills(sessionId: string, signal?: AbortSignal): Promise<SessionSkill[]> {
  return json(`/sessions/${encodeURIComponent(sessionId)}/skills`, "GET", undefined, signal);
}

export async function importSkill(file: File, signal: AbortSignal): Promise<SkillPreview> {
  const body = new FormData();
  body.set("file", file);
  const response = await fetch("/api/skills", { method: "POST", body, signal });
  if (!response.ok) throw await apiError(response);
  return response.json();
}
