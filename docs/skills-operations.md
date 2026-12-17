# 技能管理与回退

## 试用和数据边界

1. 在隔离的试用实例构建 Web，再发布 Server。访问 `/settings/skills` 并刷新，确认生产构建的静态资源和同源 API 均可访问。
2. 需要内置样例时以 `Agent__EnableMeetingNotesSkill=true` 启动服务。新建无工作区的本地会话，选择「会议纪要」技能并提交合成会议内容。空的模型工具列表可用零工具 Profile 验证。
3. 如需试用项目技能，在试用工作区的 `.agents/skills/<name>/SKILL.md` 放置样例。可以使用 `name: review-notes` 和 `description: 按审查结果整理风险与后续事项` 作为 YAML 头，在正文中要求按「风险」「核对事项」输出并标记缺失证据。启用工作区后通过技能管理选择该工作区，预览并启用版本。进入绑定该工作区的本地会话选择它，再用合成审查内容测试。

应用技能文件保存在 Server 内容根目录的 `data/skills/<name>/SKILL.md`，启停及已确认摘要保存在 `data/skills.settings.json`。项目文件由工作区维护，管理页提供项目预览和启停。工作区停用、文件变更或移除后无法再次选用原版本。

正文会发送给本轮所选的模型供应商。远端 Agent 不接收本地技能。以保存的快照恢复技能运行时，模型仍接收原版本正文。公开历史、事件和汇总保留描述和摘要。模型可以在答复中引用它收到的正文。管理预览和原始存储的访问人员可以读取文档及快照。

## 配置第三方技能

在 Server 配置中合并以下示例。将示例路径、仓库名和 40 位提交 SHA 替换为实际值后重启。只启用所需来源。应用库路径由服务器解析，工作区库路径相对于当前绑定的工作区。

```json
{
  "Agent": {
    "SkillLibraries": [
      { "Id": "team", "Name": "团队技能", "Scope": "application", "Root": "C:/team/skills", "Mode": "Recursive" },
      { "Id": "repo", "Name": "项目扩展", "Scope": "workspace", "Root": ".claude/skills", "Mode": "Flat" }
    ]
  },
  "SkillRegistry": {
    "SkillsSh": { "Enabled": true, "TokenEnvironmentVariable": "VERCEL_OIDC_TOKEN" },
    "GitHub": {
      "Repositories": ["example/skills"],
      "Commits": ["example/skills@0123456789abcdef0123456789abcdef01234567"]
    }
  }
}
```

每个挂载库使用独立的 Id。`Single` 指向包含 SKILL.md 的技能目录，`Flat` 检查直接子目录，`Recursive` 扫描多层分组。进入技能管理页选择对应范围并刷新，按库名和相对路径核对同名技能。挂载库只读，启停保存在 Server。文件变更后重新预览并确认。

skills.sh 检索使用指定环境变量中的令牌。检索结果可查看来源，GitHub 安装需要另行提供允许列表中的仓库、提交和准确子目录。仓库根目录就是技能时子目录留空。核对预览中的正文和文件清单后安装。预览凭据十分钟内有效，服务重启后重新预览。首次安装后在已安装包中单独启用。再次安装会添加候选版本，切换或回退后需要重新确认。脚本不会执行。

按需读取已安装包的文本资源时，在 `Agent:HarnessProfilesPath` 指向的配置文件中，为指定 Profile 设置 `"allowSkillResources": true` 并允许工具轮次。分阶段运行还需在目标阶段的 `toolNames` 中列出 `read_skill_resource`。授权变更会改变 Profile 执行身份，切换前先处理待恢复运行。工具按快照中的相对路径读取，单次最多 4000 个字符，每次运行合计最多 16000 个字符。所读取的文本会发送给当前模型，模型答复可能引用它。

备份时一并保存 `data/registry-packages` 和挂载库配置。移除远端允许列表不会撤销已安装版本，需要在管理页禁用或卸载。已保存运行使用原快照。

## 暂停新技能运行

1. 在候选 Server 设置 `Agent__SkillsEnabled=false` 并重启。会话技能清单为空，旧选择提交返回 404 `skill_not_found`，导入返回 403 `skills_disabled`。普通对话、历史和已保存的启停记录可继续使用。管理预览仍可检查文件。
2. 需要停止正在生成的轮次时，调用 `POST /api/sessions/{id}/executions/{executionId}/stop`。待审批或提问可通过原交互入口完成或取消。暂停的技能运行可按原规则继续，或读取运行详情的最新修订后，调用 `POST /api/sessions/{id}/runs/{runId}/cancel?revision={revision}`。204 表示已取消，409 时刷新运行并检查状态，工具结果未知时应先核对。已经发生的外部工具操作需按实际情况处理。
3. 确认事故原因、处理未完成运行后，可恢复 `Agent__SkillsEnabled=true` 并重启。原有审批版本和库内容继续生效，改过正文的条目需重新确认。

## 回退到旧 Server

1. 停止候选实例写入后备份整个数据目录。单独配置的 JSON 会话目录、SQLite 数据库及其日志与备份文件、项目技能文件也需纳入备份。保留 `data/skills`、`data/skills.settings.json`、工作区设置及加密配置对应的密钥环。
2. 保留升级前备份。使用独立目录和数据副本启动旧版 Server，检查历史、旧审批及工作区配置。含技能快照的运行需在候选版完成或取消，旧版无法提供对应的技能执行语义。确认回退数据可用后再切换，必要时使用升级前备份作为回退起点，保留切换期间的记录供核对。
3. 发现越权、正文泄露、工具重复执行或旧审批无法恢复时停止推广，保存单独的合成复现与受影响运行标识。试用方案及本地演练记录见[批次 F 验收](skills-f-verification.md)。
