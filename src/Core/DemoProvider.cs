using System.Runtime.CompilerServices;
namespace MinGo.Agents.Core;

public sealed class DemoProvider : IModelProvider
{
    public string Id => "demo";

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(string model, IReadOnlyList<AgentMessage> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var last = history[^1];
        if (last.Role == "user" && last.Text.Trim().Equals("/time", StringComparison.OrdinalIgnoreCase))
        {
            yield return new ModelUpdate(Tool: new ToolCall("demo-time", "utc_time", "{}"));
            yield break;
        }

        var reply = last.Role == "tool"
            ? "当前 UTC 时间：" + last.Text
            : $"演示模型 · 第 {history.Count(m => m.Role == "user")} 轮\n\n你说：{last.Text}\n\n输入 /time 可以体验工具调用。";
        foreach (var part in reply.Chunk(8))
        {
            await Task.Delay(18, cancellationToken);
            yield return new ModelUpdate(new string(part));
        }
    }
}
