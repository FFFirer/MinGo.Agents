# MinGo.Agents

使用 .NET 10 的可嵌入 Agent 运行时和 ASP.NET Core 独立服务。配置并启用模型后即可开始对话。

[SDK 模块关系](src/Sdk/README.md) · [MIT License](LICENSE)

## 项目架构

SDK 位于 `src/Sdk`，Application 位于 `src/Application`。依赖从 Application 指向 SDK。嵌入宿主通过 `AgentRuntime` 的 `harnesses` 参数显式注册预设。独立应用在 Server 装配 Research、Research Brief 和 Coding。

- Pi Coding Agent 的 SDK 暴露进程内会话、模型和工具，调用方可以订阅运行事件。这里用 `AgentRuntime` 和 `IAsyncEnumerable<AgentEvent>` 提供对应的进程内入口，存储通过 `ISessionStore` 注入。[Pi Coding Agent SDK](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/sdk.md)
- OpenCode v2 把服务端能力通过面向资源的客户端和事件流暴露给交互层。这里将模型与会话作为 HTTP 资源，Web UI 使用同一套公开 API，通过 SSE 读取每轮事件。[OpenCode v2 官方仓库中的客户端说明](https://github.com/anomalyco/opencode/blob/dev/packages/core/src/plugin/skill/opencode.md)
- 最小闭环是选择模型 → 创建或恢复会话 → 提交消息 → 流式返回文本及工具事件 → 持久化本轮 → 继续对话。会话可在空闲时切换模型，可使用内存、JSON 或 SQLite 存储，支持宿主注册工具及查询运行记录。

| 模块 | 职责 |
| --- | --- |
| [Core](src/Sdk/Core) | 单次模型调用契约、模型与工具循环、预算、检查点快照和遥测。 |
| [Harness.Abstractions](src/Sdk/Harness.Abstractions) | 会话、运行、计划定义、公开事件和存储提交契约。 |
| [Harness](src/Sdk/Harness) | 组合模型与工具，执行阶段、审批和恢复；提供内存及 JSON 会话存储。 |
| [Harness.Sqlite](src/Sdk/Harness.Sqlite) | 可选 SQLite 会话存储及历史 JSON 导入；仅依赖 Harness.Abstractions。 |
| [Skills](src/Sdk/Skills) | 可选的内联技能来源、目录扫描和 SKILL.md 解析。 |
| [Invocation](src/Sdk/Invocation) | 完整 Agent 调用契约、持久化调用认领和 HTTP 后端，不依赖 Harness 或 Hosting。 |
| [Orchestration](src/Sdk/Orchestration) | 工作流依赖排序、输出映射、路由和恢复；执行仅依赖 Invocation，存储通过 IWorkflowStore 注入。 |
| [Hosting](src/Sdk/Hosting) | 后台运行、取消、事件回放、查询及本地 Invocation 后端。 |
| [Providers](src/Sdk/Providers) | 供应商、认证、模型发现和协议适配，冻结路由配置及协议注册表。 |
| [Providers.ExtensionsAI](src/Sdk/Providers.ExtensionsAI) | 可选 IChatClient 适配；工具执行仍由 Core 管理，支持显式声明的附件和客户端所有权。 |
| [Tools](src/Sdk/Tools) | 工作区、网页和 MCP 工具，宿主提供目录、HTTP 客户端及访问配置。 |
| [Server](src/Application/Server) | 装配 SDK，提供 HTTP/SSE、凭据管理、设置和静态文件。 |
| [Web](src/Application/Web) | 消费 HTTP/SSE，提供会话、技能、工具、模型及用量界面。 |
| [Embedded](examples/Embedded) | 使用 Hosting、Harness、Providers 的进程内示例。 |

依赖关系、每项改造的方向与原因、SDK 迁移方式和验证结果见[核心实现重构说明](docs/core-refactoring.md)。AgentResearch 仅作为设计参考，项目不引用或依赖它。

基础能力、产品能力、适用场景及端到端操作示例，见[能力总览与典型使用场景](docs/capabilities-and-scenarios.md)，覆盖专用预设、审批与核对、工作区切换、混合 Agent 编排及用量排查。

AgentResearch 对照的 10 类能力已按阶段实施并验收，交付范围、依赖、验收证据和剩余限制见[能力差距分阶段实现计划](docs/capability-gap-implementation-plan.md)。

## 结构化提问与审批

新建本地会话时，通用、Coding、Research 和 Research Brief 的取证阶段提供 `request_user_input`。已保存会话沿用创建时的工具计划。工具一次询问 1～3 题，支持 `single`、`multiple`、`text`，推荐选项需用户主动选择。用户在会话底部回答，审批卡片可单独批准或拒绝并填写说明。工作流的待回答步骤可跳转至参与会话，回答后推进查询即可。

嵌入式宿主将 `UserInput.Tool` 加入 HarnessBuilder 的 AddTools，预设的工具名单包含 `UserInput.Name`。收到 `interaction_required` 后读取会话中对应 Run 的待处理交互。以下示例回答一题，保存决定与继续原 Run 可以分开执行。

```csharp
var item = run.Interactions.Single(i => i.Status == "pending");
var submission = new InteractionSubmission(Guid.NewGuid(), item.Revision, "answer",
    [new QuestionAnswer("scope", ["current_project"])]);
var (receipt, replay) = await runtime.AcceptInteractionAsync(sessionId, run.Id, item.Id, submission, ct);
if (!replay)
{
    await foreach (var update in runtime.ContinueAsync(sessionId, run.Id, receipt.InteractionRevision, ct))
        Console.WriteLine(update.Type);
}
```

HTTP 客户端通过 `GET /api/sessions/{sid}/runs/{rid}/interactions` 获取待办，在该路径追加 `/{iid}/responses` 提交 JSON。回答使用 `kind=answer` 与 `answers`，审批使用 `approve` 或 `reject` 与可选 `reason`。断线重试保留原 submissionId。202 表示决定已记录，200 返回重复提交的回执，409 时重新读取会话。重启后已记录且暂停的运行可 POST `/{iid}/continue`，待处理请求可 POST `/{iid}/cancel?revision={revision}` 取消本轮。详见[示例和恢复规则](docs/human-interaction-design.md)。

升级前请备份会话。含有交互记录的 JSON 和 SQLite 快照使用版本 2，旧程序无法读取这些快照。请勿将旧版本指向已升级的数据目录。

## SDK 发布

仅推送版本标签时触发 [SDK 发布流程](.github/workflows/sdk-release.yml)，例如 `git push origin v1.2.3`。支持 `v1.2.3` 和 `v1.2.3-rc.1`，前缀 `v` 可省略。推送分支、删除标签或发布已有标签的 GitHub Release 均不会发布 SDK。

工作流将 `src/Sdk` 下的各模块统一打包一次，随后两个独立任务使用同一批 `.nupkg`。一个任务使用 `GITHUB_TOKEN` 发布到 [GitHub Packages](https://nuget.pkg.github.com/FFFirer/index.json)，另一个通过 OIDC 可信发布推送到 NuGet.org。仅当执行时已有对应的 GitHub Release 才上传附件，之后创建 Release 不会自动补传。

NuGet.org 可信发布策略应匹配仓库 `FFFirer/MinGo.Agents` 和文件名 `sdk-release.yml`，Environment 留空。将 NuGet.org 用户名设置为仓库 Actions 变量 `NUGET_USER`。工作流通过 `NuGet/login` 获取短期密钥，无需保存长期 API Key。

预发布请使用带预发布后缀的标签，包版本取自标签，GitHub 的预发布勾选项不会自动添加后缀。重跑会替换同名 Release 附件，两个包源均跳过重复版本。修正已发布的包时请使用新版本。

## 独立运行

模块迁移顺序、依赖方向和各阶段验收条件见[项目结构重构设计](docs/project-structure.md)。

```powershell
npm --prefix src/Application/Web ci
npm --prefix src/Application/Web run build
dotnet run --project src/Application/Server
```

访问 [MinGo Agent](http://127.0.0.1:5080)。首次使用时，在模型设置中添加提供商并启用至少一个模型，再返回新会话发送消息。服务默认监听回环地址，面向本机单用户，会话目录默认为服务内容根目录下的 `data/harness-sessions`。通过 `Agent__SessionDirectory` 可以覆盖目录。每个目录由一个运行时实例独占写入。

## 技能

打开 **设置 → 技能**，导入 `SKILL.md` 或查看已绑定工作区的技能。预览并启用具体版本后，在对话输入框的「选用技能」中选择。应用库可用于无工作区的本地会话。项目技能只在绑定该工作区的受支持本地会话中使用。正文更新后需重新预览并启用。

每次选择只用于本轮。正文作为参考材料发送给所选模型，公开运行记录保留名称、来源和摘要。技能声明可以要求会话已有的工具，工具权限仍由宿主和会话决定。应用库位于 `data/skills`，项目库位于工作区的 `.agents/skills`，启停确认存放在 `data/skills.settings.json`。试用开关、暂停运行取消和恢复步骤见[技能管理与回退](docs/skills-operations.md)。

## 前端开发

前端位于 `src/Application/Web`，使用 Vite、SolidJS、TypeScript、Tailwind CSS 和 daisyUI，以客户端渲染为主。需要 Node.js 20.19+ 或 22.12+。启动 API 后，在另一终端运行 `npm --prefix src/Application/Web run dev`，打开 Vite 打印的地址。Vite 会将 `/api` 请求代理到本地的 ASP.NET Core 服务（默认 `http://127.0.0.1:5080`，可通过 `MINGO_API_ORIGIN` 覆盖）。生产构建后执行 `dotnet publish src/Application/Server` 会将 `src/Application/Web/dist` 打包到服务的静态目录。

也可将 `src/Application/Web/dist` 部署在站点根目录。静态服务器须将页面路径回退到 `index.html`，并将同源 `/api/` 反向代理到 ASP.NET Core。代理应关闭 SSE 响应缓冲。保留静态资源和 API 的 HTTP 错误状态。会话使用 `/sessions/{id}`，用量轮次使用 `/settings/usage/sessions/{sessionId}/runs/{runId}`，刷新或分享链接可直接回到该层。

PWA 使用 HTTPS 或 localhost。Service Worker 缓存应用外壳和版本化构建资源。会话、设置、凭据和 SSE 均在线获取。

| 页面 | 路径 |
| --- | --- |
| 新会话 | `/` |
| 已有会话 | `/sessions/{id}` |
| 技能管理 | `/settings/skills` |
| 模型提供商列表 | `/settings/providers` |
| 新增提供商 | `/settings/providers/new` |
| 编辑提供商 | `/settings/providers/{id}/edit` |

## UI 消息提醒规范

按操作结果和用户需要采取的行动选择级别。同一次操作在同一个区域更新反馈，例如在模型清单旁依次显示刷新中和刷新结果。

| 级别 | 使用场景 | 展示与结束条件 |
| --- | --- | --- |
| 信息 `info` | 中性状态变化，例如用户主动停止生成 | 在相关区域显示，下一次操作开始时清除 |
| 成功 `success` | 操作已得到确认，且需要明确反馈，例如连接测试通过、模型清单刷新完成 | 在触发操作附近显示，下一次操作开始时清除。结果已通过界面变化明确体现时，可省略额外提醒 |
| 警告 `warning` | 操作可以继续，但结果有缺失或限制，例如只识别了部分模型 | 在受影响区域持续显示，说明具体限制及可采取的行动，条件解除后清除 |
| 错误 `error` | 操作失败或后续流程被阻塞，例如请求失败、生成中断 | 在操作区域或受影响的消息旁显示，说明失败事项和可行的恢复动作。保留输入和已返回的内容，直到重试、问题解决或离开当前区域 |

### 实现约定

- **状态与级别**。在现有 `src/Application/Web/src/feedback.ts` 统一管理反馈文案、视觉级别和无障碍属性。`loading` 表示进行中，用于刷新和生成等异步操作。开始新操作时替换旧反馈，结束时切换到相应级别或清空。异步响应只能更新其所属操作和区域，避免切换会话或提供商后显示过期结果。
- **展示位置**。字段校验显示在字段旁，并用 `aria-describedby` 关联文案。表单提交、模型刷新和对话生成分别在各自区域展示。只有影响整个页面的故障才使用页面顶部横幅。每个区域保留一个当前操作反馈位置，减少重复播报。
- **播报与焦点**。信息、成功和警告使用预先挂载的 `role="status"` 区域。需要立即处理的错误用 `role="alert"` 播报一次。对正在更新的内容区域设置 `aria-busy`，结束后清除。常规反馈保持当前焦点，提交校验失败时将焦点定位到首个无效字段。颜色搭配清晰文案，必要时辅以图标。
- **确认与恢复**。删除会话、移除提供商、放弃未保存修改属于操作前确认，沿用现有确认流程，明确对象和后果。操作失败时提供适用的下一步，例如重试或检查连接配置。界面文案使用可读的错误信息，避免直接展示堆栈、密钥或上游响应原文。

## 接入真实模型

在 **设置** 左侧添加或切换提供商，右侧管理该实例的认证、最大输出令牌数、工具调用开关和可用模型。同一类型可添加多个实例，每个实例使用不同的提供商 ID。支持 OpenAI、DeepSeek、OpenCode Zen、OpenCode Go、DashScope 四个地域预设和自定义 OpenAI 兼容服务。DashScope 专用分页、已核对的容量快照和可选 IChatClient SDK 入口见 [提供商接入说明](docs/provider-expansion.md)。

打开已保存的提供商详情会自动刷新模型，也可以手动刷新。同一实例的并发刷新共享一次请求。最近成功的清单保存在 `data/providers.json.models`，其中包含上游声明或适配器推断的协议，以及上游提供的流式、工具、输入模态和令牌限制信息。部分清单或请求失败时继续使用上次成功的快照。成功刷新后，上游已移除的模型会退出新会话选择，手动模型和用户的启用设置会保留。新发现的模型默认未启用。OpenCode Go 使用独立的订阅端点，Zen 使用 Console 按量计费端点。OpenCode 免费对话模型仅供官方客户端使用。[OpenAI 模型清单](https://developers.openai.com/api/reference/resources/models/methods/list) · [DeepSeek 模型清单](https://api-docs.deepseek.com/api/list-models/) · [OpenCode 模型清单](https://opencode.ai/docs/console/api/models/)

新模型默认使用协议列表中的第一项。已有的默认协议在同步后仍受支持时会保留，也可在设置中调整。当前会话以文本流为输入输出路径。默认协议不能流式处理文本时，运行时会在已声明的协议中选择可用协议。启用工具时，运行时会避开明确不支持工具的协议。如果所有可用协议均不支持工具，当前轮只生成文本。

在提供商设置中可以保存、替换或移除 API 密钥。服务使用 ASP.NET Core Data Protection 对凭据加密，密文位于 `data/credentials`，用户配置位于 `data/providers.json`。Windows 使用当前服务账号的 DPAPI 保护 `data/credential-keyring` 中的密钥环。同一服务账号需要保留密钥环才能在重启后继续解密。

自定义提供商选择 **OpenAI 兼容**。启用基础地址后，从该地址推导 `/chat/completions`、`/responses` 和 `/models`，也可为每个接口指定同源地址。已有的完整 Chat Completions 地址可继续使用。兼容实例可使用匿名、Bearer 或 `x-api-key`，带密钥的远程地址需要 HTTPS。仅提供推理接口的实例可以关闭模型发现，再手动录入模型 ID 和协议。「测试连接」可以检查模型清单，也可以选择一个已启用的模型发送短推理请求。模型表格可展开查看各协议的能力和来源，会话标题区显示已绑定的协议。

提供商注册表集中声明内置类型、默认端点、可用协议和请求参数。服务端用同一注册表创建推理客户端，并通过 `GET /api/settings/provider-types` 向网页发布这些定义。运行时根据首选协议和本轮工具需求选择支持文本流式输出的路由。

保存后的目录立即更新新会话的模型选择。历史会话继续绑定原模型，移除该模型后仍可查看会话。首次启动时会导入宿主的 `Agent:Providers` 配置，默认提供 OpenAI 和 DeepSeek 两个实例。配置密钥后可刷新模型列表并启用所需模型。宿主可用 `Kind` 指定提供商类型，省略时按 `compatible` 处理。已有的 `data/providers.json` 优先于宿主配置。此前通过环境变量配置的 API 密钥需要在设置中重新录入。

## 嵌入运行

```powershell
$env:MINGO_MODEL_ENDPOINT = "http://127.0.0.1:1234/v1/chat/completions"
$env:MINGO_MODEL_ID = "your-model-id"
dotnet run --project examples/Embedded -- "第一轮" "请总结上一轮"
```

将端点和模型 ID 替换为实际值。需要认证时，通过 MINGO_MODEL_API_KEY 提供密钥。宿主引用 Harness，构造 `AgentRuntime` 并传入会话存储、提供商和模型目录。调用 `CreateAsync` 新建会话，或用 `GetAsync` 和已有 ID 找回会话。枚举 `RunAsync` 接收事件，传入取消令牌可停止生成。嵌入调用者负责管理提供商 `HttpClient` 的生命周期。

如需体验内嵌会议纪要技能，设置 `$env:MINGO_ENABLE_MEETING_NOTES_SKILL = "1"` 后运行示例并传入两轮提示。第一轮从宿主技能清单取 ID 和摘要，通过 `RunTurnInput.Skill` 选择。第二轮使用普通提交。用合成会议记录试用，并按所选模型端点的数据政策处理正文。

## Harness 预设

新建会话可选择通用、Research、Research Brief 或 Coding。会话保存预设 ID，恢复后继续使用该预设。没有预设 ID 的会话使用通用行为。

| 预设 | 工具注册名 | 工具轮数 |
| --- | --- | --- |
| Research | `web_search`、`web_fetch`、`workspace_list`、`workspace_search`、`workspace_read` | 8 |
| Research Brief | 同 Research，仅收集证据阶段可用 | 8 + 0 |
| Coding | `workspace_list`、`workspace_search`、`workspace_read`、`workspace_edit`、`workspace_check` | 12 |

在 **设置 → 工具清单** 可查看所有内置工具及可用状态。选择 Research 或 Coding 工具即可编辑所属组的配置。保存后，新一轮会话使用更新后的配置，进行中的轮次继续使用启动时的工具。设置通过 Data Protection 加密保存在服务数据目录中，API 仅返回密钥是否已设置。

也可用启动服务器的环境变量提供初始配置。通过界面保存后，已保存的配置优先。

| 环境变量 | 启用的能力 |
| --- | --- |
| `Agent__Tools__Research__BraveApiKey` | 使用 Brave Search 返回来源标题、URL 和摘要。将密钥保留在环境变量中。 |
| `Agent__Tools__Research__AllowedHosts__0` | 允许读取指定 HTTPS 主机的文本或 HTML。按需添加 `__1` 等条目，填写精确主机名。重定向返回失败。 |
| `Agent__Tools__Coding__WorkspaceRoot` | 列出、搜索和读取指定目录中的文件。相对路径以服务内容根目录为基准。 |

在 **设置 → 工作区** 启用 Workspace Feature，可添加多个目录。新增工作区默认可用于会话。新建 Research 或 Coding 会话时可选择一个工作区，绑定随会话保存。已有空闲会话也可更换或清除工作区，下一次新 Run 生效；运行、审批、暂停和待核对时禁止修改，恢复继续使用原绑定和规则快照。SDK 与 API 的修订、兼容约定见 [会话工作区绑定](docs/session-workspace-binding.md)。Research 只允许列出目录、搜索内容和读取文件。内置 Coding 预设允许调用 `workspace_edit`，编辑仍要求提供读取结果中的版本哈希。Agent 可通过 `workspace_check` 选择 .NET 或 npm 的构建或测试，并传入工作区内的目标路径。检查进程继承服务权限，可执行项目自己的构建逻辑。停用工作区或关闭 Feature 后，新一轮将无法调用相应工具。

服务器也可通过依赖注入注册扩展工具。嵌入宿主可通过 `AgentRuntime` 的 `tools` 和 `harnesses` 参数提供工具和预设，通过 `CreateAsync(modelId, title, harnessId, ct: ct)` 创建会话。预设按注册名限制工具，工具结果继续写入结构化运行记录。

### 阶段编排

`HarnessDefinition.Stages` 按声明顺序执行。每个阶段有自己的指令、工具白名单和轮数上限，所有阶段沿用会话的模型。阶段工具须属于预设白名单，阶段轮数之和须在预设上限内。此前阶段的文本作为参考材料交给后续阶段，最后一个阶段流式返回答复并写入对话历史。Research Brief 使用「收集证据 → 撰写简报」两阶段。

`GET /api/harnesses` 返回阶段定义，SSE 通过 `stage_start` 和 `stage_done` 报告进度。运行详情保存阶段状态、时间以及模型和工具调用对应的 `stageId`。取消或中断会结束本轮并保留已记录的执行信息。

## HTTP API

`/api/settings` 下的端点仅接受本机回环请求。下表按域分组，路径参数沿用 ASP.NET Core 路由语法。

设置与提供商：

| 请求 | 用途 |
| --- | --- |
| `GET /api/settings/providers` | 查看提供商、模型和密钥配置状态 |
| `GET /api/settings/provider-types` | 列出可用的提供商类型 |
| `GET /api/settings/providers/{id}` | 读取单个提供商配置 |
| `POST /api/settings/providers` | 新增提供商实例 |
| `PUT /api/settings/providers/{id}` | 更新提供商实例 |
| `DELETE /api/settings/providers/{id}` | 删除提供商实例 |
| `POST /api/settings/providers/test` | 测试提供商的连接与凭据 |
| `POST /api/settings/providers/discover` | 从上游发现可用模型 |
| `GET /api/settings/providers/{id}/models` | 从上游获取指定提供商的模型和协议元数据 |
| `PUT /api/settings/providers` | 保存提供商和模型目录 |
| `PUT /api/settings/providers/{id}/credential` | 保存或移除提供商密钥 |
| `GET /api/settings/tools` | 查看内置工具及可用状态 |
| `GET /api/settings/tools/configuration` | 读取工具配置 |
| `PUT /api/settings/tools/configuration` | 保存工具配置 |
| `GET /api/settings/tools/mcp` | 列出托管 MCP 条目 |
| `POST /api/settings/tools/mcp` | 新增托管 MCP 条目 |
| `PUT /api/settings/tools/mcp/{id}` | 更新托管 MCP 条目 |
| `POST /api/settings/tools/mcp/{id}/refresh` | 刷新托管 MCP 条目 |
| `DELETE /api/settings/tools/mcp/{id}` | 删除托管 MCP 条目 |
| `GET /api/settings/workspaces` | 列出工作区 |
| `POST /api/settings/workspaces` | 添加工作区 |
| `PUT /api/settings/workspaces` | 编辑工作区 |
| `GET /api/settings/workspaces/validate-directory` | 校验目录是否可用 |
| `GET /api/settings/workspaces/directories` | 浏览目录候选项 |

模型与会话：

| 请求 | 用途 |
| --- | --- |
| `GET /api/models` | 列出可选模型 |
| `GET /api/harnesses` | 列出 Harness、默认项及声明的工具范围 |
| `GET /api/harness-components` | 列出可组合的 Harness 组件 |
| `GET /api/workspaces` | 列出会话可选的工作区 |
| `GET /api/sessions` | 按更新时间返回会话摘要，可按 `harnessId` 过滤 |
| `POST /api/sessions` | 根据 `{ modelId, harnessId, title?, workspaceId? }` 创建会话 |
| `GET /api/sessions/{id}` | 读取会话及已提交消息 |
| `PATCH /api/sessions/{id}` | 根据 `{ title }` 重命名 |
| `DELETE /api/sessions/{id}` | 删除会话 |
| `PATCH /api/sessions/{id}/model` | 切换会话模型、推理强度或协议 |
| `PATCH /api/sessions/{id}/workspace` | 更换或清除会话的工作区绑定 |
| `PATCH /api/sessions/{id}/configuration` | 修改上下文预算或输出预留 |

执行、上下文与交互：

| 请求 | 用途 |
| --- | --- |
| `POST /api/sessions/{id}/turns` | 提交 `{ text, executionId }`，接受后返回 202 |
| `POST /api/attachments` | 上传附件，按查询参数 `name` 命名并返回临时标识 |
| `GET /api/sessions/{id}/execution` | 查询正在执行的任务 |
| `GET /api/sessions/{id}/executions/{executionId}` | 查询指定执行的状态 |
| `GET /api/sessions/{id}/executions/{executionId}/events?offset=0` | 订阅 SSE，可从已处理事件数继续 |
| `POST /api/sessions/{id}/executions/{executionId}/steer` | 向正在执行的运行追加纠偏消息 |
| `POST /api/sessions/{id}/executions/{executionId}/stop` | 显式停止指定执行 |
| `POST /api/sessions/{id}/runs/{runId}/decision` | 提交 `{ id, revision, approved, executionId }` 继续审批后的执行 |
| `POST /api/sessions/{id}/runs/{runId}/continue` | 继续暂停的运行 |
| `GET /api/sessions/{id}/runs/{runId}/recovery` | 读取中断或结果未知时的恢复信息 |
| `POST /api/sessions/{id}/runs/{runId}/reconcile` | 提交工具结果核对结论并继续 |
| `GET /api/sessions/{id}/runs/{runId}/tools/{reference}/result` | 分页读取工具结果 |
| `GET /api/sessions/{id}/runs/{runId}/interactions` | 列出待处理的交互与审批 |
| `GET /api/sessions/{id}/runs/{runId}/interactions/{iid}` | 读取单个交互 |
| `POST /api/sessions/{id}/runs/{runId}/interactions/{iid}/responses` | 提交回答或审批决定 |
| `POST /api/sessions/{id}/runs/{runId}/interactions/{iid}/continue` | 重启后继续已记录决定的运行 |
| `POST /api/sessions/{id}/runs/{runId}/interactions/{iid}/cancel?revision={revision}` | 取消待处理的交互 |
| `GET /api/sessions/{id}/context` | 读取上下文基础快照 |
| `PATCH /api/sessions/{id}/context/policy` | 保存自动压缩策略 |
| `POST /api/sessions/{id}/context/compress` | 手动压缩上下文 |

技能与注册表：

| 请求 | 用途 |
| --- | --- |
| `GET /api/sessions/{id}/skills` | 列出会话可用技能 |
| `POST /api/sessions/{id}/runs/{runId}/cancel?revision={revision}` | 取消暂停中的技能运行 |
| `GET /api/skills` | 列出应用技能库 |
| `GET /api/skills/libraries` | 读取应用技能来源 |
| `POST /api/skills/refresh` | 重新扫描应用技能来源 |
| `POST /api/skills` | 导入技能 |
| `GET /api/skills/{id}` | 读取单个技能 |
| `PUT /api/skills/{id}/state` | 启用或停用应用技能版本 |
| `DELETE /api/skills/{id}` | 移除应用技能 |
| `GET /api/workspaces/{workspace}/skills` | 列出工作区技能 |
| `GET /api/workspaces/{workspace}/skills/libraries` | 读取工作区技能来源 |
| `POST /api/workspaces/{workspace}/skills/refresh` | 重新扫描工作区技能来源 |
| `GET /api/workspaces/{workspace}/skills/{id}` | 读取单个工作区技能 |
| `PUT /api/workspaces/{workspace}/skills/{id}/state` | 启用或停用工作区技能版本 |
| `GET /api/skill-registries` | 列出启用的技能注册表 |
| `GET /api/skill-registries/{registryId}/search` | 搜索注册表中的技能 |
| `GET /api/skill-registries/{registryId}/items` | 读取注册表条目 |
| `POST /api/skill-registry-previews` | 生成注册表技能安装预览 |
| `POST /api/skill-packages` | 安装已预览的注册表技能 |
| `GET /api/skill-packages/{id}` | 读取已安装的注册表技能 |
| `PUT /api/skill-packages/{id}/active` | 切换启用的注册表技能版本 |
| `DELETE /api/skill-packages/{id}` | 移除注册表技能 |

工作流、远端 Agent 与用量：

| 请求 | 用途 |
| --- | --- |
| `GET /api/settings/workflows/agents` | 列出可参与工作流的 Agent |
| `GET /api/settings/workflows/components` | 列出工作流组件 |
| `POST /api/settings/workflows/tasks` | 创建任务编排 |
| `POST /api/settings/workflows/delegate` | 提交委派 |
| `POST /api/settings/workflows` | 用旧 JSON 数组创建步骤计划 |
| `GET /api/settings/workflows/{id}` | 读取工作流详情 |
| `POST /api/settings/workflows/{id}/actions` | 推进任务动作 |
| `POST /api/settings/workflows/{id}/advance` | 按依赖推进步骤 |
| `POST /api/settings/workflows/{id}/resume` | 继续暂停步骤 |
| `GET /api/agents` | 列出完整远端 Agent 目录 |
| `POST /api/sessions/{id}/remote/turns` | 向远端 Agent 会话提交消息 |
| `POST /api/sessions/{id}/remote/runs/{runId}/refresh` | 按原标识刷新远端运行 |
| `POST /api/sessions/{id}/remote/runs/{runId}/commands` | 向远端运行提交命令 |
| `POST /api/sessions/{id}/remote/runs/{runId}/resolution` | 提交远端人工核对结论 |
| `GET /api/usage` | 按时间、模型、提供商或会话聚合用量 |
| `GET /api/usage/calls/{callId}` | 读取单次模型调用详情 |
| `GET /api/sessions/{sessionId}/runs/{runId}` | 读取指定运行的用量与调用明细 |

事件保留 `type` 和 `text`，运行时事件包含 `runId`；容量不足的错误事件在 `code` 中给出 `provider_capacity` 或 `global_capacity`。新增 `run_start` 和 `tool_start`，工具开始及结果事件带结构化 `execution`。同一会话只接受一个正在执行的生成或修改操作，冲突时返回 HTTP 409。浏览器停止或断开连接时，服务取消尚在运行的生成。成功的用户消息和助手回复一起写入会话文件。失败时本轮不进入后续模型的对话上下文，运行记录仍可通过会话详情的 `runs` 查询。

在同一个聊天页面切换会话时，已开始的生成会继续运行。停止按钮只取消当前会话的生成。

Server 默认允许全局同时执行 8 轮，每个提供商同时执行 4 轮。可通过 `Agent:Concurrency:MaxActiveTurns`、`Agent:Concurrency:DefaultMaxActiveTurnsPerProvider` 和 `Agent:Concurrency:Providers:<providerId>:MaxActiveTurns` 配置，重启后生效。容量用尽时立即返回 HTTP 429，响应中的 `code` 为 `global_capacity` 或 `provider_capacity`。


### 工具注册与运行记录

参考 [Pi Agent Core](https://github.com/earendil-works/pi/blob/main/packages/agent/README.md#tools) 的工具定义与执行接口，以及 [Pi 会话历史](https://pi.dev/) 对执行记录的保留方式。MinGo 使用现有会话快照原子保存运行记录，旧会话自动获得空的运行列表。

- 宿主可用 `AgentRuntime(..., tools: [...])` 注册工具。定义包含名称、描述和 JSON Schema，执行委托接收 JSON 对象及取消令牌。运行时检查 JSON 对象格式，工具负责检查自身参数约束。省略注册列表时保留 `utc_time`，空列表禁用所有工具。嵌入示例设置 `MINGO_ENABLE_TOOLS=1` 后可调用自定义 `host_name`。
- 同一模型响应中的工具按顺序执行，各结果回传到对应调用。每次执行前后均保存检查点，成功的对话消息与运行完成状态一同提交。运行记录含输入、输出、模型、时间和工具调用及结果。工具应只返回允许写入会话历史的数据。
- 正常收尾时，未启动的工具标记为 `skipped`，执行结果无法确认的工具标记为 `unknown`。进程突然退出时，最后的 `running` 检查点仍可能存在，应视为执行结果未确认。运行时不会自动重新执行这些调用。记录通过 `AgentRuntime.GetAsync` 或 `GET /api/sessions/{id}` 读取；读取返回的 `paused` / `interrupted` / `needs_reconciliation` 与派生修订是读时派生投影（派生状态、不持久），在核对、继续、取消等变更提交时才落盘，详见[执行策略](docs/harness-execution-policies.md#中断恢复读投影)。

## 用量分析

从 **设置 → 用量分析** 查看 Token 时间趋势和会话汇总，并按时间、模型、提供商或会话筛选。从用量明细打开 **Inspect**，可查看用户输入、模型调用、工具参数和结果，以及模型回填的关联。

模型调用另存于独立账本，覆盖推理、阶段和摘要；历史提交失败后仍可统计已保存的用量。默认文件宿主和 SQLite 均启用持久账本，删除会话保留用量证据。SDK 配置、迁移与失败边界见[模型调用账本说明](docs/model-call-ledger.md)。

用量来自提供商的流式响应。流被中断或者兼容端点没有报告用量时，保留调用记录，并在统计中计入「用量不全」。已知费用按币种展示。价目通过宿主配置加载，费率单位为每百万 Token。例如：

```json
{
  "Agent": {
    "UsageRates": [
      {
        "Provider": "my-provider",
        "Model": "my-model",
        "Currency": "USD",
        "Version": "example-v1",
        "EffectiveFrom": "2026-01-01T00:00:00Z",
        "Input": 1.0,
        "Output": 3.0,
        "CacheRead": 0.1
      }
    ]
  }
}
```

使用配置中的提供商实例 ID 和上游模型名。修改价目并重启后，后续调用按生效时间匹配价目，已保存的估算沿用原版本。缓存计价数据缺失的调用显示「未计价」。嵌入宿主可向运行时传入价格计算委托，并通过带任务标识的 `RunAsync` 重载关联任务。

`MinGo.Agents` 是宿主可订阅的 ActivitySource 和 Meter 名称。Server 可选启用 OTLP traces、metrics 和脱敏完成日志，包含 Run、模型、工具及摘要压缩关联、活跃数、未知用量和账本错误指标。配置、故障边界和本地接收器验收见[遥测导出](docs/telemetry.md)。本地用量分析继续直接读取独立账本。

## 循环、计划与人工审批

工作流支持委派、版本化计划提供者、主管候选路由和带证据的任务结果；已结束答复可明确等待信息、等待外部结果或受阻。SDK/API、混合本地/远端恢复与预算边界见[任务编排说明](docs/workflow-tasks.md)，Web 位于“工作流”。旧 JSON 数组入口继续保留。

可通过 `Agent:RemoteAgents` 接入拥有独立循环和历史的完整远端 Agent；无需本地模型即可创建会话，支持按声明查询、取消、恢复、审批和人工核对。配置、协议、用量去重与“只查询不重派”的恢复边界见[完整远端 Agent](docs/remote-agents.md)。

授权器、工具结果投影、流式文本过滤和只读观察可通过 Harness Builder 注册，接口、执行顺序及恢复边界见[执行策略说明](docs/harness-execution-policies.md)。

可通过 `Agent:HarnessProfilesPath` 发布声明式预设，组合宿主注册的组件、版本、参数和指令资源；Web 沿用现有新会话菜单。示例及 SDK/Server 配置见 [Harness Profile](docs/harness-profiles.md)；原有四种预设继续可用。

- 单轮循环达到工具预算后调用模型收尾，收尾请求不声明工具。模型结束时以最后一次无工具调用的输出为答复，之前的文本继续作为流式进度展示。
- 新预设会话保存定义快照。定义支持版本、必需工具和阶段输入来源。自定义阶段省略 `InputsFromStages` 时读取所有已完成阶段，显式传入空列表时跳过阶段交接。预设可设置 `ReplayToolMessages`，将上一轮最终阶段的工具消息用于后续模型调用。旧会话在首次执行时保存当前定义。
- Server 默认审批托管 MCP 工具、`workspace_command` 与 `workspace_edit`。托管 MCP 工具与 `workspace_command` 始终需要审批；`Agent:Approval:RequireWorkspaceEdit=false` 仅关闭 `workspace_edit` 的默认审批。聊天页面显示待执行参数。嵌入宿主用 `requiresApproval` 提供策略，并用 `DecideAsync` 恢复运行。
- 流中收到 `approval_required` 后，本次流结束。用 `GET /api/sessions/{id}/runs/{runId}` 获取 `approvalId` 和 `revision`，向同一路径追加 `/decision` 并提交 `POST`。JSON 请求体为 `{ "id": "<approvalId>", "revision": 1, "approved": true }`。批准或拒绝继续同一 Run，并通过 SSE 返回结果或下一项审批。
- 等待审批可跨进程重启恢复，文件存储继续按单实例独占写入。相同决定可重复提交，冲突决定返回 409。执行中断且工具结果无法确认时，进入待核对状态；SDK/API/Web 可保存“已生效/未生效”和依据后继续原 Run，原工具不自动重放，详见[工具结果核对说明](docs/tool-result-reconciliation.md)。

## 会话上下文

SDK 的 `AgentRuntime` 默认在新运行开始前接近有效输入预算时压缩早期历史。`ConfigureAutoContextAsync(id, false)` 可关闭自动压缩；`CompressContextAsync(id)` 可手动压缩；`GetContextAsync(id)` 查询基础占用、最近操作和策略。压缩调用可能产生费用，记录在会话 `ContextOperations`，用量查询也会统计。失败或取消保留原消息及摘要，操作记录仍会写入。

`ModelContextLimits(window, output)` 保持兼容，补充可选的最大输入、最大输出能力和安全余量。输出预留与请求的输出参数一致。会话预算为 null 时继承提供商当前默认，接受新运行时解析并冻结；恢复沿用原运行预算。独立使用 `AgentLoop` 不会自动发起摘要；可用 `AllowHistoryTrimming` 控制完整历史轮次裁剪。会话运行不静默裁剪，无法容纳时返回 `context_limit`。

应用通过 `PATCH /api/sessions/{id}/context/policy` 的 `{ "autoCompress": true }` 保存策略；`GET .../context` 返回基础快照；`POST .../context/compress` 手动压缩。运行 SSE 提供 `context_compression_start/completed/failed`，完成及失败事件附带结构化操作记录。工具循环内部、等待审批和恢复期间不触发压缩。基础快照不包含草稿、后续阶段产物或 middleware 临时内容。媒体及文本 token 均为本地估算，不能保证上游接受。

分阶段提案和验收见 [上下文设计](docs/context-management-plan.md)，暂不实施的目标见 [backlog](docs/context-management-backlog.md)。

只更改上下文档位时，SDK 可调用 `ConfigureContextWindowAsync(id, windowTokens)`，HTTP PATCH 只传 `contextTokens`；输出额度由 SDK 按提供商默认与所选窗口解析，不使用模型最大输出能力代替默认值。显式传 `outputTokens` 的高级配置仍受输入空间和安全余量校验。相关开源机制及64K修复说明见 [输出预留调研](docs/context-output-reserve-research.md)。
