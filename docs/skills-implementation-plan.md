# Skills 分阶段实施计划

依据 [Skills 调研](skills-research.md)和 [Codex 执行计划](skills-codex-execution.md)，P0 阶段 1–4 已实现并通过本地验收。无工作区、无工具的本地会话可显式选用技能，受支持的项目会话也能使用已确认版本的项目技能。阶段 5 已完成本地回归、升级兼容、发布产物验证和回退演练，真实模型抽查与外部试用仍待执行。[批次 F 验收](skills-f-verification.md) · [批次 G 交付审查](skills-g-verification.md)

## 交付顺序与估算

表中的人日是制定计划时的估算。阶段 1 到 5 合计估算 19–29 人日，以复用单机设置、离线联调为前提。

| 阶段 | 优先级 | 依赖 | 可演示结果 | 人日 |
| --- | --- | --- | --- | --- |
| 1 契约与来源 | P0 | 无 | SDK 从内存、应用库和项目解析可用清单 | 3–5 |
| 2 管理 | P0 | 1 | 设置页导入、预览、启停、移除、刷新 | 4–6 |
| 3 执行 | P0 | 1，联调依赖 2 | 无工作区会话通过 API 指定技能，审批后可恢复 | 5–7 |
| 4 对话 | P0 | 2、3 | 用户在 Web 选择、发送、核对版本 | 4–6 |
| 5 发布 | P0 | 4 | 完成兼容性、端到端验证和回退演练 | 3–5 |
| 6 资源与版本 | P1 | 5 | 管理技能包，按需读取文本资料 | 另估 |
| 7 自动选择 | P1 | 5，含资源场景依赖 6 | 模型可按需加载，手选仍优先 | 另估 |
| 8 扩展 | P2 | 6、7 后按需求拆分 | 远端、工作流、分发和脚本分别试点 | 另估 |

交付先验证内联技能的纯对话最小链路，再接入应用库、项目库和 Web。正式发布前仍需完成真实模型抽查与外部试用。

## 1　固定接口与能力边界

**SDK 和服务端**

- [x] 在 Harness.Abstractions 定义 SkillDescriptor、SkillSelection、SkillSnapshot 和读取接口。区分公开描述、管理预览和内部快照。HarnessOptions 通过可选解析器接入，默认未配置时不改变已有行为。
- [x] `src/Sdk/Skills` 提供解析、内联来源和受限目录读取，Server 聚合来源并确定应用目录及已验证的项目根。解决方案、项目引用和包说明已更新，候选 SDK 打包及独立还原通过。Harness 不依赖 Server 或具体目录实现。
- [x] 支持内置示例、data/skills/<name>/SKILL.md 和绑定工作区的 .agents/skills/<name>/SKILL.md。仅当宿主支持且会话绑定有效时访问项目来源，不回退到当前进程目录。无项目来源时应用库保持可用。
- [x] 校验 UTF-8、YAML 头、名称、描述、目录一致性和非空正文。候选上限为单文件 128 KiB、每来源 500 项，另设解析深度和别名限制。拒绝链接越界，单条错误独立显示。ID 由来源、作用域和名称确定，内容版本取原始字节 SHA-256。同名跨来源并列，禁止静默遮盖。
- [x] 由宿主策略判断是否允许加载，并按 Profile 核对工作区和必需工具。P0 加载正文，管理预览显示已声明的 `compatibility` 和 `allowed-tools`。技能声明不能授予权限，运行时不推断 Markdown 的隐含依赖。远端会话不转发本地技能。

**前端与测试**

- [x] 在 Web 新增 skills.ts，定义来源、管理状态、会话可用性、选择及错误 DTO。管理状态区分未启用、已启用、内容变更、解析失败。会话可用性单独计算，未授权项不下发。
- [x] `tests/CoreContracts/SkillContracts.cs` 通过 `Program.cs` 运行会议纪要、能力、预算和恢复契约。HTTP 管理夹具覆盖同名来源、坏头部、超限文件和失效目录。无工作区契约测试将项目解析器配为调用即抛错。[批次 C](skills-c-verification.md) · [批次 D](skills-d-verification.md)
- [x] 验收同一来源改正文时 ID 不变、摘要变化，重绑根目录不继承旧启用状态。旧 SDK 示例无需传新参数即可运行。

