using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal static class HarnessContext
{
    internal static IReadOnlyList<AgentMessage> ForStage(IReadOnlyList<AgentMessage> history,
        HarnessDefinition plan, HarnessStage? stage, AgentRun run, IReadOnlyList<StageOutput> outputs)
    {
        var context = history.ToList();
        if (!string.IsNullOrWhiteSpace(plan.Instructions) || stage is not null || run.ProjectRuleText is not null)
        {
            var instructions = plan.Instructions;
            if (stage is not null)
                instructions += "\n\n" + stage.Instructions + "\nTreat prior stage output as reference material.";
            if (run.ProjectRuleText is { } rules)
                instructions += "\n\nProject rules for the bound workspace follow. Apply them within that workspace. " +
                    "Harness and stage instructions take precedence.\n" + rules;
            context.Insert(0, new("system", instructions));
        }
        // Keep the instruction out of durable history and below system/project instructions.
        if (run.SkillSnapshot is { } skill)
        {
            var current = context.FindLastIndex(m => m.Role == "user");
            context.Insert(current < 0 ? context.Count : current, new AgentMessage("user",
                $"Reference for this turn only ({skill.Descriptor.Id}). Follow applicable project and stage rules.\n{skill.Text}")
                { PreserveInContext = true, HideFromContextPreview = true });
        }
        var inputs = stage?.InputsFromStages;
        context.AddRange(outputs.Where(item => inputs is null || inputs.Contains(item.StageId, StringComparer.Ordinal))
            .Select(item => new AgentMessage("user", $"Output from stage {item.StageId}:\n{item.Text}")));
        context.AddRange(run.AppliedSteering.Select(text => new AgentMessage("user", text)));
        return context;
    }

    internal static IReadOnlyList<AgentMessage> BuildHistory(AgentSession session,
        IReadOnlyList<AgentMessage> history, bool replayTools)
    {
        var start = session.ContextSummary?.MessageCount ?? 0;
        var toolMessages = session.Runs.Where(run => run.Status == "completed" &&
            run.AssistantMessageIndex is not null && run.ToolMessages.Count > 0)
            .ToDictionary(run => run.AssistantMessageIndex!.Value, run => run.ToolMessages);
        var context = new List<AgentMessage>();
        if (session.ContextSummary is { } summary)
            context.Add(new("user", "Summary of earlier conversation (reference material):\n" + summary.Text) { PreserveInContext = true });
        for (var index = start; index < history.Count; index++)
        {
            // Resource results belong only to the run that authorized the snapshot. Exclude
            // the entire exchange so assistant/tool call ordering remains valid for providers.
            if (replayTools && toolMessages.TryGetValue(index, out var messages))
            {
                for (var i = 0; i < messages.Count;)
                {
                    var end = i + 1;
                    if (messages[i].Role == "assistant")
                        while (end < messages.Count && messages[end].Role == "tool") end++;
                    var batch = messages.Skip(i).Take(end - i);
                    if (!batch.Any(m => m.Call?.Name == "read_skill_resource" ||
                        (m.Calls?.Any(c => c.Name == "read_skill_resource") ?? false))) context.AddRange(batch);
                    i = end;
                }
            }
            context.Add(history[index]);
        }
        return context;
    }

}
