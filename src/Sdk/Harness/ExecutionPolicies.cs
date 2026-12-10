using System.Text;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public enum ToolAuthorization { Allow, Deny, RequireApproval }
public sealed record ToolInvocation(Guid SessionId, Guid RunId, string? StageId, string OperationId,
    ToolCall Call, string ArgumentsHash);
public sealed record ToolResult(string Content, bool IsError = false);
public interface IToolAuthorizer
{
    ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation, CancellationToken ct);
}
public interface IToolResultProjector
{
    ValueTask<ToolResult> ProjectAsync(ToolInvocation invocation, ToolResult result, CancellationToken ct);
}
/// <summary>A filter creates independent state for each model call; sessions are SDK-owned.</summary>
public interface ITextFilter
{
    ITextFilterSession CreateSession();
}
public interface ITextFilterSession : IAsyncDisposable
{
    ValueTask<string> PushAsync(string delta, bool isFinal, CancellationToken ct);
}
/// <summary>Receives a detached public event. Failures are diagnostic and never commit execution state.</summary>
public interface IHarnessObserver
{
    ValueTask ObserveAsync(AgentEvent item, CancellationToken ct);
}

/// <summary>Streaming literal redaction, including matches split between deltas.</summary>
public sealed class RedactingTextFilter : ITextFilter
{
    private readonly string[] literals;
    private readonly string replacement;
    public RedactingTextFilter(IEnumerable<string> literals, string replacement = "[redacted]")
    {
        this.literals = literals.Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        if (this.literals.Any(string.IsNullOrEmpty)) throw new ArgumentException("Redaction literals cannot be empty.");
        this.replacement = replacement ?? throw new ArgumentNullException(nameof(replacement));
    }
    public ITextFilterSession CreateSession() => new Session(literals, replacement);
    private sealed class Session(string[] literals, string replacement) : ITextFilterSession
    {
        private string pending = "";
        private bool ended;
        public ValueTask<string> PushAsync(string delta, bool isFinal, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ended) throw new InvalidOperationException("The text filter session has ended.");
            var input = pending + delta;
            var output = new StringBuilder();
            var index = 0;
            while (index < input.Length)
            {
                // Delay ambiguous prefixes, including a shorter literal which prefixes a longer one.
                if (!isFinal && literals.Any(literal => literal.Length > input.Length - index &&
                    literal.AsSpan().StartsWith(input.AsSpan(index), StringComparison.Ordinal))) break;
                var match = literals.FirstOrDefault(literal => input.AsSpan(index).StartsWith(literal, StringComparison.Ordinal));
                if (match is not null) { output.Append(replacement); index += match.Length; }
                else output.Append(input[index++]);
            }
            pending = input[index..];
            ended = isFinal;
            return ValueTask.FromResult(output.ToString());
        }
        public ValueTask DisposeAsync() { pending = ""; ended = true; return ValueTask.CompletedTask; }
    }
}

public sealed class HarnessPolicyException(string code) : AgentExecutionException(code);
