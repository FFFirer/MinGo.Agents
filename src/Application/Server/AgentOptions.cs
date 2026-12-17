internal sealed class AgentOptions
{
    public const string SectionName = "Agent";

    public string? SessionDatabase { get; set; }
    public string? HarnessProfilesPath { get; set; }
    public bool SkillsEnabled { get; set; } = true;
    public bool EnableMeetingNotesSkill { get; set; }
    public SkillLibraryOptions[] SkillLibraries { get; set; } = [];
    public string SessionDirectory { get; set; } = "data/harness-sessions";
    public string ProviderSettingsPath { get; set; } = "data/providers.json";
    public Dictionary<string, ProviderOptions> Providers { get; set; } = [];
    public ConcurrencyOptions Concurrency { get; set; } = new();
    public UsageRate[] UsageRates { get; set; } = [];
    public ApprovalOptions Approval { get; set; } = new();
    public ToolOptions Tools { get; set; } = new();

    public sealed class SkillLibraryOptions
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Root { get; set; } = "";
        public string Scope { get; set; } = "application";
        public string Mode { get; set; } = "Flat";
    }

    public sealed class ProviderOptions
    {
        public string Kind { get; set; } = ServerConstants.CompatibleProvider;
        public string? Endpoint { get; set; }
        public string[] Models { get; set; } = [];
    }

    public sealed class ConcurrencyOptions
    {
        public int MaxActiveTurns { get; set; } = 8;
        public int DefaultMaxActiveTurnsPerProvider { get; set; } = 4;
        public Dictionary<string, ProviderLimit> Providers { get; set; } = [];
    }

    public sealed class ProviderLimit
    {
        public int MaxActiveTurns { get; set; }
    }

    public sealed class ApprovalOptions
    {
        public bool RequireWorkspaceEdit { get; set; } = true;
    }

    public sealed class ToolOptions
    {
        public ResearchOptions Research { get; set; } = new();
        public CodingOptions Coding { get; set; } = new();
    }

    public sealed class ResearchOptions
    {
        public string? BraveApiKey { get; set; }
        public string[] AllowedHosts { get; set; } = [];
    }

    public sealed class CodingOptions
    {
        public string? WorkspaceRoot { get; set; }
    }
}

internal sealed class McpStartupOptions
{
    public const string SectionName = AgentOptions.SectionName + ":Tools:Mcp";
    public const int MinimumTimeoutSeconds = 1;
    public const int MaximumTimeoutSeconds = 90;

    public string? Endpoint { get; set; }
    public string? ToolName { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
}
