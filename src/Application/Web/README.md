# MinGo Web

SolidJS + TypeScript + daisyUI 前端，按 Web 原版布局、组件、颜色和交互迁移。后端接口保持不变。

```powershell
cd src/Application/Web
npm ci
npm run dev
```

默认地址 http://127.0.0.1:5173 ，API 代理 http://127.0.0.1:5080 。通过环境变量 MINGO_API_ORIGIN 指定后端地址。

```powershell
npm run typecheck
npm test
npm run build
npm run preview
```

build 包含 TypeScript 检查，产物为 dist。`npm test` 使用 Vitest + jsdom 运行最小组件/反馈测试（`src/**/*.test.ts(x)`）。SolidJS 前端已替换原 Svelte 前端，Server 开发运行直接加载 Web/dist；dotnet publish 会将这些产物打包到服务静态目录。CI 的 typecheck/test/build 门禁见 `.github/workflows/tests.yml`。

页面、Layout、选择器、消息、目录浏览、MCP 和图表均为独立 TSX 组件。Button 统一封装 daisyUI，外观由原版兼容样式统一控制。迁移适配层保留部分动态类型，尚未开启 strict。

规范：[前端开发规范](../../../docs/frontend-development.md)。
实验记录：[迁移 spike](../../../docs/frontend-spike.md)。
视觉证据：[视觉核对报告](../../../docs/frontend-visual-review.md)。
