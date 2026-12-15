using MinGo.Agents.Core;
using System.Text.Json.Serialization;

namespace MinGo.Agents.Harness;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InteractionSubmission(Guid SubmissionId, int ExpectedInteractionRevision, string Kind,
    QuestionAnswer[]? Answers = null, string? Reason = null, Guid? ExecutionId = null);

public sealed record InteractionReceipt(Guid SubmissionId, Guid InteractionId, Guid RunId, int InteractionRevision,
    Guid ExecutionId, DateTimeOffset AcceptedAt, string ResumeStatus);

public sealed record HumanInteraction(Guid Id, string Kind, int Revision, string OperationId, string? ArgumentsHash,
    string ToolName, DateTimeOffset CreatedAt, UserInput? Question, string Status = "pending",
    InteractionReceipt? Receipt = null, InteractionSubmission? Response = null, string? PayloadHash = null)
{
    public HumanInteraction Public() => this with { Response = null, PayloadHash = null };
}
