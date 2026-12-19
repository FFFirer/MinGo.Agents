# 声明式 Harness Profile

Profile 将宿主已经注册的组件、工具、模型和指令资源组合成既有 `HarnessDefinition` 与执行管线。它使用原有 Core 循环、阶段交接、授权、检查点、账本和恢复逻辑；不加载配置指定的程序集，不解析任意类型名，也不创建另一套 Run 状态机。

## Server 配置

完整示例见 [catalog.json](../examples/profiles/catalog.json) 和 [triage.md](../examples/profiles/triage.md)。在仓库根目录启动：

```powershell
$env:Agent__HarnessProfilesPath = (Resolve-Path examples/profiles/catalog.json).Path
dotnet run --project src/Application/Server
```

也可在 Server 的 `Agent:HarnessProfilesPath` 设置路径；相对路径以服务 content root 为基准。未配置时保留原有通用、Research、Research Brief、Coding 四个预设及默认项。配置启用后，四个预设仍保留，新 ID 不能覆盖它们。首版在重启后生效，没有在线编辑/热重载入口。非法配置输出带 JSON 路径的错误并以失败状态退出，不接受请求。

```json
{
  "schemaVersion": 1,
  "defaultHarness": "triage",
  "resourceFiles": [{ "id": "guide", "version": "1", "path": "guide.md" }],
  "profiles": [{
    "id": "triage",
    "name": "问题分诊",
    "version": 1,
    "instructions": "Clarify the problem and propose a verifiable next step.",
    "tools": [{ "id": "utc_time", "version": "1" }],
    "resources": [{ "id": "guide", "version": "1" }],
    "maxToolRounds": 3,
    "contextTokens": 8192,
    "outputTokens": 512,
    "components": [
      { "id": "response-style", "version": "1", "parameters": { "text": "Use concise checklists." } },
      { "id": "model-instructions", "version": "1", "parameters": { "text": "Distinguish evidence from assumptions." } }
    ]
  }]
}
```

在同一配置目录创建 `guide.md` 即可发布预设；无需修改 Server 装配代码或 Web 菜单。`GET /api/harnesses` 返回目录、默认标记、允许模型、预算、组件/资源版本与资源摘要。`GET /api/harness-components` 返回宿主组件及参数 schema。创建、执行、审批和继续仍复用原有 `/api/sessions` 与 execution SSE。

Web 沿用新会话菜单，使用服务目录的默认项；模型列表按允许模型过滤，默认模型不受目录/模型请求返回先后影响，上下文选择不超过已保存的 Profile 上限。配置发生不兼容变化时，旧会话仍能阅读历史，页面说明原因并禁用发送与审批/继续；恢复原配置后可继续。

## 字段与约束

| 字段 | 语义 |
| --- | --- |
| `schemaVersion` | 必填，目前只接受整数 1 |
| `defaultHarness` | 新会话默认预设 ID，可指向旧预设；不修改已有会话 |
| `profiles[].id/name/version` | 稳定 ID、展示名称、正整数执行版本；ID 在整个目录唯一 |
| `tools` | 工具 ID/版本精确引用；所选工具为必需能力，创建会话时检查实际可用性；工作区工具需要绑定可用工作区 |
| `models` | 可选模型 ID/版本引用；空列表表示宿主模型目录；Server 当前模型目录版本为 `1`，供应商/路由另受既有恢复身份校验 |
| `defaultModel` | 可选新会话默认模型，必须可用且属于允许列表；不替换旧会话模型 |
| `components` | 精确 ID/版本、参数及可选 `before/after`；配置只引用宿主注册的执行能力 |
| `instructions/resources` | 直接指令与按顺序附加的资源；会话保存解析后的内容、版本和摘要 |
| `maxToolRounds` | 0～100，沿用原工具预算暂停/显式续跑语义，不是另一套不可续额度 |
| `contextTokens/outputTokens` | 可选上下文上限/输出额度；输出依赖上下文设置。预算须适配所有允许模型，并为输入和安全余量留空间；更换模型/修改窗口也不得越过已保存上限 |
| `stages` | 使用现有 HarnessStage 字段及顺序交接；工具必须属于预设工具，依赖只能引用早先阶段，阶段轮数之和不超过预设预算 |
| `includeGeneralTools` | 默认 false；显式纳入宿主通用动态工具源，仍受工具授权及原组合指纹约束 |