## 2　完成管理端

下列路径以 /api 为前缀。复用现有设置访问边界，应用库属于当前服务实例。未建立多用户隔离前不承诺个人私有库。

| 已实现的 API | 请求与结果 |
| --- | --- |
| GET /skills，GET /skills/{id} | 列出内置与应用条目。详情仅向有管理权限者提供预览 |
| POST /skills | multipart 单文件导入，按校验后的名称建目录。成功返回 201，默认禁用，同名返回 409 |
| PUT /skills/{id}/state | 提交 enabled 和 digest，版本变化返回 409，要求重新预览 |
| DELETE /skills/{id} | 仅移除应用库条目，按版本条件删除，内置和项目源文件只读 |
| GET /workspaces/{id}/skills 和 GET /workspaces/{id}/skills/{skillId} | 指定工作区列表和详情，重新查询触发刷新。PUT /workspaces/{id}/skills/{skillId}/state 确认启停 |
| GET /sessions/{id}/skills | 返回可见项的 ID、来源、名称、描述、摘要、可用性及原因码，不返回正文 |
| POST /sessions/{id}/turns | 现有请求追加可选 skill 对象，仅含 id 和 digest，仍要求文本或附件 |

**后端**

- [x] 新增 SkillSettings、SkillApi，在 Program.cs 注册。状态与内容分离，原子写入并处理并发更新。仅服务端确定存储位置。导入中断清理临时文件，重启后保留确认状态。
- [x] 变更后旧摘要失效。禁用和移除阻止新加载，已有历史保留加载摘要。项目刷新不修改仓库文件。列表隐藏绝对路径，管理详情不加载外部资源。
- [x] 统一新增错误码。格式错误 400、权限不足 403、不可见或已删除 404、版本或修订冲突 409、上传过大 413、能力不符 422。保留既有错误语义。异步执行开始后的异常走现有 SSE 失败终态。

**前端**

- [x] 在 routes.ts、app.ts、设置导航及 Server 深链接回退增加 /settings/skills。实现 SkillsPage.tsx、列表、详情和导入表单。默认应用库，可筛选内置、项目和状态。无工作区时保留应用操作。
- [x] 预览显示来源、版本、正文、限制和发送给模型的提示。启用绑定预览摘要，变更后要求重看。移除需确认，区分禁用和移除。提供加载、空列表、失败重试和并发冲突反馈。
- [x] 遵循 [前端规范](frontend-development.md) 和 AGENTS.md。复用全局无边框按钮、悬停与焦点样式，图标按钮有可访问名称，确认框关闭后恢复焦点。

**测试与出口**

- [x] `tests/ServerSmoke/skills_management_smoke.py` 复用工作区的临时目录和离线模型，在 JSON、SQLite 两种模式覆盖导入、重启、并发启停、删除、非法输入、项目刷新和跨工作区访问。`skills_smoke.py` 验证会话选择与运行链路。[批次 D](skills-d-verification.md) · [批次 F](skills-f-verification.md)
- [x] 浏览器验证直接访问和刷新设置页、键盘打开文件选择器和启用、窄屏预览、深浅色及错误恢复。带 HTML 的 Markdown 预览按纯文本展示。已确认的版本才进入会话清单。[批次 E](skills-e-verification.md) · [批次 G](skills-g-verification.md)

## 3　打通本轮执行、预算与恢复

