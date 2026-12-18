using System.Text.RegularExpressions;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers;

/// <summary>Validates provider settings and builds provider registrations and model catalog entries.</summary>
internal static class ProviderCatalogBuilder
{
    public static (ModelProviderRegistration[] Providers, AgentModel[] Models) Build(ProviderSetting[] settings,
        SupplierRegistry suppliers, IReadOnlyDictionary<string, IModelProtocol> protocols, HttpClient http,
        ProviderCredentials credentials, Func<ProviderSetting, ModelSetting[]> viewModels)
    {
        var providers = new List<ModelProviderRegistration>();
        var models = new List<AgentModel>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in settings)
        {
            if (setting?.Id is not { Length: > 0 and <= 64 } id ||
                !Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]+\z") || !ids.Add(id))
                throw new ArgumentException("提供商 ID 必须唯一，并且只能包含字母、数字、下划线和连字符。");
            if (setting.Name is { } name && (name.Length > 120 || name.Any(char.IsControl)))
                throw new ArgumentException("提供商名称最多 120 字，且不能包含控制字符。");

            if (setting.Models is null || setting.Models.Any(m => string.IsNullOrWhiteSpace(m?.Id) ||
                m.Id != m.Id.Trim() || m.Id.Any(char.IsControl)) ||
                setting.Models.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != setting.Models.Length)
                throw new ArgumentException("模型 ID 必须非空且同一提供商内唯一。");

            var supplier = suppliers.Find(setting.Kind);
            var supported = supplier?.Protocols(setting).Where(protocols.ContainsKey).ToArray() ?? [];
            if (supported.Length == 0)
                throw new ArgumentException("提供商类型无效。");
            if (setting.Authentication is { } authentication &&
                (setting.Kind != ServerConstants.CompatibleProvider || authentication is not ("auto" or "none" or "bearer" or "api-key")))
                throw new ArgumentException("提供商认证方式无效。");
            if ((setting.Kind == ServerConstants.CompatibleProvider || supplier is DashScopeSupplier && setting.Endpoint is not null) &&
                (!Uri.TryCreate(setting.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0 ||
                ((setting.UseBaseAddress || supplier is DashScopeSupplier) && (endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0))))
                throw new ArgumentException("兼容提供商需要有效的 HTTP(S) 地址。基础地址不能包含查询或片段。");
            if (new[] { setting.ModelsEndpoint, setting.ChatEndpoint, setting.ResponsesEndpoint }.OfType<string>().Any(address =>
                (setting.Kind != ServerConstants.CompatibleProvider && supplier is not DashScopeSupplier) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                uri.GetLeftPart(UriPartial.Authority) != new Uri(setting.Endpoint!).GetLeftPart(UriPartial.Authority)))
                throw new ArgumentException("自定义接口地址必须与 API 地址使用相同的协议、主机和端口。");
            if (supplier is DashScopeSupplier && (setting.ChatEndpoint is not null || setting.ResponsesEndpoint is not null ||
                setting.ModelsEndpoint is not null && setting.Endpoint is null)) throw new ArgumentException("DashScope 使用基础地址与同源模型清单地址。");
            if (!setting.UseBaseAddress && (setting.ChatEndpoint is not null || setting.ResponsesEndpoint is not null))
                throw new ArgumentException("单独配置推理接口前，请启用基础地址。");

            if (setting.Models.Any(m => !supported.Contains(m.Protocol) ||
                (m.Protocols is { Length: > 0 } routes &&
                    (routes.Any(p => p is null || !supported.Contains(p.Id)) ||
                    routes.Select(p => p.Id).Distinct().Count() != routes.Length ||
                    !routes.Any(p => p.Id == m.Protocol) || (m.Enabled && !routes.Any(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))))) ||
                ((setting.Kind is "zen" or "opencode-go") && !Regex.IsMatch(m.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"))))
                throw new ArgumentException("模型默认协议或协议能力配置无效。");

            if (setting.Models.Any(m => m.ContextWindowOverride is < 1024))
                throw new ArgumentException("最大上下文必须是至少 1024 的整数。");
            if (setting.Models.SelectMany(m => m.Protocols ?? []).Any(p =>
                p.ContextWindow is < 1024 || p.MaxInputTokens is <= 0 || p.MaxOutputTokens is <= 0))
                throw new ArgumentException("模型上下文、输入或输出上限无效。");
            var effective = viewModels(setting).Select(model => ModelCapacityCatalog.Default.Apply(setting,
                ProviderDirectory.ResolveProtocols(supplier, model))).ToArray();
            providers.Add(new(id, ProviderDirectory.CreateAuthenticated(supplier!, setting with { Models = effective }, http, credentials, protocols: protocols)));

            models.AddRange(effective.Where(m => m.Enabled && !m.Unavailable &&
                (m.Protocols is not { Length: > 0 } ||
                 m.Protocols.Any(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))))
                .Select(m =>
                {
                    var routes = (m.Protocols ?? [])
                        .Where(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))
                        .ToArray();
                    var efforts = routes.Select(p => p.ReasoningEfforts ?? [])
                        .Aggregate((IEnumerable<string>?)null, (common, levels) => common is null ? levels : common.Intersect(levels))
                        ?.ToArray() ?? [];
                    var preferred = routes.FirstOrDefault(p => p.Id == m.Protocol) ?? routes.FirstOrDefault();
                    var defaultEffort = m.ReasoningEffortOverride is { } configuredEffort && efforts.Contains(configuredEffort)
                        ? configuredEffort : preferred?.DefaultReasoningEffort;
                    return new AgentModel($"{id}/{m.Id}", id, m.Id)
                    {
                        Protocols = routes.Select(p => new AgentModelProtocol(p.Id, p.ReasoningEfforts ?? [], p.DefaultReasoningEffort,
                            p.ContextWindow ?? m.ContextWindowOverride, p.MaxOutputTokens) { InputModalities = p.InputModalities ?? ["text"], MaxInputTokens = p.MaxInputTokens }).ToArray(),
                        ContextWindow = preferred?.ContextWindow ?? m.ContextWindowOverride,
                        MaxOutputTokens = preferred?.MaxOutputTokens,
                        ContextSource = preferred?.CatalogFields?.Contains("context_window") == true
                            ? $"catalog:{preferred.CapacitySource}@{preferred.CapacityCheckedOn}"
                            : (preferred?.ContextWindow ?? m.ContextWindowOverride) is null ? "application_default" : "model_configuration",
                        ReasoningEfforts = efforts,
                        DefaultReasoningEffort = defaultEffort is { } level && efforts.Contains(level)
                            ? level : null
                    };
                }));
        }
        return (providers.ToArray(), models.ToArray());
    }
}
