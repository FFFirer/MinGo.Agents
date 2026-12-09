import { Show, For } from "solid-js";
export default function ProviderList(p: {
  providers: import("./types.ts").Provider[];
  typeNames: Record<
    string,
    {
      name: string;
    }
  >;
}) {
  return (
    <Show
      when={p.providers.length}
      fallback={<p>还没有提供商。添加后可配置连接与可用模型。</p>}
    >
      <ul class="provider-list">
        <For each={p.providers}>
          {(provider) => (
            <li>
              <div>
                <strong>{provider.name || provider.id}</strong>
                <small>{`${p.typeNames[provider.kind]?.name ?? provider.kind} · ${provider.models.filter((model) => model.enabled !== false && !model.unavailable).length} / ${provider.models.length} 个模型已启用`}</small>
              </div>
              <a
                class="button-link"
                href={
                  "/settings/providers/" +
                  encodeURIComponent(provider.id) +
                  "/edit"
                }
                aria-label={"编辑 " + provider.id}
              >
                编辑
              </a>
            </li>
          )}
        </For>
      </ul>
    </Show>
  );
}
