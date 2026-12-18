using MinGo.Agents.Harness;
using MinGo.Agents.Tools;

internal static class ApiSupport
{
    internal static AgentSession PublicSession(AgentSession session) => session.ForPublicView();
    internal static IResult Busy() => Results.Conflict(new { message = "此会话正在处理另一项操作。" });
    internal static IResult RevisionConflict() => Results.Conflict(new { message = "会话配置已变化，请刷新后重新确认。" });
    internal static object WorkspaceChoices(ToolSettings store)
    {
        var view = store.Workspaces();
        return new { view.Enabled, items = view.Items.Where(item => view.Enabled && item.Active)
            .Select(item => new { item.Id, item.Name, item.Root }).ToArray() };
    }
}