所有配置对象拒绝未知字段、重复 JSON 属性、错误类型和无效 null。组件参数由宿主注册的有界 schema 校验，支持范围同执行策略中的参数校验器。模块和策略不能声明中间件排序；Run/Model/Tool 中间件按阶段 1 的稳定拓扑排序，引用须属于同层实际中间件 ID，缺失与环在执行前失败。模块产生的内部中间件 ID 由宿主约定，不根据配置类型名猜测。

Server 提供以下版本 `1` 的可信组件：

| ID | 类别 | 参数 |
| --- | --- | --- |
| `response-style` | Module | 必填 `text`，1～2000 字符；模块给模型管线附加风格指令 |
| `model-instructions` | Model middleware | 必填 `text`，1～2000 字符；可声明同层排序 |
| `redact` | Text filter | 必填 `literals` 数组，可选 `replacement`；复用跨增量字面量过滤 |
| `approval` | Tool authorizer | 必填 `tools` 数组；为匹配的工具增加审批，不撤销宿主已有审批或拒绝策略 |

组件参数不用于储存凭据；凭据仍由宿主的供应商/工具设置管理。SDK 可注册更多已安装的 Module、Run/Model/Tool middleware、Adapter、授权器、投影器、过滤器和观察器；Server 不会因出现未知 ID 自动安装插件。

## SDK 目录

宿主先按原方式注册模型/工具，再建立能力注册表。下面示意注册模型中间件；其他类别同样通过可信 Builder 配置动作接入：

```csharp
var registry = new HarnessProfileRegistry()
    .AddTool("utc_time", "1")
    .AddModel("provider/model", "1")
    .AddComponent("model-instructions", "1", "model",
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","required":["text"],"additionalProperties":false,
         "properties":{"text":{"type":"string","minLength":1,"maxLength":2000}}}
        """), (builder, component, args) =>
        {
            var text = args.GetProperty("text").GetString();
            builder.UseModel(component, (request, delta, next, ct) =>
                next(request with { SystemPrompt = request.SystemPrompt + "\n" + text }, delta, ct));
        });
var document = HarnessProfileRegistry.Parse(File.ReadAllText(catalogPath));
registry.LoadResources(document, Path.GetDirectoryName(Path.GetFullPath(catalogPath))!);
var runtime = builder.AddProfiles(document, registry).Build(sessionStore, options);
```

示例目录使用什么 ID，宿主就需注册相应能力；上面只有 `model-instructions`，没有隐式注册 Server 的其他组件。模块使用 `AddModule(component, module)`，Adapter 使用宿主提供的 Builder 适配动作；提供商/模型安装仍在宿主完成，Profile 不发布新的模型提供商。工具引用是能力选择，不把 JSON 变为工具执行代码。

Builder 为每个 Profile 编译独立管线，复制宿主原有组合，再应用指定组件；Profile 策略不影响其他 Profile 或代码预设。执行仍使用根运行时的会话互斥、准入和账本。工厂所有权、取消、next 单次与生命周期约束继续由阶段 1 保护；借用组件由可信宿主管理，需逐次释放的中间件使用原工厂入口。编译后的目录、参数和集合冻结，后续修改调用方的配置对象不改变已构建运行时。

## 资源与会话恢复

资源由宿主显式注册或从目录文件加载。文件必须位于配置目录内，禁止绝对路径、越界路径和链接；读取限制为 256000 字节、64000 字符。会话保存完整解析内容与摘要，指令资源没有每次调用重新读取的隐式行为。

`HarnessDefinition.Profile` 保存执行身份、参数、模型范围、预算和资源快照。名称、阶段展示名、默认 Harness/模型不进入 Profile 执行身份；旧会话保留原计划与选择。参数使用规范化 JSON 摘要，资源内容和版本、工具/模型引用、执行指令、顺序、预算和阶段执行设置进入身份。公共会话投影不返回组件参数和资源快照集合，目录仅显示必要的版本/摘要；原有公开计划指令语义保留。

