import { createMemo, For, Show } from "solid-js";
import Button from "./Button.tsx";
import { formatTokens } from "./format-tokens.ts";

export default function ContextScale(p: { maximum: number; value: number; disabled?: boolean; onSelect: (tokens: number) => void }) {
  const stops = createMemo(() => {
    const presets = [8_000, 16_000, 32_000, 64_000, 128_000, 200_000, 400_000, 1_000_000]
      .filter(n => n <= p.maximum);
    return presets.length ? presets : p.maximum >= 1024 ? [p.maximum] : [];
  });
  const index = () => stops().reduce((closest, n, i, values) =>
    Math.abs(n - p.value) < Math.abs(values[closest] - p.value) ? i : closest, 0);
  return <div class="model-picker-efforts" role="group" aria-label="上下文大小">
    <span>上下文</span>
    <div class="model-picker-effort-scale">
      <Show when={stops().length > 1}>
        <input type="range" min="0" max={stops().length - 1} step="1" value={index()}
          disabled={p.disabled} aria-label="上下文大小" aria-orientation="vertical" aria-valuetext={`${p.value} tokens`}
          onChange={e => p.onSelect(stops()[e.currentTarget.valueAsNumber])} />
      </Show>
      <div class="model-picker-effort-stops">
        <For each={stops().toReversed()}>{n => <Button type="button" disabled={p.disabled}
          aria-pressed={n === p.value} aria-label={`${n} tokens`} title={`${n.toLocaleString()} tokens`} onClick={() => p.onSelect(n)}>{formatTokens(n)}</Button>}</For>
      </div>
    </div>
  </div>;
}
