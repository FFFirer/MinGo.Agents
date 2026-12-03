import { useEffect, useState } from "preact/hooks";
import { json } from "./api.js";
import { toolsPath } from "./routes.js";

const purposes = {
  research: "检索网页和只读工作区，交付带来源的调研结论。",
  "research-brief": "先收集证据，再根据证据撰写带来源的简报。",
  coding: "检查工作区代码，应用修改并报告验证结果。"
};

export function HarnessesPage() {
  const [presets, setPresets] = useState(null);
  const [selectedId, setSelectedId] = useState(null);
  const [error, setError] = useState("");
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    json("/presets", "GET", undefined, controller.signal)
      .then(setPresets)
      .catch(error => {
        if (!controller.signal.aborted) setError(error.message);
      });
    return () => controller.abort();
  }, [attempt]);

  const selected = presets?.find(preset => preset.id === selectedId) ?? presets?.[0];
  return <main id="settings">
    <div class="settings-heading"><h1>Harness 清单</h1></div>
    <div class="tool-browser">
      <section class="tool-list-panel" aria-label="Harness 列表" aria-busy={!presets && !error}>
        <div class="tool-list-status" role="status">
          {!presets && !error && "正在加载 Harness…"}
          {presets?.length === 0 && "当前没有 Harness 预设。"}
        </div>
        {error && <>
          <p role="alert">加载 Harness 失败。{error}</p>
          <button type="button" onClick={() => { setError(""); setAttempt(value => value + 1); }}>重试</button>
        </>}
        {selected && <label class="tool-search">
          选择 Harness
          <select value={selected.id} onChange={event => setSelectedId(event.currentTarget.value)}>
            {presets.map(preset => <option key={preset.id} value={preset.id}>{preset.name}</option>)}
          </select>
        </label>}
      </section>
      {selected && <section class="tool-details" aria-labelledby="harness-detail-title">
        <h2 id="harness-detail-title">{selected.name}</h2>
        {purposes[selected.id] && <p>{purposes[selected.id]}</p>}
        <dl>
          <dt>预设 ID</dt><dd><code>{selected.id}</code></dd>
          <dt>每轮对话的工具轮数上限</dt><dd>{selected.maxToolRounds}</dd>
        </dl>
        {selected.stages?.length > 0 && <>
          <h3>执行顺序</h3>
          <ol>
            {selected.stages.map(stage => <li key={stage.id}>
              {stage.name} · {stage.maxToolRounds > 0 ? "最多 " + stage.maxToolRounds + " 轮工具调用" : "仅生成文本"}
            </li>)}
          </ol>
        </>}
        <h3>工具</h3>
        {selected.toolNames.length > 0 && <p>
          {selected.toolNames.length - selected.missingTools.length}/{selected.toolNames.length} 个工具已配置
        </p>}
        {selected.toolNames.length ? <ul>
          {selected.toolNames.map(name => <li key={name}>
            <code>{name}</code> · {selected.missingTools.includes(name) ? "未配置" : "已配置"}
          </li>)}
        </ul> : <p>此预设没有工具。</p>}
        <p><a href={toolsPath}>前往工具清单</a></p>
        <details>
          <summary>系统指令</summary>
          <pre>{selected.instructions}</pre>
        </details>
      </section>}
    </div>
  </main>;
}
