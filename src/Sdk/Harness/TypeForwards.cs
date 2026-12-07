using System.Runtime.CompilerServices;
using MinGo.Agents.Harness;

[assembly: TypeForwardedTo(typeof(ISessionStore))]
[assembly: TypeForwardedTo(typeof(AgentSession))]
[assembly: TypeForwardedTo(typeof(AgentRun))]
[assembly: TypeForwardedTo(typeof(HarnessStageRun))]
[assembly: TypeForwardedTo(typeof(ProjectRules))]
[assembly: TypeForwardedTo(typeof(ApprovalDecision))]
[assembly: TypeForwardedTo(typeof(StageOutput))]
[assembly: TypeForwardedTo(typeof(HarnessDefinition))]
[assembly: TypeForwardedTo(typeof(HarnessStage))]
