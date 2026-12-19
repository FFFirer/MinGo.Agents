# 提供商、容量目录与 IChatClient

阶段 7 复用原 `ISupplierAdapter` → `IModelProtocol` → `IModelProvider` 路线。Core 仍拥有唯一模型/工具循环，Harness 保存会话预算和模型路由，Server 负责设置和目录快照。可选 IChatClient 入口不增加平行执行器。

## 7A · DashScope

内置类型现在包含以下独立地域预设，设置页通过原提供商类型目录呈现；原 `compatible` 入口行为保持不变。

| Kind | 地域 | 推理基础地址 |
| --- | --- | --- |
| dashscope | 北京 | https://dashscope.aliyuncs.com/compatible-mode/v1 |
| dashscope-intl | 新加坡 | https://dashscope-intl.aliyuncs.com/compatible-mode/v1 |
| dashscope-us | 弗吉尼亚 | https://dashscope-us.aliyuncs.com/compatible-mode/v1 |
| dashscope-hk | 香港 | https://cn-hongkong.dashscope.aliyuncs.com/compatible-mode/v1 |

完整配置示例见 [地域预设](../examples/providers/dashscope.json)。各地域密钥分别通过既有 credential 设置入口保存，不放入配置文件。密钥作用域包括地域类型与显式端点；改指地址不会自动复用旧作用域的密钥。

`DashScopeSupplier` 使用 Chat Completions 推理和原流式用量处理；模型清单走同源原生 `api/v1/models?page_no=…&page_size=100&capabilities=TG`，读取 `output.models`、`total` 与页号。完整分页成功后才发布目录，跨页按模型 ID 去重，任意页失败/空缺/错误页号拒绝刷新，保留 Server 原清单。最多 1000 页，取消直接传递。`model_info` 提供上下文、输入/输出能力；思考模式限制更小时保守取较小值，空值保持未知。输入模态和工具声明从上游 metadata/features 读取，附件实际格式仍受原图片/PDF/UTF-8 校验及协议编码约束。

可信宿主可在 JSON/SDK 的 `Endpoint` 指定代理或工作区专用域名的完整兼容基础地址；替换末尾 `compatible-mode/v1/` 为 `api/v1/models` 时保留代理前缀。特殊目录可使用同源 `ModelsEndpoint`。Server 拒绝跨源清单地址、无效 HTTP 地址和带查询/片段的基础地址。地域预设不推断工作区 ID，具体域名和地域密钥由宿主提供。

首版仅为已核对的模型声明推理档位：`qwen3-32b`、`qwen3.5-plus` 的 none/high 分别编码顶层 `enable_thinking=false/true`；`qwen3.8-max` 的 none/low/medium/xhigh 同时按需发送顶层 `reasoning_effort`。不将所有 Qwen ID 模糊映射到相同档位，不人为把 low/high 换算为 token 数；未实现 `thinking_budget` 配置入口。未知型号可使用上游默认模式，显式未核对的档位拒绝编码。通用兼容入口继续使用自己的 `reasoning_effort` 编码。

DashScope 工具续轮需要的 `reasoning_content` 保存在现有受保护 `ToolCall.ThoughtSignature` 续传字段，审批检查点和重启后仍能原样回传；不进入公开工具、SSE、会话或 Run 视图。此字段作为提供商私有续传载体，不能用于展示思考文本。普通兼容网关没有自动开启此行为。

