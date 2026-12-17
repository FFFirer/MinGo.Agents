# L–N 验证记录

本记录描述本次工作区实际状态；模型和推理强度为当前会话配置，未单独测量可见用量。

## L：Registry 检索

- skills.sh 通过管理端异步适配器搜索和详情；默认关闭，`SkillRegistry:SkillsSh:Enabled` 显式启用。可通过 `SkillRegistry:SkillsSh:TokenEnvironmentVariable` 指定承载 OIDC token 的环境变量名。搜索结果仅用于发现，不能作为会话选择。
- 官方搜索接口没有分页参数，因此返回 `nextCursor: null`，非空 cursor 拒绝。仿真 handler 覆盖成功、无效 cursor、401、429、详情和路径遍历。
- 2026-12-16 实际无凭据搜索返回 401；未验证有效 OIDC、真实限流或在线成功响应。

## M：固定版本与预览

- 仅接受 `SkillRegistry:GitHub:Repositories` 中的 GitHub 仓库和 `SkillRegistry:GitHub:Commits` 中明确列出的 `owner/repo@完整40位SHA`；不解析可变分支。下载从固定 codeload 域名发起，禁止自动重定向。预览限定压缩大小、文件数、展开大小和并发，拒绝链接、路径越界、大小写祖先冲突及 Windows 设备名。
- 内存预览凭据限时且单次使用；安装校验已暂存的每个文件，资源纳入包摘要。模拟服务测试覆盖预览后上游变化、重复凭据、重定向、大小写冲突和服务重建后读取。
- 不支持分支解析、私有仓库认证和授权来源范围以外的提交。契约测试覆盖模拟时钟超时、ZIP 符号链接和条目数上限，未穷举压缩格式和所有链接类型。

## N：版本和资源

- 包保存完整版本，安装默认禁用；新增版本为候选，切换禁用并要求重新确认。切换与删除携带活动摘要和修订标识，防止陈旧操作。每个包最多保留 20 个版本。
- 已确认包的文本资源在运行时进入私有快照；仅允许严格 UTF-8 的 md/txt/json/yaml/yml/csv，排除 scripts 和 SKILL.md，单文件 128 KiB、总计 512 KiB。资源工具和授权策略另行验证。
- `dotnet run --project tests/RegistryContracts/RegistryContracts.csproj -c Debug`：通过，覆盖模拟检索、预览、安装、资源变化、候选切换、禁用、修订冲突、回退、卸载。
- `dotnet run --project tests/CoreContracts/CoreContracts.csproj -c Debug`：通过，包含 JSON 和 SQLite 恢复测试；测试在来源资源变化后验证旧运行保留原资源，且公共视图不暴露内容。
- 两个独立进程使用相同修订号竞争启用，结果为一次成功、一次冲突。Windows 下锁定目标文件触发替换失败，原包字节不变且临时文件清除。列表可跳过损坏的 JSON 包。未模拟断电或多主机共享存储。
- P 修订：持久化目录限制 500 包及 64 MiB，超限拒绝写入，列表不再静默截断；启停必须核对目录修订号。RegistryContracts 的容量拒绝、重试和陈旧启用测试通过；Web `npm run build` 通过。

## O–P 集成回归

Sol / medium 负责设计和问题复核，Terra / medium 负责实现与回归。Profile 资源授权纳入执行身份，关闭时沿用原标识。CoreContracts 覆盖阶段授权、单次 4000 字符和整轮 16000 字符的读取预算、事件与公开运行脱敏。配置见[技能操作说明](skills-operations.md#配置第三方技能)。

Chrome 使用 `src/Application/Web/registry-browser.mjs` 的模拟接口验证搜索、详情、预览、安装、文件增删改对比、切换和卸载。本地目录键盘操作见[目录验收](skills-hi-j-verification.md)。未使用真实凭据完成外网安装。

最终在 Windows 使用独立 `--artifacts-path` 构建 Release 解决方案，0 警告、0 错误。直接运行该目录下的 CoreContracts、RegistryContracts 均通过。针对同一构建运行 `skills_smoke.py` 和 `skills_management_smoke.py`，JSON、SQLite 均通过。以上是本地验收，未执行生产发布。

## 复审与在线验证

- `python -B tests/ServerSmoke/registry_smoke.py --server <Server.dll>` 使用临时目录和 GitHub 公开仓库 anthropics/skills 的固定提交 `c82f95bc9d46711013adb11f692bcd915f559ce0`。JSON 与 SQLite 下均完成预览、安装、启用、会话选择、撤下下载配置后重启、再次使用及卸载。模型请求交给本机测试服务，未执行下载的脚本。
- `policy_smoke.py` 验证资源工具的结果分页返回 404，普通工具分页仍返回 200。资源读取预算按成功的原始读取累计，后续对话仅过滤涉及资源的调用批次。
- 通过 Server 请求 skills.sh 搜索和详情，未配置凭据时均返回 502 和 `registry_auth_failed`。当前环境缺少项目 OIDC 令牌，成功响应仅经模拟服务验证。