| 修改 | 旧会话行为 |
| --- | --- |
| 改名、改阶段展示名、更换默认项 | 仍使用原会话计划，待审批 Run 可原位继续 |
| 新增其他 Profile | 不改变既有代码预设或其他 Profile 的执行身份 |
| 改参数、资源内容/版本、执行指令、工具/模型范围或预算 | 旧绑定不能匹配，调用前抛出 `harness_profile_changed`；不把旧审批交给新策略 |
| 删除 Profile | 历史可读，执行拒绝；恢复原目录后可继续 |
| 宿主组件/工具/供应商实现变化 | 仍须更新宿主版本并通过原组合/路由校验，不能靠相同 Profile ID 绕过 |

首版选择明确拒绝不兼容组合，不在运行时重建已移除的可执行插件。恢复需要恢复原 Profile、参数、资源和可信宿主版本；无需为读取历史安装原组件。JSON/SQLite 无须表结构迁移，旧会话 `Profile=null` 保持原代码路径。不要将含 Profile 的会话交给不认识它的旧 SDK 执行。

跨版本验收发现：SDK 自己的审批组合委托使用原始 IL token 作为身份，会因无关类型的编译变化产生误拒绝。现在该委托使用稳定身份，实际宿主策略仍在管线身份内。对已验证的阶段 4 Release 组合委托提供精确旧指纹兼容：必须同时匹配旧完整组合的其他字段，不忽略宿主策略、计划、工具或路由。其他未知历史指纹继续保守拒绝，不按“相同 ID”放行。

### 旧审批指纹迁移

- **v0.2.0-rc.3 简单 Builder 升级**：仅对只含旧式 `RequireApproval(Func<ToolCall, bool>)` 的简单 Builder 场景启用隔离的只读兼容逻辑（无中间件/显式组件/额外宿主回调，无 Skill/Profile）。按旧版“声明类型+方法签名+IL”精确重算旧 Pipeline（不含后来生成的 `approval:N` 组件，`Compatibility` 为旧委托描述），并按旧版不含 Tool Kind 的完整组合哈希校验；只有完整旧哈希精确匹配、所有允许工具为标准语义、待恢复项是普通审批且无未知结果时才接受。恢复成功后将新声明式指纹写回 Run，后续恢复不再依赖旧哈希。
- **旧式无版本审批的默认身份**：`RequireApproval(Func)` 不再只按注册序号生成身份，而以稳定的“声明类型+方法签名”作为默认身份，因此相同序号下的原策略与变更策略会得到不同指纹；捕获状态的变化仍由宿主版本负责（`CompositionVersion` 或显式 `RequireApproval(HarnessComponent, ...)` 的版本）。显式声明组件继续使用声明式身份，不把 IL 放入新指纹。
- **f5630c1 序号指纹**：修复前 HEAD（f5630c1）为旧式审批生成的 `approval:N@1` 指纹无法区分相同序号下的不同策略，不能无条件接受。此类旧哈希会被保守拒绝；无策略歧义的场景（没有旧式审批或使用显式声明组件）仍按新指纹正常恢复。
- **迁移方案**：被保守拒绝的旧式审批 Run 应回到产生该 Run 的原 SDK 版本完成或取消，或在升级前改为显式 `HarnessComponent` 并提升版本后重建会话；新代码建议为回调提供显式组件版本，并在捕获状态变化时递增版本或 `CompositionVersion`。

## 验收

```powershell
dotnet .artifacts-agent/stage5-final/CoreContracts.dll
dotnet .artifacts-agent/stage5-final/CoreContracts.dll --profiles-only
python tests/ServerSmoke/profiles_smoke.py --server .artifacts-agent/stage5-final/MinGo.Agents.Server.dll
# 有保留的旧 SDK 输出时，可独立验证真正的二进制升级：
python tests/ProfileCompatibility/verify.py --before .artifacts-agent/stage4-final --after .artifacts-agent/stage5-final
```

三存储契约覆盖组件/资源/参数、模型和预算、管线隔离、声明式阶段、改名与默认项恢复、不兼容审批零副作用及原配置恢复。HTTP 使用真实 Server/SSE 和本地模型，验证仅改配置发布第五个预设、策略生效、重启审批、原预设隔离、非法启动拒绝。浏览器验证菜单、模型预算、键盘批准、过滤结果、创建失败保留输入与迟到会话响应隔离。所有模型与工具样本均为本地离线夹具，未调用真实供应商。