依据：[原生模型清单](https://docs.modelstudio.console.alibabacloud.com/en/model-studio/list-models)、[地域与基础地址](https://docs.modelstudio.console.alibabacloud.com/en/model-studio/base-url)、[Chat 请求参数](https://help.aliyun.com/en/model-studio/qwen-api-via-openai-chat-completions)、[深度思考](https://www.alibabacloud.com/help/en/model-studio/deep-thinking)。核对日期 2026-12-10。

## 7B · 随包容量目录

[model-capacities.json](../src/Sdk/Providers/model-capacities.json) 是随 Providers 程序集嵌入的离线快照，首包 12 条精确记录。它不决定模型是否存在、是否启用或是否可用；停用、已移除模型仍遵循原模型目录。已过期或服务端移除的型号不会因存在容量条目而自动启用。

匹配键为原厂供应商类型、完整模型 ID、协议，大小写和快照后缀均须完全匹配；不按用户自定义连接 ID、模型名前缀、别名家族猜测。同名兼容网关、未登记 ID、未知协议以及改指代理的 DashScope 继续保持未知容量。原厂声明只是能力证据，不能替代调用前的服务可用性检查。

优先级：上游/显式协议字段优先；手填 `ContextWindowOverride` 优先于目录窗口；目录只补缺失的 context/input/output 字段；剩余未知保持 null。目录的来源 URL、核对日期和具体字段通过 `ModelProtocol.CapacitySource/CapacityCheckedOn/CatalogFields` 保留，`AgentModel.ContextSource` 标识目录来源。上游后来补全字段时其值优先。目录更新会重新计算标记为目录产生的字段，避免把上次快照当成上游声明。

能力刷新不扩大任何已保存的会话预算。新会话可使用更新能力，旧会话继续按已保存预算与当前模型上限取有效限制；提高预算仍走既有显式配置入口。Qwen 快照存在思考/非思考输入上限差异时采用较小值，避免模式切换超出窗口。

维护流程：根据条目中的官方文档复核数据，准备独立候选 JSON，然后运行：

```powershell
python tools/model_capacity_catalog.py --candidate path/to/candidate.json
# 审阅来源、核对日期、精确身份和打印的差异后，显式更新随包文件：
python tools/model_capacity_catalog.py --candidate path/to/candidate.json --write
dotnet build MinGo.Agents.slnx -c Release
```

命令只读取本地候选与随包文件，不读取提供商设置/密钥，不联网，不查询私人模型账号。默认只显示差异并校验重复身份、容量范围、日期和无凭据 HTTPS 来源；--write 仅写固定的随包路径。自定义宿主也可创建 `ModelCapacityCatalog` 或用 `FromJson` 校验候选并显式 `Apply`，无需全局动态替换目录。

## 7C · 可选 IChatClient 适配

只在需要时引用 [Providers.ExtensionsAI](../src/Sdk/Providers.ExtensionsAI/MinGo.Agents.Providers.ExtensionsAI.csproj)，依赖固定 `Microsoft.Extensions.AI.Abstractions` 10.11.0。Core、Harness、原 Providers 和 Server 不依赖此包，也不自动构造或连接第三方客户端。接口依据为 [Microsoft IChatClient 契约](https://learn.microsoft.com/en-us/dotnet/ai/ichatclient) 与该包版本的 API/XML 文档。

```csharp
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers.ExtensionsAI;

// chatClient 由宿主初始化，需提供流式、无隐藏工具循环的 IChatClient 实现。
using var provider = new ChatClientModelProvider(chatClient, "model-id",
    new ModelContextLimits(32768, 2048), inputModalities: ["text", "image"]);
var runtime = new HarnessBuilder()
    .AddModels([new ModelProviderRegistration("client", provider)],
        [new AgentModel("client/model-id", "client", "model-id")])
    .AddTools([])
    .AddPreset(new HarnessDefinition("plain", "Plain", "", [], 3))
    .Build(new InMemorySessionStore());
var session = await runtime.CreateAsync("client/model-id", null, "plain");
await foreach (var item in runtime.RunAsync(session.Id, "你好")) { /* 消费事件 */ }
```

适配器每次创建独立 ChatMessage/ChatOptions，传模型 ID、输出预算、系统提示和函数 schema。工具为不可执行 `AIFunctionDeclaration`，由 Core 执行后通过相同 CallId 的 FunctionResultContent 回传；工具失败保留错误标志。不要包装隐藏的自动工具执行循环。流式文本逐块传出；FunctionCallContent 必须是完整、已解析的调用，重复相同 ID/内容去重，冲突内容拒绝。这里不自行拼接提供商私有参数碎片。

UsageContent 按 Microsoft 流更新的增量约定累加，输入/输出/cache-read/reasoning 各自可空；从未报告的值保持 null。响应模型、ResponseId、结束原因和首输出时间进入现有模型元数据观察接口，中途失败已报告用量仍可被独立账本保留。取消和客户端异常透传，await foreach 负责释放枚举器。

附件默认仅声明 text；支持额外格式时由宿主显式给出 image/file/pdf 等能力，并保证所借客户端能编码对应 `DataContent`。先复用 Core 的 MIME、格式、数量与大小验证，再发送媒体类型、文件名和字节。未声明图片等附件在调用客户端前拒绝，未传容量时沿用原未知能力/应用预算语义，不探测模型容量。

边界：采用基于普通消息的无状态重放，不复用 ConversationId、ContinuationToken、RawRepresentation 或私有推理块。TextReasoningContent 不展示、不保存；已有 `ThoughtSignature` 的工具上下文明确拒绝，避免丢失恢复信息后继续执行。需要原厂私有续传的客户端不在首版支持范围。会话 ReasoningEffort 暂不猜测映射，非空时明确拒绝；可在宿主初始化客户端时固定其受支持策略，并在模型声明中不暴露不可映射档位。

生命周期：默认借用 IChatClient，Dispose 包装器不释放借入客户端；宿主负责其实际寿命。显式 `ownsClient:true` 时，Dispose 一次且仅一次释放客户端。Dispose 后不可新发请求；宿主应先取消并等待活动调用，再关闭它。枚举器清理与客户端对象所有权是两项独立责任。

宿主更换 client、模型或固定策略时，须按原注册契约递增 `ModelProviderRegistration.Revision`，使不兼容的旧运行在恢复前拒绝。适配器无法推断借入客户端的内部配置或捕获状态。

### 双向适配（AR-16）

在 `ChatClientModelProvider`（`IChatClient` → Core）之外，`Providers.ExtensionsAI` 增加反向包装与工具桥接：

- `AgentToolExtensions.ToAIFunction(AgentTool)` → 可调用 `AIFunction`：保留名称、描述、克隆后的 JSON Schema，参数从 `AIFunctionArguments` 序列化为 JSON 对象后交给 MinGo 工具委托，取消透传，文本/JSON 结果归一为字符串。`ToAIFunctionDeclaration(AgentTool)` 只返回不可执行的 `AIFunctionDeclaration`。`AIFunction.ToAgentTool()` 包装 `AIFunction` 为 MinGo `AgentTool`（标准语义、修订 `"1"`），由 MinGo 循环执行，结果归一为文本；非对象参数被拒绝。
- `new ModelProviderChatClient(IModelProvider, modelId?, providerName?)` 实现 `IChatClient`：`GetResponseAsync` / `GetStreamingResponseAsync` 将 `ChatOptions.Instructions` 与 `ChatRole.System` 消息合并为 `ModelRequest.SystemPrompt`，映射 user/assistant/tool 消息（保留工具 CallId、调用名、参数、错误标志和附件 `DataContent`），只接受 `AIFunctionDeclaration` 工具并拒绝重复名称或其他 `AITool`，映射 `MaxOutputTokens` 与 `ReasoningOptions.Effort`（`none/low/medium/high/xhigh`）。返回与流式输出映射文本增量、`FunctionCallContent`、`UsageContent`、响应 `ModelId`/`ResponseId` 和 `FinishReason`；`GetService` 暴露自身与 `ChatClientMetadata`。提供者忽略 `onDelta` 时仍返回完整文本。适配器不提供路由：构造时绑定 `modelId` 后，若 `ChatOptions.ModelId` 指定了不同的模型会在调用提供者前抛出 `NotSupportedException`；未绑定时请求中的 `ModelId` 不会被当作真实响应模型。流式与非流式的响应 `ModelId` 均优先采用提供者返回的实际响应模型，缺失时回退到构造绑定的模型，流式增量在响应完成前也只能使用该绑定回退。
- 无状态边界：不回放 `ConversationId`、`ContinuationToken`、`TextReasoningContent` 或 `ThoughtSignature`；`ModelRequest` 无对应字段的采样/响应格式选项被忽略；提供者生命周期归宿主，`ModelProviderChatClient.Dispose` 不释放提供者。
- 工具执行权约束：`ChatClientModelProvider` 继续只暴露不可执行 `AIFunctionDeclaration`（`ChatClientContracts` 已断言）。当 MinGo 循环拥有工具执行权时，`ChatClientAgent` 等外部管线应禁用 `FunctionInvokingChatClient`，或只传入 `ToAIFunctionDeclaration()` / `AIFunction.AsDeclarationOnly()`，避免外部层重复执行工具。`ModelProviderChatClient` 自身只转发声明并把工具调用返回调用方，绝不执行工具。

## 验收与限制

`ProviderExpansionContracts` 分别验收 7A/7B，`ChatClientContracts` 与 `ExtensionsAIBridgeContracts` 验收 7C/7D（含 AIFunction 双向适配与 `IModelProvider → IChatClient` 包装）。`provider_expansion_smoke.py` 对 JSON/SQLite 启动真实 Server，验证地域目录、加密凭据接口、分页/失败保留、容量来源与网关隔离、审批重启私有续传及公开脱敏、能力刷新保留预算。全部模型调用使用本地离线夹具；真实供应商地域密钥、网络权限和计费联调未执行，需部署方另行验证。

复现命令和最终结论见 [阶段 7 计划记录](capability-gap-implementation-plan.md#阶段-7--供应商与模型接入补充)。
