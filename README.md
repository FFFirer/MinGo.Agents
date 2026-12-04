# MinGo.Agents

使用 .NET 10 的可嵌入 Agent 运行时和 ASP.NET Core 独立服务。配置并启用模型后即可开始对话。

## 项目架构

- Pi Coding Agent 的 SDK 暴露进程内会话、模型和工具，调用方可以订阅运行事件。这里用 `AgentRuntime` 和 `IAsyncEnumerable<AgentEvent>` 提供对应的进程内入口，存储通过 `ISessionStore` 注入。[Pi Coding Agent SDK](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/sdk.md)
- OpenCode v2 把服务端能力通过面向资源的客户端和事件流暴露给交互层。这里将模型与会话作为 HTTP 资源，Web UI 使用同一套公开 API，通过 SSE 读取每轮事件。[OpenCode v2 官方仓库中的客户端说明](https://github.com/anomalyco/opencode/blob/dev/packages/core/src/plugin/skill/opencode.md)
- 最小闭环是选择模型 → 创建或恢复会话 → 提交消息 → 流式返回文本及工具事件 → 持久化本轮 → 继续对话。当前使用固定会话模型和单进程 JSON 存储，支持宿主注册工具及查询运行记录。

| 模块 | 职责 |
| --- | --- |
| [Core](src/Core) | 定义执行、模型和工具契约，负责模型与工具循环、用量和遥测。 |
| [ModelAdapters](src/ModelAdapters) | 实现模型 HTTP 协议和流式响应解析，通过 Core 的 `IModelProvider` 接入。 |
| [Harness](src/Harness) | `Execution` 管理运行生命周期、准入与检查点，`Policies` 定义预设、阶段和工具白名单，`Models` 负责目录解析，`Sessions` 管理会话快照、存储接口与 JSON 实现。 |
| [Server](src/Server) | `Program.cs` 是依赖注入组装入口。`Http` 提供 HTTP API 和 SSE，`Providers` 管理目录和凭据，`Tools` 装配内置工具和工作区，`Usage` 管理计价。 |
| [Web](src/Web) | 消费 HTTP API 和 SSE，提供聊天、Harness、工具、工作区、模型和用量界面。 |
| [Embedded](examples/Embedded) | 无 Web Host 的进程内示例 |

Harness 和 ModelAdapters 分别依赖 Core。Server 和 Embedded 引用这三个项目并装配具体提供商。Web 通过 HTTP 和 SSE 接入 Server，Embedded 通过 Harness 进程内运行。直接使用原 Core 程序集中的 HTTP 提供商的宿主需添加 ModelAdapters 项目引用，现有 C# 命名空间保持一致。

消息从 Web 或 Embedded 进入 `AgentRuntime`。Harness 加载会话历史，解析模型和预设，为每个阶段组装上下文及允许的工具。Core 调用模型、执行获准的工具并将工具结果回填给模型。Harness 持久化执行记录与成功轮次，事件流经 Server 转为 SSE，或由 Embedded 直接枚举。

### MVP 实现偏差

| 边界 | 当前实现 |
| --- | --- |
| 执行与 Harness | `HarnessPreset` 支持更换指令、白名单和线性阶段。运行顺序和阶段交接由 `AgentRuntime` 固定，阶段间传递文本。参考设计中的可执行 Harness 策略和结构化交接尚未实现。 |
| Core 与基础设施 | 模型调用和工具经 `IModelProvider`、`AgentTool` 接入。HTTP 模型适配器由宿主装配，`AgentLoop` 仍负责工具派发、检查点回调及遥测。 |
| 上下文与模型 | 运行时按字符预算带入最近的完整历史轮次。语义压缩、跨会话记忆和会话模型迁移尚未实现。 |
| 持久化与交付 | 重开会话时自动修正遗留检查点并恢复已提交对话。未提交轮次保留为中断记录，工具执行结果不确定时保留未知状态。工作区文件及工具结果尚无独立产物契约。 |
| 任务层 | 运行记录可附带 `TaskId`。当前入口仍以会话和轮次为单位，尚无独立任务调度或多 Agent 执行契约。 |

当前 MVP 交付单宿主的会话闭环。独立任务调度和多 Agent 属于后续层级。对照文档的 MVP 演进图在分享页导出中没有正文，上表依据可读的架构契约、文字说明和当前代码。

### 上下文与会话恢复

每个阶段从已提交历史中选取最近、连续且完整的用户与助手消息对，再加入当前输入和阶段参考材料。阶段指令始终存在于该阶段的系统消息中。历史预算默认 128,000 个 UTF-16 代码单元，可通过 `Agent__Context__HistoryCharacterBudget` 或嵌入宿主的 `AgentRuntime.HistoryCharacterBudget` 设置。这个预算仅适用于历史消息，模型限制还需计入系统指令、当前输入、阶段交接和工具交互。完整对话仍保存在会话快照中。

列出、打开、重命名或继续会话时，运行时恢复旧快照，自动将遗留的运行中记录标为中断，将执行结果无法确认的工具标为 `unknown`，并将尚未开始的工具标为 `skipped`。成功提交的消息继续参与对话。中断的轮次保留日志和已保存的输出，宿主可以在检查记录后重新提交输入。活跃轮次由当前运行时持有，读取它的快照不会触发恢复。会话目录依然由单个运行时实例独占写入。

## 独立运行

```powershell
npm --prefix src/Web ci
npm --prefix src/Web run build
dotnet run --project src/Server
```

访问 [MinGo Agent](http://127.0.0.1:5080)。首次使用时，在模型设置中添加提供商并启用至少一个模型，再返回新会话发送消息。服务默认监听回环地址，面向本机单用户，会话目录默认为服务内容根目录下的 `data/sessions`。通过 `Agent__SessionDirectory` 可以覆盖目录。每个目录由一个运行时实例独占写入。

## 前端开发

前端位于 `src/Web`，使用 Vite 和 Preact，需要 Node.js 20.19+ 或 22.12+。启动 API 后，在另一终端运行 `npm --prefix src/Web run dev`，打开 Vite 打印的地址。Vite 会将 `/api` 请求代理到本地的 ASP.NET Core 服务（默认 `http://127.0.0.1:5080`，可通过 `MINGO_API_ORIGIN` 覆盖）。生产构建后执行 `dotnet publish src/Server` 会将 `src/Web/dist` 打包到服务的静态目录。

| 页面 | 路径 |
| --- | --- |
| 新会话 | `/` |
| 已有会话 | `/sessions/{id}` |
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

- **状态与级别**。在现有 `src/Web/src/feedback.js` 统一管理反馈文案、视觉级别和无障碍属性。`loading` 表示进行中，用于刷新和生成等异步操作。开始新操作时替换旧反馈，结束时切换到相应级别或清空。异步响应只能更新其所属操作和区域，避免切换会话或提供商后显示过期结果。
- **展示位置**。字段校验显示在字段旁，并用 `aria-describedby` 关联文案。表单提交、模型刷新和对话生成分别在各自区域展示。只有影响整个页面的故障才使用页面顶部横幅。每个区域保留一个当前操作反馈位置，减少重复播报。
- **播报与焦点**。信息、成功和警告使用预先挂载的 `role="status"` 区域。需要立即处理的错误用 `role="alert"` 播报一次。对正在更新的内容区域设置 `aria-busy`，结束后清除。常规反馈保持当前焦点，提交校验失败时将焦点定位到首个无效字段。颜色搭配清晰文案，必要时辅以图标。
- **确认与恢复**。删除会话、移除提供商、放弃未保存修改属于操作前确认，沿用现有确认流程，明确对象和后果。操作失败时提供适用的下一步，例如重试或检查连接配置。界面文案使用可读的错误信息，避免直接展示堆栈、密钥或上游响应原文。

## 接入真实模型

在 **设置** 左侧添加或切换提供商，右侧管理该实例的认证、最大输出令牌数、工具调用开关和可用模型。同一类型可添加多个实例，每个实例使用不同的提供商 ID。支持 OpenAI、DeepSeek、OpenCode Zen、OpenCode Go 和自定义 OpenAI 兼容服务。

打开提供商详情会显示已保存的模型并自动刷新清单。新发现的模型默认未启用，通过接口发现的模型可勾选启用或禁用，手动添加的模型还可移除。保存后，已启用模型会出现在新会话列表。上游声明协议时，按声明顺序保存协议及能力。上游未声明时，由提供商适配器根据约定补齐。OpenAI 的标准模型清单属于后一种情况。OpenCode Go 使用独立的订阅端点，Zen 使用 Console 按量计费端点。OpenCode 免费对话模型仅供官方客户端使用。[OpenAI 模型清单](https://developers.openai.com/api/reference/resources/models/methods/list) · [DeepSeek 模型清单](https://api-docs.deepseek.com/api/list-models/) · [OpenCode 模型清单](https://opencode.ai/docs/console/api/models/)

新模型默认使用协议列表中的第一项。已有的默认协议在同步后仍受支持时会保留，也可在设置中调整。当前会话以文本流为输入输出路径。默认协议不能流式处理文本时，运行时会在已声明的协议中选择可用协议。启用工具时，运行时会避开明确不支持工具的协议。如果所有可用协议均不支持工具，当前轮只生成文本。

点击 **保存提供商和模型** 后，在对应提供商中输入 API 密钥并点击 **保存密钥**。也可以替换或移除密钥。服务使用 ASP.NET Core Data Protection 对凭据加密，密文位于 `data/credentials`，目录配置位于 `data/providers.json`。Windows 使用当前服务账号的 DPAPI 保护 `data/credential-keyring` 中的密钥环。同一服务账号需要保留密钥环才能在重启后继续解密。兼容提供商需要填写完整的 Chat Completions 地址，带密钥的远程地址需要 HTTPS。

保存后的目录立即更新新会话的模型选择。历史会话继续绑定原模型，移除该模型后仍可查看会话。首次启动时会导入宿主的 `Agent:Providers` 模型配置。此前通过环境变量配置的 API 密钥需要在设置中重新录入。

## 嵌入运行

```powershell
$env:MINGO_MODEL_ENDPOINT = "http://127.0.0.1:1234/v1/chat/completions"
$env:MINGO_MODEL_ID = "your-model-id"
dotnet run --project examples/Embedded -- "第一轮" "请总结上一轮"
```

将端点和模型 ID 替换为实际值。需要认证时，通过 MINGO_MODEL_API_KEY 提供密钥。宿主引用 Harness，构造 `AgentRuntime` 并传入会话存储、提供商和模型目录。调用 `CreateAsync` 新建会话，或用 `GetAsync` 和已有 ID 找回会话。枚举 `RunAsync` 接收事件，传入取消令牌可停止生成。嵌入调用者负责管理提供商 `HttpClient` 的生命周期。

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

在 **设置 → 工作区** 启用 Workspace Feature，可添加多个目录。新增工作区默认可用于会话。新建 Research 或 Coding 会话时可选择一个工作区，绑定随会话保存。Research 只允许列出目录、搜索内容和读取文件。内置 Coding 预设允许调用 `workspace_edit`，编辑仍要求提供读取结果中的版本哈希。Agent 可通过 `workspace_check` 选择 .NET 或 npm 的构建或测试，并传入工作区内的目标路径。检查进程继承服务权限，可执行项目自己的构建逻辑。停用工作区或关闭 Feature 后，新一轮将无法调用相应工具。

服务器也可通过依赖注入注册扩展工具。嵌入宿主可通过 `AgentRuntime` 的 `tools` 和 `presets` 参数提供工具和预设，通过 `CreateAsync(modelId, title, presetId, ct)` 创建会话。预设按注册名限制工具，工具结果继续写入结构化运行记录。

### 阶段编排

`HarnessPreset.Stages` 按声明顺序执行。每个阶段有自己的指令、工具白名单和轮数上限，所有阶段沿用会话的模型。阶段工具须属于预设白名单，阶段轮数之和须在预设上限内。此前阶段的文本作为参考材料交给后续阶段，最后一个阶段流式返回答复并写入对话历史。Research Brief 使用「收集证据 → 撰写简报」两阶段。

`GET /api/presets` 返回阶段定义，SSE 通过 `stage_start` 和 `stage_done` 报告进度。运行详情保存阶段状态、时间以及模型和工具调用对应的 `stageId`。取消或中断会结束本轮并保留已记录的执行信息。

## HTTP API

| 请求 | 用途 |
| --- | --- |
| `GET /api/settings/providers` | 查看提供商、模型和密钥配置状态 |
| `GET /api/settings/providers/{id}/models` | 从上游获取指定提供商的模型和协议元数据 |
| `PUT /api/settings/providers` | 保存提供商和模型目录 |
| `PUT /api/settings/providers/{id}/credential` | 保存或移除提供商密钥 |
| `GET /api/models` | 列出可选模型 |
| `GET /api/sessions` | 按更新时间返回会话摘要 |
| `GET /api/presets` | 查看预设和未注册的工具 |
| `POST /api/sessions` | 根据 `{ modelId, title?, presetId? }` 创建会话 |
| `GET /api/sessions/{id}` | 读取会话及已提交消息 |
| `PATCH /api/sessions/{id}` | 根据 `{ title }` 重命名 |
| `DELETE /api/sessions/{id}` | 删除会话 |
| `POST /api/sessions/{id}/turns` | 根据 `{ text }` 生成并返回 SSE |

事件保留 `type` 和 `text`，运行时事件包含 `runId`。新增 `run_start` 和 `tool_start`，工具开始及结果事件带结构化 `execution`。同一会话只接受一个正在执行的生成或修改操作，冲突时返回 HTTP 409。浏览器停止或断开连接时，服务取消尚在运行的生成。成功的用户消息和助手回复一起写入会话文件。失败时本轮不进入后续模型的对话上下文，运行记录仍可通过会话详情的 `runs` 查询。

在同一个聊天页面切换会话时，已开始的生成会继续运行。停止按钮只取消当前会话的生成。

Server 默认允许全局同时执行 8 轮，每个提供商同时执行 4 轮。可通过 `Agent:Concurrency:MaxActiveTurns`、`Agent:Concurrency:DefaultMaxActiveTurnsPerProvider` 和 `Agent:Concurrency:Providers:<providerId>:MaxActiveTurns` 配置，重启后生效。容量用尽时立即返回 HTTP 429，响应中的 `code` 为 `global_capacity` 或 `provider_capacity`。


### 工具注册与运行记录

参考 [Pi Agent Core](https://github.com/earendil-works/pi/blob/main/packages/agent/README.md#tools) 的工具定义与执行接口，以及 [Pi 会话历史](https://pi.dev/) 对执行记录的保留方式。MinGo 使用现有会话快照原子保存运行记录，旧会话自动获得空的运行列表。

- 宿主可用 `AgentRuntime(..., tools: [...])` 注册工具。定义包含名称、描述和 JSON Schema，执行委托接收 JSON 对象及取消令牌。运行时检查 JSON 对象格式，工具负责检查自身参数约束。省略注册列表时保留 `utc_time`，空列表禁用所有工具。嵌入示例设置 `MINGO_ENABLE_TOOLS=1` 后可调用自定义 `host_name`。
- 同一模型响应中的工具按顺序执行，各结果回传到对应调用。每次执行前后均保存检查点，成功的对话消息与运行完成状态一同提交。运行记录含输入、输出、模型、时间和工具调用及结果。工具应只返回允许写入会话历史的数据。
- 正常收尾时，未启动的工具标记为 `skipped`，执行结果无法确认的工具标记为 `unknown`。进程突然退出时，最后的 `running` 检查点仍可能存在，应视为执行结果未确认。运行时不会自动重新执行这些调用。记录通过 `AgentRuntime.GetAsync` 或 `GET /api/sessions/{id}` 读取。

## 用量分析

从 **设置 → 用量分析** 查看 Token 时间趋势和会话汇总，并按时间、模型、提供商或会话筛选。从用量明细打开 **Inspect**，可查看用户输入、模型调用、工具参数和结果，以及模型回填的关联。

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

`MinGo.Agents` 是宿主可订阅的 ActivitySource 和 Meter 名称。链路包含 `invoke_agent`、`chat` 和 `execute_tool`，指标包含模型时长、Token 和工具执行时长及次数。导出由宿主配置。本地分析直接读取持久化记录。
