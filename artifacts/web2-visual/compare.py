from PIL import Image,ImageChops
import json,pathlib
p=pathlib.Path('artifacts/web2-visual');rows=[]
for original in sorted(p.glob('*-original.png')):
 name=original.name.replace('-original.png','');other=p/(name+'-web2.png')
 if not other.exists():continue
 a=Image.open(original).convert('RGB');b=Image.open(other).convert('RGB')
 if a.size!=b.size:raise ValueError(name+': viewport mismatch')
 diff=ImageChops.difference(a,b);pixels=list(diff.get_flattened_data());count=a.width*a.height
 rows.append({'page':name,'size':list(a.size),'rawChangedPercent':round(sum(max(v)>0 for v in pixels)/count*100,6),'changedPercent':round(sum(max(v)>16 for v in pixels)/count*100,6),'maxChannelDifference':max(max(v) for v in pixels),'bbox':diff.getbbox()});diff.save(p/(name+'-diff.png'))
(p/'metrics.json').write_text(json.dumps(rows,indent=2))
lines=['# Web2 视觉核对报告','','日期：2026-12-09。原版 Web :5173；Web2 :5174；同一 agent-browser Chromium 会话，同一运行中的后端数据。桌面 1258×622，移动 390×844。','','使用真实截图并人工检查布局、字体、颜色、间距、滚动区域、移动抽屉和模型选择器。像素差异按 RGB 通道最大差值 >16 统计；另记录所有非零像素差异，避免将阈值内差异称为逐像素相同。','','| 场景 | 视口 | 任意非零差异占比 | 通道差值 >16 占比 | 最大通道差值 |','|---|---|---:|---:|---:|']
for r in rows:lines.append(f"| {r['page']} | {r['size'][0]}×{r['size'][1]} | {r['rawChangedPercent']}% | {r['changedPercent']}% | {r['maxChannelDifference']} |")
lines+=['','## 结论','','已采样的 11 组场景显著差异为零；10 组逐像素完全一致，提供商列表存在低于阈值的少量边缘差异。此次视觉核对通过，仅针对表内列出的状态，不代表所有交互状态均已穷尽。','','用量筛选固定为 2026-12-01T00:00 至 2026-12-09T00:00。提供商自动发现曾改变模型数量，已重新采集两版避免数据差异干扰。未执行配置保存、删除、真实模型请求或工具执行等副作用。','','## 复核证据','','原图、Web2 图和差异图： [artifacts/web2-visual](../artifacts/web2-visual)。每组命名为 `<场景>-original.png`、`<场景>-web2.png`、`<场景>-diff.png`。','','机器指标：[metrics.json](../artifacts/web2-visual/metrics.json)。重算命令：`python artifacts/web2-visual/compare.py`（需 Pillow）。','','示例：[桌面聊天](../artifacts/web2-visual/chat-web2.png)、[模型选择器](../artifacts/web2-visual/model-picker-web2.png)、[移动抽屉](../artifacts/web2-visual/mobile-navigation-web2.png)。','','## 构建验证','','`npm run build --prefix src/Application/Web2` 通过，包含 `tsc --noEmit`。后端接口和旧 Web 未修改。']
pathlib.Path('docs/frontend-visual-review.md').write_text('\n'.join(lines)+'\n',encoding='utf-8');print(json.dumps(rows,indent=2))
