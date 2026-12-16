# 批次 D 来源与管理验收

应用库从服务内容根目录下的 `data/skills/<name>/SKILL.md` 读取，项目库从已绑定且有效的工作区根目录下读取 `.agents/skills/<name>/SKILL.md`。项目 ID 包含工作区 ID、规范化根目录和技能名称的摘要。同名技能可并列，工作区迁移后需要重新确认版本。确认状态单独保存在 `data/skills.settings.json`，单服务实例内的管理写入串行执行，通过同一数据目录的临时文件或目录原子发布。启动时清理上次中断留下的暂存项。

`SkillDocument` 校验 UTF-8、YAML、名称、描述和非空正文。摘要为原始文件字节的 SHA-256。每来源最多扫描 500 个候选目录，每文件最多读取 128 KiB。YAML 限制 12 层嵌套、2048 个解析事件，拒绝别名和显式标签。普通文件打开后核对句柄实际路径，目录固定层级和重解析点检查适用于项目与应用库。Windows 句柄读取经过本次 HTTP 验收，Linux 和 macOS 句柄实现未在本次 Windows 环境实跑。[Win32 文件句柄路径文档](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew)，[Apple 文件控制接口](https://developer.apple.com/library/archive/documentation/System/Conceptual/ManPages_iPhoneOS/man2/fcntl.2.html)，[Apple Silicon 可变参数 ABI](https://developer.apple.com/documentation/apple-silicon/addressing-architectural-differences-in-your-macos-code)

管理 API 沿用设置页的本机来源校验。应用库 `GET /api/skills` 和 `GET /api/skills/{id}` 提供清单与预览，`POST /api/skills` 接收单个 multipart `file`，默认禁用，`PUT /api/skills/{id}/state` 提交 `enabled` 和 `digest`，`DELETE /api/skills/{id}?digest=...` 按版本移除。项目库的清单、预览和状态操作对应 `/api/workspaces/{id}/skills`，查询时重新读取，仓库文件保持只读。管理预览提供正文和兼容提示，会话清单只提供公开描述。项目或应用技能正文按批准版本构成运行快照，后续审批恢复使用已保存版本。

## 验收结果

以下命令从仓库根运行。`$artifacts` 为 `$env:TEMP/mingo-skills-d-final`，`$server` 为 `$artifacts/bin/MinGo.Agents.Server/release/MinGo.Agents.Server.dll`。构建使用独立输出目录，以便与浏览器和运行组同时验收。

| 检查 | 结果 |
| --- | --- |
| `dotnet build MinGo.Agents.slnx -c Release --artifacts-path $artifacts` | 通过，0 个警告、0 个错误 |
| `dotnet $artifacts/bin/CoreContracts/release/CoreContracts.dll --skills-only` | 通过。覆盖能力、摘要、预算、上下文、JSON 和 SQLite 的暂停、重启、恢复与取消 |
| `dotnet $artifacts/bin/CoreContracts/release/CoreContracts.dll` | 全套通过 |
| `python tests/ServerSmoke/skills_smoke.py --server $server` | JSON 和 SQLite 均通过。覆盖开关、无工作区无工具的对话、旧客户端请求、公开投影与暂停取消 |
| `python tests/ServerSmoke/skills_management_smoke.py --server $server` | JSON 和 SQLite 均通过。覆盖目录解析、跨项目、同名、重启、导入与状态并发、过量来源、禁用后提交、条件删除和真实工作区审批恢复 |
| `dotnet pack src/Sdk/Skills/MinGo.Agents.Skills.csproj -c Release --no-build --artifacts-path $artifacts` | 通过。包包含 DLL、README、LICENSE 和 `Harness.Abstractions`、`YamlDotNet` 依赖声明 |
| `git diff --check` | 通过 |

真实目录审批测试在 `workspace_edit` 待批准时修改项目技能原文件，重启后批准。模型收到一份已批准的旧正文，工具修改成功一次。纯对话测试确认使用应用来源后工具仍为空，项目来源只出现在绑定会话中，正文仅出现在管理预览和当轮模型请求。已禁用技能提交时返回 404，确认过的有效文件换版后提交旧版本返回 409，模型调用次数均为零。

浏览器夹具可在构建 Web 后运行 `python tests/ServerSmoke/skills_management_smoke.py --hold --server $server`。标准输出提供 URL、纯对话和项目会话、可改写的样本、上传文件和停止标记。离线模型识别 `BLOCK` 及 `FAIL-ONCE` 测试提示。浏览器录验由批次 E 记录。D 的实际 Credits 不可见。