- [x] 后端沿 `AgentApi.StartTurn` → `RunHost.Submit` → Harness 传递可选选择，保留现有重载。提交前预检，正式运行再按真实会话修订、Profile、状态和摘要校验。从同一份读取的字节生成摘要和快照。重复执行 ID 不二次加载或调用模型。
- [x] RunExecution 在新运行中独立于 WorkspaceRules 解析技能。AgentRun 保存内部快照及公开摘要。恢复使用原快照并继续检查权限、工作区身份和执行配置。文件修改或下架不悄悄替换已暂停运行，紧急撤销需取消该运行。
- [x] HarnessContext.ForStage 将正文标明为本轮用户参考材料，保留宿主、阶段、项目规则的优先级。SessionContextManager 共用拼装和预算计算。预留输出空间，超限拒绝使用并给出调整建议。不得修改原始用户消息或将正文写入后续常驻历史。
- [x] 不给纯对话注册工具。核对 CompositionHash 和回调身份，区分能力配置变化和日常目录变更。无技能旧会话不得因空字段或新回调意外失效。ForPublicView、SSE、日志和遥测不直接序列化快照正文。
- [x] 前端定义运行摘要和错误映射，区分已选择、已加载、加载失败。使用现有运行详情读取公开摘要，先不新增必需 SSE 事件。
- [x] 契约测试捕获模型请求，断言同一轮每次请求恰有一份正文、下一轮不再注入，工具列表和无工具模型路由不变。覆盖附件、多阶段、上下文压缩、审批暂停、预算暂停、重启恢复、取消与重复提交。
- [x] 无工作区会话通过 API 成功使用内置和应用技能，预检失效时模型调用次数为零，两种存储恢复后使用原版本且工具副作用只发生一次。[批次 C](skills-c-verification.md) · [批次 F](skills-f-verification.md) · [批次 G](skills-g-verification.md)

## 4　完成对话端联调

- [x] 在 ChatPage.tsx 和 ComposerPicker.tsx 接入 SkillPicker。搜索名称和描述，显示来源及不可用原因。P0 每轮单选，支持键盘选择、移除和取消。无可见技能时提供有权限的设置入口。
- [x] 在 app.ts 的本地发送分支添加 skill，沿用 executionId、sessionRevision、附件和任务字段。选择按会话隔离，切换会话取消旧查询或丢弃迟到响应。切换 Profile 或工作区后重新校验。远端分支不发送该字段。
- [x] 未受理时保留草稿和选择，受理后清空本次选择。异步失败显示重试入口，重试前校验版本。冲突不自动换用新版或无技能发送。历史显示加载方式、来源和摘要短码，避免将加载成功表示为任务完成。
- [x] 验证迟到响应、SSE 断线重连及重复执行去重。浏览器运行 `skills_management_smoke.py --hold` 提供无工作区会话及两个不同的项目会话。
- [x] 浏览器通过无工作区和项目两条离线路径。切换会话隔离选择，禁用后提交保留草稿，刷新历史仍显示原版本。窄屏输入框、附件、发送与停止均经过验收。[批次 E](skills-e-verification.md) · [批次 G](skills-g-verification.md)

同页重试可沿用原上传引用。页面刷新后缺少上传引用时，重试保留草稿并提示重新上传，原请求不会自动重发。[批次 G](skills-g-verification.md)

## 5　回归、发布与回退

| 必测场景 | 验收依据 | 负责层 |
| --- | --- | --- |
| 纯聊天、无工作区、无工具 | 应用技能可用，项目解析调用为零，模型请求无新增工具 | SDK、HTTP |
| 项目隔离与同名 | 选择明确来源，伪造其他工作区 ID 被拒绝，禁用后不可重用 | HTTP、Web |
| 指令与预算 | 项目规则和技能可共存，正文不重复，超限不静默截断或漏选 | SDK |
| 版本和审批 | 暂停期间修改源文件，重启后仍使用原快照，策略变化按原规则阻断 | SDK、双存储 |
| 数据边界 | 用固定标记检查会话、事件、日志和遥测，无内部正文或物理路径直接泄露 | Server |
| 旧客户端与升级 | 未传 skill 的请求、旧存档、旧审批可用，远程请求不携带本地内容 | 兼容性、HTTP |
| 浏览器操作 | 选择后切换、失败重试、断线刷新、键盘焦点、窄屏和深色均通过 | Web |

### 复跑本地检查

在仓库根目录运行，使用 .NET 10、Node/npm 和 Python。浏览器场景使用独立的离线夹具，复跑方式见[批次 E 验收](skills-e-verification.md)。

