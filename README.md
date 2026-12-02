# MinGo.Agents

使用 .NET 10 的可嵌入 Agent 运行时和 ASP.NET Core 独立服务。默认使用离线演示模型，启动后可以直接完成多轮对话与工具调用。

## 调研与首版范围

- Pi Coding Agent 的 SDK 暴露进程内会话、模型和工具，调用方可以订阅运行事件。这里用 `AgentRuntime` 和 `IAsyncEnumerable<AgentEvent>` 提供对应的进程内入口，存储通过 `ISessionStore` 注入。[Pi Coding Agent SDK](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/sdk.md)
- OpenCode v2 把服务端能力通过面向资源的客户端和事件流暴露给交互层。这里将模型与会话作为 HTTP 资源，Web UI 使用同一套公开 API，通过 SSE 读取每轮事件。[OpenCode v2 官方仓库中的客户端说明](https://github.com/anomalyco/opencode/blob/dev/packages/core/src/plugin/skill/opencode.md)
- 最小闭环是选择模型 → 创建或恢复会话 → 提交消息 → 流式返回文本及工具事件 → 持久化本轮 → 继续对话。首版使用固定会话模型、单进程 JSON 存储和一个只读 UTC 时间工具。会话分支、上下文压缩、自定义工具注册、共享事件总线和多用户部署留待后续迭代。

| 模块 | 职责 |
| --- | --- |
| [Core](src/Core) | 会话生命周期、Agent 循环、并发控制、模型协议适配、文件存储 |
| [Server](src/Server) | 配置装配、HTTP API、SSE 和静态文件 |
| [Web UI](src/Server/wwwroot) | 会话切换、模型选择、流式对话、停止、重命名和删除 |
| [Embedded](examples/Embedded) | 无 Web Host 的进程内示例 |

## 独立运行

```powershell
dotnet build
dotnet run --project src/Server
```

访问 [MinGo Agent](http://127.0.0.1:5080)。发送任意消息可体验多轮上下文，输入 `/time` 会触发工具调用。服务默认监听回环地址，面向本机单用户，会话目录默认为服务内容根目录下的 `data/sessions`。通过 `Agent__SessionDirectory` 可以覆盖目录。每个目录由一个运行时实例独占写入。

## 接入真实模型

模型目录由宿主显式配置。兼容适配器需要支持 OpenAI Chat Completions 的 SSE 和 function calling。使用实际有访问权限的模型 ID，将配置添加到 `src/Server/appsettings.Development.json`（以 Development 环境运行）或通过对应的环境变量设置。[Chat Completions 协议](https://platform.openai.com/docs/api-reference/chat/create)

```powershell
$env:Agent__Providers__openai__Endpoint = "https://api.openai.com/v1/chat/completions"
$env:Agent__Providers__openai__ApiKeyEnvironmentVariable = "OPENAI_API_KEY"
$env:Agent__Providers__openai__Models__0 = "<你的模型 ID>"
dotnet run --project src/Server
```

`OPENAI_API_KEY` 由宿主环境提供。可以增加 `Models__1` 等条目，或在 `Providers` 下登记其他兼容服务。模型目录 API 仅返回 ID、提供商名称和模型名称。内置提供商 ID 为 `demo`。

## 嵌入运行

```powershell
dotnet run --project examples/Embedded
dotnet run --project examples/Embedded -- "第一轮" "/time"
```

宿主引用 Core，构造 `AgentRuntime` 并传入会话存储、提供商和模型目录。调用 `CreateAsync` 新建会话，或用 `GetAsync` 和已有 ID 找回会话。枚举 `RunAsync` 接收事件，传入取消令牌可停止生成。嵌入调用者负责管理提供商 `HttpClient` 的生命周期。

## HTTP API

| 请求 | 用途 |
| --- | --- |
| `GET /api/models` | 列出可选模型 |
| `GET /api/sessions` | 按更新时间返回会话摘要 |
| `POST /api/sessions` | 根据 `{ modelId, title? }` 创建会话 |
| `GET /api/sessions/{id}` | 读取会话及已提交消息 |
| `PATCH /api/sessions/{id}` | 根据 `{ title }` 重命名 |
| `DELETE /api/sessions/{id}` | 删除会话 |
| `POST /api/sessions/{id}/turns` | 根据 `{ text }` 生成并返回 SSE |

事件的 JSON 字段为 `type` 和 `text`。类型包括 `delta`（文本片段）、`tool`（工具结果通知）、`done`（持久化完成）和 `error`（流开始后失败）。同一会话只接受一个正在执行的生成或修改操作，冲突时返回 HTTP 409。浏览器停止或断开连接时，服务取消尚在运行的生成。成功的用户消息和助手回复一起写入会话文件。失败时丢弃未提交的本轮消息，工具事件仅在当前响应流中展示。
