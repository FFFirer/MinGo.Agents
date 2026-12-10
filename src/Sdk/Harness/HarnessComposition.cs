using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Harness;

/// <summary>IDs are unique across a builder. Ordering references must belong to the same middleware stage.</summary>
public sealed record HarnessComponent(string Id, string Version = "1",
    IReadOnlyList<string>? Before = null, IReadOnlyList<string>? After = null);

/// <summary>A factory transfers the resource to one execution scope. Instance registrations remain borrowed.</summary>
public sealed record HarnessMiddlewareInstance<T>(T Handler, object? Resource = null) where T : Delegate;

internal sealed record MiddlewareRegistration<T>(HarnessComponent Component,
    Func<HarnessMiddlewareInstance<T>> Factory) where T : Delegate;

internal sealed class HarnessComposition(
    MiddlewareRegistration<RunMiddleware>[] runs,
    MiddlewareRegistration<ModelMiddleware>[] models,
    MiddlewareRegistration<ToolMiddleware>[] tools, string identity,
    IToolAuthorizer[]? authorizers = null, IToolResultProjector[]? projectors = null,
    ITextFilter[]? filters = null, IHarnessObserver[]? observers = null, Action<string>? diagnostic = null)
{
    internal static HarnessComposition Empty { get; } = new([], [], [], "");
    internal string Identity { get; } = identity;

    internal async ValueTask<Scope> OpenAsync()
    {
        var scope = new Scope();
        try
        {
            scope.Pipeline = new(Create(runs), Create(models), Create(tools),
                authorizers ?? [], projectors ?? [], filters ?? [], observers ?? [], diagnostic);
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }

        T[] Create<T>(MiddlewareRegistration<T>[] entries) where T : Delegate => entries.Select(entry =>
        {
            var instance = entry.Factory() ?? throw new InvalidOperationException("A middleware factory returned null.");
            if (instance.Resource is { } resource)
            {
                if (resource is not IDisposable && resource is not IAsyncDisposable)
                    throw new ArgumentException("An owned resource must be disposable.");
                scope.Resources.Add(resource);
            }
            return instance.Handler ?? throw new InvalidOperationException("A middleware factory returned no handler.");
        }).ToArray();
    }

    internal sealed class Scope : IAsyncDisposable
    {
        internal HarnessPipeline Pipeline { get; set; } = new([], [], []);
        internal List<object> Resources { get; } = [];
        public async ValueTask DisposeAsync()
        {
            var resources = Resources.AsEnumerable().Reverse().Distinct(ReferenceEqualityComparer.Instance).ToArray();
            Resources.Clear();
            List<Exception>? failures = null;
            foreach (var resource in resources)
            {
                try
                {
                    if (resource is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                    else ((IDisposable)resource).Dispose();
                }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            if (failures is not null) throw new AggregateException("Middleware resource cleanup failed.", failures);
        }
    }

    internal static HarnessComponent Freeze(HarnessComponent component)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(component.Version);
        if ((component.Before ?? []).Concat(component.After ?? []).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Ordering references must have an ID.");
        return component with
        {
            Before = Array.AsReadOnly((component.Before ?? []).ToArray()),
            After = Array.AsReadOnly((component.After ?? []).ToArray())
        };
    }

    internal static MiddlewareRegistration<T>[] Order<T>(IReadOnlyList<MiddlewareRegistration<T>> entries) where T : Delegate
    {
        var byId = entries.ToDictionary(entry => entry.Component.Id, StringComparer.Ordinal);
        var incoming = byId.Keys.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            foreach (var target in entry.Component.Before ?? []) Add(entry.Component.Id, target);
            foreach (var source in entry.Component.After ?? []) Add(source, entry.Component.Id);
        }
        var result = new List<MiddlewareRegistration<T>>();
        var remaining = entries.ToList();
        while (remaining.Count > 0)
        {
            // Stable topological order: use original registration order to break ties.
            var next = remaining.FirstOrDefault(entry => incoming[entry.Component.Id].Count == 0)
                ?? throw new ArgumentException("Middleware ordering contains a cycle.");
            result.Add(next);
            remaining.Remove(next);
            foreach (var dependencies in incoming.Values) dependencies.Remove(next.Component.Id);
        }
        return result.ToArray();

        void Add(string from, string to)
        {
            if (!byId.ContainsKey(from) || !byId.ContainsKey(to))
                throw new ArgumentException($"Ordering reference '{from}' → '{to}' is missing or belongs to another stage.");
            incoming[to].Add(from);
        }
    }

    internal static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Compatibility registrations have a stable method identity. Hosts version captured configuration explicitly.
    internal static string Describe(Delegate? callback) => callback is null ? "" :
        string.Join("|", callback.GetInvocationList().Select(item =>
            $"{item.Method.DeclaringType?.FullName}:{item.Method}:{Convert.ToHexString(SHA256.HashData(item.Method.GetMethodBody()?.GetILAsByteArray() ?? Encoding.UTF8.GetBytes(item.Method.Name)))}"));
}
