# Web2 视觉核对报告

日期：2026-12-09。原版 Web :5173；Web2 :5174；同一 agent-browser Chromium 会话，同一运行中的后端数据。桌面 1258×622，移动 390×844。

使用真实截图并人工检查布局、字体、颜色、间距、滚动区域、移动抽屉和模型选择器。像素差异按 RGB 通道最大差值 >16 统计；另记录所有非零像素差异，避免将阈值内差异称为逐像素相同。

| 场景 | 视口 | 任意非零差异占比 | 通道差值 >16 占比 | 最大通道差值 |
|---|---|---:|---:|---:|
| chat | 1258×622 | 0.0% | 0.0% | 0 |
| harnesses | 1258×622 | 0.0% | 0.0% | 0 |
| mobile-chat | 390×844 | 0.0% | 0.0% | 0 |
| mobile-navigation | 390×844 | 0.0% | 0.0% | 0 |
| mobile-providers | 390×844 | 0.0% | 0.0% | 0 |
| model-picker | 1258×622 | 0.0% | 0.0% | 0 |
| providers | 1258×622 | 0.000511% | 0.0% | 1 |
| tools | 1258×622 | 0.0% | 0.0% | 0 |
| usage | 1258×622 | 0.0% | 0.0% | 0 |
| workflows | 1258×622 | 0.0% | 0.0% | 0 |
| workspaces | 1258×622 | 0.0% | 0.0% | 0 |

## 结论

已采样的 11 组场景显著差异为零；10 组逐像素完全一致，提供商列表存在低于阈值的少量边缘差异。此次视觉核对通过，仅针对表内列出的状态，不代表所有交互状态均已穷尽。

用量筛选固定为 2026-12-01T00:00 至 2026-12-09T00:00。提供商自动发现曾改变模型数量，已重新采集两版避免数据差异干扰。未执行配置保存、删除、真实模型请求或工具执行等副作用。

## 复核证据

原图、Web2 图和差异图： [.artifacts/web2-visual](../.artifacts/web2-visual)。每组命名为 `<场景>-original.png`、`<场景>-web2.png`、`<场景>-diff.png`。

机器指标：[metrics.json](../.artifacts/web2-visual/metrics.json)。重算命令：`python .artifacts/web2-visual/compare.py`（需 Pillow）。

示例：[桌面聊天](../.artifacts/web2-visual/chat-web2.png)、[模型选择器](../.artifacts/web2-visual/model-picker-web2.png)、[移动抽屉](../.artifacts/web2-visual/mobile-navigation-web2.png)。

## 构建验证

`npm run build --prefix src/Application/Web2` 通过，包含 `tsc --noEmit`。后端接口和旧 Web 未修改。

## 正式替换后的入口

原 Web2 已迁至 `src/Application/Web`，旧 Svelte Web 已删除。当前验证命令为 `npm run build --prefix src/Application/Web`，开发端口恢复为 5173。上面的目录、端口和截图命名记录的是迁移实验时的两版对照。
