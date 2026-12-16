# MinGo.Agents 增加 Skills 支持的调研与优先级

本文保留本地 Server、Web 和可嵌入 SDK 的设计依据。P0 手动选择已实现并通过本地验收，真实模型抽查与外部试用待执行。P1、P2 仍待排期。[分阶段实施计划](skills-implementation-plan.md) · [交付审查](skills-g-verification.md)

## 首版决策

首版交付手动选择。维护者向应用技能库导入代码评审指引，或将它放进已绑定项目，用户从设置预览并启用，再在对话中选择技能并输入任务。发送前能确认来源，发送后能查到这轮加载的版本。下一轮未选时不再注入正文。自动选择和分发按后续试用结果排期。

项目规则 AGENTS.md 适合持续生效的约束，Skill 适合按任务加载的流程，工具和 MCP 提供实际操作能力。启用表示允许选择，加载表示内容已进入本轮上下文，两者都不能证明模型遵循了流程，也不授予工具权限。

[Agent Skills 格式规范](https://agentskills.io/specification)定义了包含 SKILL.md 的目录，文件以 YAML 声明名称和描述，正文使用 Markdown，可附带 references、assets 和 scripts。[客户端接入指南](https://agentskills.io/client-implementation/adding-skills-support)建议逐步加载元数据、正文和资源。MinGo P0 采用单文件和单轮单选。管理预览显示已声明的兼容性和工具信息，包内资源和脚本能力留在后续阶段。

## 模块和交付顺序

| 优先级 | 方向 | 模块与交付物 | 排序依据 |
| --- | --- | --- | --- |
| P0.1 | 共用 | 目录解析与诊断。统一索引应用库和可选项目来源。项目来源扫描绑定工作区下的 .agents/skills/<name>/SKILL.md，生成描述、稳定 ID、内容摘要和错误列表 | 保证管理页与执行端看到同一份清单 |
| P0.2 | 管理 | 应用库支持单文件导入、移除和启停。项目来源支持刷新。两者均可预览并显示变更及无效原因 | 用户能检查将发送给模型的内容，并撤销后续使用 |
| P0.3 | 使用 | 本轮显式选择。输入框选择器、可移除标签、提交校验、预算检查、运行快照、恢复和加载记录 | 能确定性地验证结果，无需依赖模型选对技能 |
| P1 | 使用 | 按需读取包内文本资料，增加资源限额、版本校验和审计 | 支持带评审清单、模板的真实项目 |
| P1 | 管理 | 整包导入、更新差异、版本回退、可视化 Profile 授权管理 | 多项目共享时才需要解决来源、重名和版本问题 |
| P1 | 使用 | 可选自动匹配、手动优先、加载原因和失败反馈，补充 / 快捷搜索 | 有稳定手动基线后才能量化误选和漏选 |
| P2 | 管理 | 在线编辑、Git 同步、组织分发、批量策略与使用统计 | 取决于维护频率和协作需求 |
| P2 | 使用 | 多技能组合、工作流阶段绑定、远端能力协商、隔离脚本执行 | 分别涉及冲突处理、协议兼容和执行隔离，独立立项 |

P0.1 至 P0.3 构成同一条使用路径。P1 的资源读取和应用级管理可独立交付。

## 无工作区的 Harness 如何使用 Skills

工作区决定是否能访问项目，技能来源决定指引从哪里来，运行能力决定能完成哪些步骤。三者分别判断。无需给纯聊天会话创建临时项目或开放工作区工具。

### 公开实现对照

| 方案 | 供给和加载方式 | 对 MinGo 的启发 |
| --- | --- | --- |
| [Microsoft Agent Framework](https://learn.microsoft.com/en-us/agent-framework/agents/skills) | AgentSkillsProvider 聚合文件、内联代码、类或 MCP 来源，向模型公布目录，通过 load_skill 等工具按需加载 | SDK 可注入内存来源，应用可用私有存储。模型无需自行访问宿主目录 |
| [OpenAI Responses API](https://developers.openai.com/api/docs/guides/tools-skills) | 托管 Shell 可引用指定版本的技能或附带内联包，本地 Shell 则由应用提供路径和执行环境 | 需要文件和代码时可另配运行环境，独立于用户项目绑定 |
| [Claude API](https://platform.claude.com/docs/en/build-with-claude/skills-guide) | 在容器配置中按标识和版本指定技能，通过代码执行环境使用 | 远端适配需明确容器能力及数据发送范围，不能默认把本地包转发出去 |

### P0 解析流程

1. SDK 定义 ISkillSource，支持宿主内联注册。Server 实现应用库来源，放在应用私有数据目录，按技能名建立目录保存 SKILL.md。项目来源仅在会话绑定有效且 Harness 允许时加入。应用库按宿主权限管理，不默认跨用户共享。无工作区时不扫描进程当前目录或用户主目录。
2. 设置页通过 GET/POST /skills、GET/DELETE /skills/{id} 和 PUT /skills/{id}/state 管理应用库。项目接口仍单独保留。会话选择器统一查询 GET /sessions/{id}/skills，按来源标识区分同名项。应用已启用、当前身份有权访问、Profile 允许且执行能力满足时才可选。缺少能力时显示原因。
3. 在 RunExecution 中独立于 WorkspaceRules 分支解析选择。纯文本模式由宿主在模型调用前提供本轮正文，无需注册工具。若支持工具调用且阶段允许，后续可由 load_skill 和 read_skill_resource 通过技能 ID 读取包内资料。工具必须进入现有 ResolveTools 和阶段过滤流程，避免改变纯聊天路由。
4. 依赖项目文件、外部工具或脚本时按实际依赖判断。可由宿主清单声明必需能力，缺失则禁用并说明。任意 Markdown 的隐含依赖无法可靠推断，导入时标明仅支持正文，禁止将描述或 allowed-tools 当成授权。若远端 Harness 只有文本转发且没有受控上下文入口，默认不开放技能，待远端声明支持后再接入。

### 首版必测场景

无工作区、无工具的聊天 Profile 导入「会议纪要」后，用户粘贴会议记录并选择该技能，即可按结论、负责人、期限整理。断言不调用工作区解析器、不新增模型工具、不改变原始输入，且未向模型暴露任何项目技能。再用要求读取仓库差异的技能验证缺少能力提示。禁用应用技能后旧选择不能重新提交。

## 仓库落点

首版沿用 Server、SDK 和 Web 的分层。目录解析和运行快照通过 SDK 契约连接，Server 沿用已有模型 Provider 和工作区登记。

| 层 | 接入点 | P0 职责 |
| --- | --- | --- |
| Server | [ToolSettings](../src/Application/Server/ToolSettings.cs) 解析活动工作区和根目录，[Program](../src/Application/Server/Program.cs) 注册来源 | [SkillSettings](../src/Application/Server/SkillSettings.cs) 聚合来源和确认状态，管理及会话接口分别由 SkillManagementApi 和 SkillApi 提供 |
| SDK 契约 | [Skills](../src/Sdk/Harness.Abstractions/Skills.cs) 和 [AgentRun](../src/Sdk/Harness.Abstractions/AgentRun.cs) | 定义可选 SkillSelection、内部 SkillSnapshot 和公开加载摘要。既有调用可省略来源与选择 |
| 请求链路 | [AgentApi.StartTurn](../src/Application/Server/AgentApi.cs) → [RunHost.Submit](../src/Sdk/Hosting/RunHost.cs) → Harness | 通过可选请求参数传递选择，兼容原有重载。保留会话修订校验和执行 ID 去重，客户端不提交正文 |
| 运行与恢复 | [RunExecution](../src/Sdk/Harness/RunExecution.cs) 首次执行读取规则，恢复使用已有 run | HarnessOptions 增加可选解析接口。新运行固定内容，审批和工具预算暂停后沿用快照。验证 SQLite 往返和历史 Profile 兼容性 |
| 上下文 | [HarnessContext.ForStage](../src/Sdk/Harness/HarnessContext.cs) 拼装阶段指令，[SessionContextManager](../src/Sdk/Harness/SessionContextManager.cs) 估算上下文 | 共用同一拼装与预算逻辑。把技能作为本轮用户提供的参考资料，标注来源，低于宿主、阶段和项目规则，避免写回常驻历史 |
| Web | [SkillsPage](../src/Application/Web/src/SkillsPage.tsx)、[SkillPicker](../src/Application/Web/src/SkillPicker.tsx)、[AgentMessage](../src/Application/Web/src/AgentMessage.tsx) | 提供设置管理、单轮选择和运行记录，复用全局按钮与键盘交互 |

## 管理端如何工作

1. 设置页默认展示应用库。选择活动工作区可查询该项目库的名称、用途、状态和诊断。只扫描固定层级，跳过符号链接和重解析点，限制文件数、文件大小和 YAML 深度，拒绝 YAML 别名。单个坏文件不阻断其余条目。
2. 校验名称与父目录一致，长度 1–64，使用小写字母、数字和连字符，禁止首尾或连续连字符。描述非空、最多 1024 字符。`allowed-tools` 供展示，宿主可通过 MinGo 元数据声明必需工具。预览按纯文本显示，不加载外部资源。
3. 新发现默认禁用。应用库启用记录绑定库内 ID 和内容摘要，项目记录另绑定工作区身份和相对目录。文件变化后显示「待重新确认」，移除后不可选。刷新仅重新扫描，不删除源文件。后续同名来源并列展示，按 ID 选择，禁止静默覆盖。
4. 通过 `GET /api/workspaces/{id}/skills` 和 `GET /api/workspaces/{id}/skills/{skillId}` 查询，通过 `PUT /api/workspaces/{id}/skills/{skillId}/state` 更新启停。刷新重新扫描目录，写入必须带预览时的摘要，变更返回 409。会话只收到已确认版本的必要元数据。

## 使用端如何工作

- **显式选择**。通过 GET /sessions/{id}/skills 获取当前会话可选项。切换会话或工作区后重新验证选择，未绑定时仍显示应用库。POST /sessions/{id}/turns 增加可选字段 skill，包含 id 和 digest。仍要求任务文本或附件。发送成功后清空标签，失败保留供修正。
- **运行校验**。由服务端根据会话重新确定来源与授权，仅项目来源要求验证工作区，所有来源均校验状态、身份和摘要，对同一份已读取字节计算摘要并生成快照。失效时阻止本次发送并提示刷新，禁止悄悄跳过或换版。超预算提示缩短正文或取消选择。重复执行 ID 不重新加载文件。
- **加载反馈**。运行记录区分手动选择、已加载和加载失败，显示名称、来源和摘要短码。公开运行视图、SSE 和日志不直接输出快照正文或技能及项目规则的物理路径。管理预览提示正文会发给当前模型。禁用阻止新加载，已暂停运行保留原版本，紧急撤销需取消运行。工作区身份和工具权限仍按恢复策略检查。
- **自动选择（P1）**。仅向模型提供已启用且允许自动使用的名称和描述。模型请求 load_skill(id) 时复用同一校验与审计，限制单轮次数和总预算。显式选择时关闭自动选择。无工具调用能力的模型保留手动入口。无关任务应允许零加载。
- **资源与脚本**。P1 提供按包相对路径读取受限文本的能力，拒绝越界、链接和版本漂移。P0 不自动执行脚本。已有工作区工具可能独立读取文件，禁用技能仅控制技能加载通道，敏感文件访问仍需工作区策略约束。

## 发布验收

| 场景 | 通过条件 |
| --- | --- |
| 正常使用 | 用固定测试模型捕获请求。未选时无正文，选中时每次模型请求只有一份本轮指引，下轮不再主动注入。原始用户消息保持不变 |
| 管理与隔离 | 坏 YAML、重名、链接越界、跨工作区 ID、预览后改写、禁用后提交均有明确反馈，其他合法条目可用 |
| 持久化 | 暂停后修改文件并重启，恢复仍用原快照。重复提交不产生第二次运行，公开响应无快照原文 |
| 回归 | 覆盖 CoreContracts、ProfileCompatibility、Server API 和 Web 选择流程。旧客户端、旧会话、无工作区和无技能配置保持原行为 |
| 实际效果 | 用同一批评审任务对照无技能与手动加载，按清单检查输出覆盖率与额外 token。P1 再加入相似技能和无关任务，记录误加载率、漏选率和延迟 |

真实模型抽查可用会议纪要和只含 Markdown 的代码评审技能，分别检查纪要结构及评审的文件位置、影响和复现依据。结果用于决定下阶段优先验证资料读取或跨项目共享。[本地验收与待办](skills-f-verification.md) · [试用与回退说明](skills-operations.md)
