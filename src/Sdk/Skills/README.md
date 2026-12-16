# MinGo.Agents.Skills

`InlineSkillSource` 提供由宿主显式配置的内存技能。通过 `HarnessOptions.Skills` 注册来源后，可在 `RunTurnInput.Skill` 中传入清单中的 ID 和摘要。技能正文作为本轮用户参考材料发送给模型，运行公开视图只呈现描述和版本。选择对本轮生效，技能本身不授予工具权限。

`examples/Embedded` 提供可运行的示例。将 `MINGO_ENABLE_MEETING_NOTES_SKILL` 设为 `1`，第一轮从 `RunHost.ListSkills(session)` 读取描述，使用当前会话修订和 `new SkillSelection(skill.Id, skill.Digest)` 提交 `RunTurnInput`。后续提示走普通提交。

`SkillDirectory` 扫描固定层级 `<name>/SKILL.md`，限制每来源 500 个目录，每个文件 128 KiB。`SkillDocument` 校验 UTF-8、YAML 头和正文，使用原始文件字节的 SHA-256 标识版本。宿主负责提供目录和隔离范围、记录确认版本并实现会话可见性。

Server 的应用库位于 `data/skills`，项目库位于绑定工作区下的 `.agents/skills`。管理设置保存在 `data/skills.settings.json`。导入和首次发现的技能默认禁用。通过 `/settings/skills` 预览并确认具体版本。项目库刷新只读，修改后的内容需要重新确认。Server 可通过启动配置 `Agent:EnableMeetingNotesSkill` 启用内联会议纪要样例，默认关闭。使用 `GET /api/sessions/{id}/skills` 获取清单，再向 `POST /api/sessions/{id}/turns` 的请求加入 `skill` 对象，字段为 `id` 和 `digest`。

P0 只加载 Markdown 正文。YAML 的 `allowed-tools` 与 `compatibility` 可在管理预览查看。宿主支持可选字符串元数据 `metadata.mingo-required-tools`（以空白分隔工具名）和 `metadata.mingo-requires-workspace`（`true` 或 `false`）。这些字段用于核验会话已有能力。项目技能始终要求工作区。Server 重新启动时设置 `Agent:SkillsEnabled=false` 可暂停新选择及导入，已保存的快照仍可按原运行规则完成或取消。
