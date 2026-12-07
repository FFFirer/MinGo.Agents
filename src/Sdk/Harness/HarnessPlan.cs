namespace MinGo.Agents.Harness;

public static class HarnessPlan
{
    public static HarnessDefinition Compile(HarnessDefinition preset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(preset.Id);
        ArgumentOutOfRangeException.ThrowIfNegative(preset.MaxToolRounds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(preset.Version);
        if (preset.RequiredTools.Any(name => !preset.ToolNames.Contains(name, StringComparer.Ordinal)))
            throw new ArgumentException("Required tools must be included in the harness tool list.", nameof(preset));
        var names = preset.ToolNames.ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var remainingRounds = preset.MaxToolRounds;
        foreach (var stage in preset.Stages)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(stage.Id);
            if (stage.InputsFromStages?.Any(id => !ids.Contains(id)) == true)
                throw new ArgumentException($"Stage '{stage.Id}' must consume earlier stages.", nameof(preset));
            if (!ids.Add(stage.Id) || stage.MaxToolRounds < 0 || stage.MaxToolRounds > remainingRounds ||
                stage.ToolNames.Any(name => !names.Contains(name)))
                throw new ArgumentException($"Invalid stage '{stage.Id}' in preset '{preset.Id}'.", nameof(preset));
            remainingRounds -= stage.MaxToolRounds;
        }
        return preset with
        {
            ToolNames = Array.AsReadOnly(preset.ToolNames.ToArray()),
            RequiredTools = Array.AsReadOnly(preset.RequiredTools.ToArray()),
            Stages = Array.AsReadOnly(preset.Stages.Select(stage => stage with
            {
                ToolNames = Array.AsReadOnly(stage.ToolNames.ToArray()),
                InputsFromStages = stage.InputsFromStages is { } inputs ? Array.AsReadOnly(inputs.ToArray()) : null
            }).ToArray())
        };
    }
}