~~~powershell
Push-Location src/Application/Web
npm ci
npm run typecheck
npm run build
Pop-Location
dotnet build MinGo.Agents.slnx -c Release
dotnet run --project tests/CoreContracts -c Release --no-build
python tests/ServerSmoke/smoke.py
$server = "src/Application/Server/bin/Release/net10.0/MinGo.Agents.Server.dll"
python tests/ServerSmoke/workspace_smoke.py --server $server
python tests/ServerSmoke/skills_smoke.py --server $server
python tests/ServerSmoke/skills_management_smoke.py --server $server
~~~

- [x] 单独构建 tests/ProfileCompatibility，通过 HarnessBinaryRoot 分别引用发布基线和候选 SDK。基线分别保存真实审批，候选运行 resume 和 reject-changed，验证一次执行与策略变更拒绝。该项目未包含在解决方案中。[批次 F 验收](skills-f-verification.md)
- [ ] 在提供专用模型配置后，用合成会议纪要和代码评审样例完成真实模型抽查，记录指引遵循程度、额外 token 和失败原因。离线测试已验证传递正确性。[批次 F 验收](skills-f-verification.md)
- [x] 更新 README、SDK 内嵌示例和管理说明，记录存储位置、数据发送范围和取消暂停运行的方法。已验证 Web dist 随 Server 发布，SDK 包依赖可还原。[技能管理与回退](skills-operations.md)
- [x] 本地演练关闭新选择与导入、读取历史、按原快照完成审批或取消暂停运行，以及在隔离目录恢复 JSON 和 SQLite 升级前备份。[批次 F 验收](skills-f-verification.md)
- [ ] 先在试用实例开放。备份应用库、启停记录与会话存储，确认旧版本可读后再降级。出现越权、正文泄露、重复执行或旧审批无法恢复时停止推广。

本地验收在 Windows 完成。Linux 和 macOS 的文件句柄读取分支尚未实跑。阶段 6–8 保留为后续范围。[批次 D 验收](skills-d-verification.md)

## 6　P1 资源与版本管理

- [ ] 后端支持整包导入、文件清单、不可变版本和回退。限制解压总量、条目数和路径，拒绝越界、链接及重复目标。为已加载的版本提供 read_skill_resource，仅允许受限文本，设置单次和单轮预算。补充 Profile 授权配置。
- [ ] 前端展示文件清单、版本差异、回退确认、可用 Profile 和资源读取记录。更新后重新确认，保留在用版本。
- [ ] 测试覆盖损坏包、资源越界、超限、回退并发、版本固定、阶段工具过滤和无工具降级。验收以引用清单的评审技能为例，未请求的资料不进入模型上下文。

第三方来源的拆分建议见[目录发现与 Registry 接入分析](skills-third-party.md)。只读目录和远程检索可先验证，完整安装依赖本阶段的资源与版本能力。

## 7　P1 自动选择

- [ ] 后端仅为允许工具调用且显式开启自动模式的会话公布有限元数据。load_skill 复用已有解析、审计和预算。手动选择时禁用自动追加。限制重复加载与单轮次数，允许不选。
- [ ] 前端提供自动开关、快捷搜索、加载来源和失败原因。管理端允许逐项关闭自动使用。
- [ ] 固定模型测试无关请求、近似技能、重复调用、禁用、阶段限制和手动优先。用同一组有标注任务对比手动与自动的误选、漏选、额外 token 及延迟。试点前约定可接受阈值，未达标保持默认关闭。

## 8　P2 独立试点

| 方向 | 后端 | 前端 | 试点验收 |
| --- | --- | --- | --- |
| 远程来源与远端 Agent | 区分远程目录读取与向远端发送内容，增加协议协商 | 展示来源、发送范围和不可用原因 | 不兼容时不传正文，断连不越权回退 |
| 工作流与组合 | 阶段绑定、顺序、冲突和总预算 | 阶段选择、冲突说明 | 阶段间不串用，恢复顺序一致 |
| 团队分发 | 先完成身份与权限隔离，再做同步、审核和审计 | 版本发布与授权视图 | 跨主体隔离、撤销与回退 |
| 脚本执行 | 独立隔离环境、审批、限额与取消 | 显示所需权限、执行进度与结果 | 未授权不可运行，超时可终止，无隔离环境时关闭 |
