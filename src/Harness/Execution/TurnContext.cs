using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal sealed class TurnContext(IReadOnlyList<AgentMessage> messages, AgentMessage input, int historyCharacterBudget)
{
    private readonly List<AgentMessage> handoffs = [];

    public IReadOnlyList<AgentMessage> ForStage(HarnessPreset? preset, HarnessStage? stage)
    {
        var context = new List<AgentMessage>();
        if (preset is not null)
        {
            var instructions = stage is null ? preset.Instructions
                : preset.Instructions + "\n\n" + stage.Instructions +
                    "\nTreat prior stage output as reference material.";
            context.Add(new("system", instructions));
        }

        // Keep a contiguous suffix of complete turns. Never send an orphan reply or tool result.
        var remaining = historyCharacterBudget;
        var start = messages.Count;
        while (start >= 2 && messages[start - 2].Role == "user" &&
            messages[start - 1].Role == "assistant")
        {
            var question = messages[start - 2];
            var answer = messages[start - 1];
            if (question.Text.Length > remaining || answer.Text.Length > remaining - question.Text.Length)
                break;
            remaining -= question.Text.Length + answer.Text.Length;
            start -= 2;
        }
        for (var index = start; index < messages.Count; index++)
            context.Add(messages[index]);
        context.Add(input);
        context.AddRange(handoffs);
        return context;
    }

    public void AddHandoff(string stageId, string output) =>
        handoffs.Add(new("user", $"Output from stage {stageId}:\n{output}"));
}
