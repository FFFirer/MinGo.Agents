import type { RunSkill } from "./skills.ts";

export interface Model {
  contextWindow?: number;
  protocols?: { id: string; reasoningEfforts: string[]; defaultReasoningEffort?: string; contextWindow?: number; maxOutputTokens?: number; maxInputTokens?: number; inputModalities?: string[] }[];
  id: string;
  name: string;
  enabled?: boolean;
  unavailable?: boolean;
  reasoningEfforts?: string[];
  defaultReasoningEffort?: string;
}
export interface Provider {
  id: string;
  name: string;
  kind: string;
  models: Model[];
}
export interface Workspace {
  id: string;
  name: string;
  root: string;
  active?: boolean;
}
export interface Tool {
  name: string;
  status: string;
  [key: string]: unknown;
}
export interface Message {
  attachments?: { name: string; mediaType: string }[];
  role: string;
  text: string;
  tools?: Tool[];
  status?: string;
  error?: string;
  stageName?: string;
  skill?: RunSkill;
  selectedSkill?: RunSkill;
  skillLoadFailed?: boolean;
  retrySkill?: () => void;
  retryDisabled?: boolean;
}
