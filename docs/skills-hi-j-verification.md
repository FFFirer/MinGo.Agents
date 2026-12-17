# H–I–J 验证记录

## 基线（2026-12-16）

- `dotnet run --project tests/CoreContracts/CoreContracts.csproj`：通过。
- Release Server 构建：通过，0 警告、0 错误。
- `skills_smoke.py`、`skills_management_smoke.py`：JSON 与 SQLite 通过。
- Web `npm run build`：通过。

## H–I 进行中

合成样本覆盖父子技能、同名路径、无效 YAML、限额和链接。`dotnet run -c Release --project tests/CoreContracts/CoreContracts.csproj -- --skills-only` 在加入链接样本前通过；链接样本尚待复跑。发现器显式支持 Single、Flat、Recursive；结果按相对路径排序，超限不发布部分候选。J 尚未完成。

## H–I 实现与验证

`SkillDiscovery` 提供 Single、Flat、Recursive，扫描结果以 `/` 分隔的相对目录排序，单技能根为 `.`。默认最多 6 层、5000 条目和 500 个候选；超限返回 `skill_catalog_limit` 与限制名称，不发布部分结果。读取复用 `SkillDirectory`；跳过重解析点和常见版本控制、依赖目录。合成样本覆盖父子、同名、无效 YAML、链接与三种限额。`dotnet run -c Release --project tests/CoreContracts/CoreContracts.csproj -- --skills-only` 通过。链接创建受系统权限限制时测试跳过创建。

## J–K 实现与验证

通过 `Agent:SkillLibraries` 配置 `Id`、`Name`、`Root`、`Scope`（`application` 或 `workspace`）和 `Mode`；应用根须为绝对路径，工作区根须为相对路径。未配置时保留旧应用和项目技能行为。挂载来源只读，审批与根路径和工作区绑定；刷新仅缓存相对位置，提交重新读取并验证摘要。管理页展示来源、路径、扫描错误和未加载资源提示。

Release Server 构建通过，0 警告、0 错误；Web `npm run build` 通过。`python tests/ServerSmoke/skills_management_smoke.py --server src/Application/Server/bin/Release/net10.0/MinGo.Agents.Server.dll` 的 JSON、SQLite 均通过，包含跨工作区拒绝、文件替换后提交拒绝、换根不继承审批、旧来源与只读删除。配置错误诊断断言也已通过。浏览器验收另行记录；实际模型和推理强度由运行环境决定，用量不可见。

Chrome + Playwright 离线浏览器验收：刷新后两个同名技能以库名和相对路径区分；键盘 Enter 预览和启用，会话选择器搜索后 ArrowDown/Enter 选中目标。运行临时 npm 安装与 ServerSmoke 夹具。未进行跨平台浏览器测试。
