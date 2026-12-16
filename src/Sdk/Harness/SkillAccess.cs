using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal sealed class SkillAccessException(string code) : AgentExecutionException(code);
internal sealed class DuplicateTurnException() : AgentExecutionException("execution_already_accepted");

internal static class SkillAccess
{
    internal static IReadOnlyList<SkillDescriptor> List(AgentSession session, RuntimeRegistrations registrations,
        HarnessOptions options)
    {
        if (options.Skills is null) return [];
        var tools = new Lazy<IReadOnlyDictionary<string, AgentTool>>(() =>
            registrations.ResolveTools(session, HarnessPlan.Compile(session.Plan), options));
        return options.Skills.List(session)
            .Where(skill => options.AllowSkill?.Invoke(session, skill) != false)
            .Select(skill => CheckCapabilities(session, skill, options, tools)).ToArray();
    }

    private static SkillDescriptor CheckCapabilities(AgentSession session, SkillDescriptor skill,
        HarnessOptions options, Lazy<IReadOnlyDictionary<string, AgentTool>> tools)
    {
        if (!skill.Available) return skill;
        if (skill.RequiresWorkspace && (session.WorkspaceId is not { } id || options.WorkspaceAvailable?.Invoke(id) == false))
            return skill with { UnavailableReason = "workspace_required" };
        if (skill.RequiredTools.Any(name => !tools.Value.ContainsKey(name) ||
            session.Plan.Stages.Count > 0 && !session.Plan.Stages.Any(stage => stage.ToolNames.Contains(name, StringComparer.Ordinal))))
            return skill with { UnavailableReason = "tool_required" };
        return skill;
    }

    internal static SkillSnapshot? Resolve(AgentSession session, SkillSelection? selection, AgentRun? previous,
        HarnessOptions options, IReadOnlyDictionary<string, AgentTool> tools)
    {
        SkillSnapshot snapshot;
        if (previous is not null)
        {
            if (previous.Skill is null && previous.SkillSnapshot is null) return null;
            snapshot = previous.SkillSnapshot ?? throw new SkillAccessException("skill_snapshot_invalid");
            if (previous.Skill?.Id != snapshot.Descriptor.Id || previous.Skill.Digest != snapshot.Descriptor.Digest)
                throw new SkillAccessException("skill_snapshot_invalid");
        }
        else
        {
            if (selection is null) return null;
            if (string.IsNullOrWhiteSpace(selection.Id) || string.IsNullOrWhiteSpace(selection.Digest))
                throw new SkillAccessException("invalid_skill_selection");
            snapshot = options.Skills?.Resolve(session, selection) ?? throw new SkillAccessException("skill_unavailable");
            if (snapshot.Descriptor.Id != selection.Id || snapshot.Descriptor.Digest != selection.Digest ||
                string.IsNullOrWhiteSpace(snapshot.Text)) throw new SkillAccessException("skill_unavailable");
            if (snapshot.Descriptor.RequiredTools.Count > 0)
                snapshot = snapshot with { Descriptor = snapshot.Descriptor with
                    { RequiredTools = Array.AsReadOnly(snapshot.Descriptor.RequiredTools.ToArray()) } };
        }
        if (options.AllowSkill?.Invoke(session, snapshot.Descriptor) == false)
            throw new SkillAccessException("skill_forbidden");
        if (!CheckCapabilities(session, snapshot.Descriptor, options, new(tools)).Available)
            throw new SkillAccessException("skill_capability_missing");
        return snapshot;
    }
}
