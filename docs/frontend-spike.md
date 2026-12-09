# Web2 前端迁移 spike

日期：2026-12-09。实验时基准：旧 Svelte `src/Application/Web`，目标：`src/Application/Web2`。

迁移已完成：原 Web2 已移至 `src/Application/Web`，替换旧 Svelte 前端；当前构建命令为 `npm run build --prefix src/Application/Web`。下文保留实验时命名，作为历史记录。

## 验证目标与结论

SolidJS + TypeScript + daisyUI 可以保留原版 DOM、Layout、交互和颜色。直接采用 daisyUI 默认尺寸、字重、按钮布局会改变界面；应通过统一按钮组件与低优先级兼容样式让原版外观成为最终规则。不得增加原版没有的顶栏、卡片、品牌文案或页面留白。

原版侧栏宽度 13.5rem；移动断点 760px；设置字段单列断点 520px。背景 #f8faf8，正文 #182b28，侧栏 #eaf1ed，主色 #205f4e，边线 #d1ded6 / #dce7e0，辅助文字 #49665e。字体为 system-ui、Microsoft YaHei、sans-serif。

## 实验中发现的问题

1. daisyUI `.btn` 会改变按钮高度、字重、对齐和抽屉关闭按钮的显示状态。统一使用 `Button.tsx`，在 `style.css` 使用 `:where(.btn)` 隔离默认外观，交由原版全局样式定义最终尺寸和状态。
2. 原版设置页有允许不存在的 DOM 节点，例如列表页没有 `settings-form`。迁移接口不能突然将这些可选节点变成抛错节点。
3. Svelte 局部样式不能遗漏，也不能直接作为全局元素规则复制。MCP 样式迁入 `component-styles.css` 并限定在 `.mcp-settings` 内。
4. JSX 会裁剪部分换行空白。内联标签、输入框和按钮之间的空白需要显式保留；表格结构内不能插入文本节点。
5. Solid props 不应解构后保存为普通局部值。组件直接读取 props，挂载桥更新信号时保留组件实例及选择面板状态。
6. 事件监听、目录请求与浮动定位订阅必须清理；effect 返回清理函数由公共适配器注册 onCleanup，onMount 的清理也显式注册。
7. 视觉数据必须固定。用量页固定起止时间；提供商模型发现可能改变模型数量，需要两版同时重新采集，不能将数据差异误当作 CSS 差异。

## 结构

- Layout.tsx：唯一页面布局、导航、移动抽屉、离线提示。
- Button.tsx / Icon.tsx：统一按钮和原版 SVG 图标。
- *Page.tsx：独立页面，拥有页面标题和页面状态。
- ComposerPicker、ModelPicker、WorkspacePicker：共享选择器与业务包装。
- Transcript、AgentMessage、MarkdownMessage、ToolActivity：消息展示组件。
- McpSettings、DirectoryPicker、DirectoryPickerDialog、Table、TokenTrend、Inspect：独立功能组件。
- api.ts / types.ts：请求协议与共享类型。
- app.ts / settings.ts / render-component.tsx / view-state.ts：复用原版业务流程的迁移适配层。

## 适用边界

当前 TypeScript 构建执行 tsc --noEmit；迁移适配层仍使用动态 DOM、Record<string, any> 和部分 any props，tsconfig 尚未开启 strict。不能将其描述为严格类型迁移完成。新增组件应使用显式接口，后续逐模块收紧旧适配器，不能通过 @ts-nocheck 或删除类型检查消除错误。

视觉核对只证明报告中记录的页面与状态。流式中断、真实工具执行、模型请求、配置保存等外部副作用未在本次视觉核对中全部执行，不能由截图通过推导端到端行为全部通过。

## 证据

见 [视觉报告](frontend-visual-review.md)、`.artifacts/web2-visual/metrics.json` 和对应原版、Web2、差异截图。视觉核对使用 agent-browser；像素计算使用 Pillow。
