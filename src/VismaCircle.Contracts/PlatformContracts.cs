using System.Text.Json;

namespace VismaCircle.Contracts;

public static class ServiceNames
{
    public const string Design = "design-service";
    public const string Orchestrator = "orchestrator";
    public const string Planner = "planner-agent";
    public const string Coder = "coder-agent";
    public const string Tester = "tester-agent";
    public const string Debug = "debug-agent";
}

public static class EventTypes
{
    public const string DesignSubmitted = "DesignSubmitted";
    public const string RegenerationRequested = "RegenerationRequested";
    public const string PlanRequested = "PlanRequested";
    public const string PlanCompleted = "PlanCompleted";
    public const string CodeGenerationRequested = "CodeGenerationRequested";
    public const string CodeGenerationCompleted = "CodeGenerationCompleted";
    public const string TestExecutionRequested = "TestExecutionRequested";
    public const string TestExecutionPassed = "TestExecutionPassed";
    public const string TestExecutionFailed = "TestExecutionFailed";
    public const string DebugRequested = "DebugRequested";
    public const string DebugCompleted = "DebugCompleted";
    public const string AgentFailed = "AgentFailed";
}

public static class WorkflowStatuses
{
    public const string Received = "received";
    public const string Planned = "planned";
    public const string CodeGenerated = "code_generated";
    public const string Tested = "tested";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string NeedsReview = "needs_review";
    public const string Regenerating = "regenerating";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}

public sealed record EventEnvelope
(
    string EventId,
    string EventType,
    string CorrelationId,
    string? CausationId,
    string TenantId,
    string MunicipalityId,
    string ModelDefinitionId,
    string WorkflowId,
    string SourceService,
    string TargetService,
    DateTimeOffset CreatedAtUtc,
    JsonElement Payload
);

public sealed record DesignSubmissionRequest(
    string TenantId,
    string MunicipalityId,
    string ModelName,
    string ModelJson,
    string ConfigJson,
    string Provider);

public sealed record DesignAssistRequest(
    string Prompt,
    string TenantId,
    string MunicipalityId,
    string PageType,
    string Domain,
    string PrimaryEntity,
    string CurrentModelJson,
    string CurrentConfigJson,
    string Provider);

public sealed record DesignAssistResponse(
    string ReplyMarkdown,
    string ModelName,
    string ModelJson,
    string ConfigJson,
    IReadOnlyList<string> OpenQuestions,
    string Provider,
    bool FallbackUsed,
    IReadOnlyList<DesignAssistProposal>? Proposals = null);

public sealed record DesignAssistProposal(
    string Title,
    string Summary,
    string ModelName,
    string ModelJson,
    string ConfigJson);

public sealed record WorkflowSnapshot(
    string WorkflowId,
    string CorrelationId,
    string TenantId,
    string MunicipalityId,
    string ModelDefinitionId,
    string ModelName,
    string Provider,
    string Status,
    string CurrentStep,
    string? LastError,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record ArtifactSnapshot(
    string ArtifactId,
    string WorkflowId,
    string FileName,
    string ArtifactType,
    string ArtifactPath,
    DateTimeOffset CreatedAtUtc,
    string MetadataJson);

public sealed record AuditLogSnapshot(
    long AuditId,
    DateTimeOffset OccurredAtUtc,
    string ServiceName,
    string Action,
    string? WorkflowId,
    string? EventId,
    string DetailsJson);

public sealed record ModelDefinitionSnapshot(
    string ModelDefinitionId,
    string WorkflowId,
    string ModelName,
    string ModelJson,
    string ConfigJson,
    DateTimeOffset CreatedAtUtc);

public sealed record ProviderRequest(
    string Prompt,
    string SystemPrompt,
    string? Model = null,
    double Temperature = 0.2,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ProviderResponse(
    string Content,
    string? RawResponse = null,
    string FinishReason = "stop",
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record PlanCompletedPayload(string WorkflowId, string PlanText, string ArtifactPath, string Provider);
public sealed record CodeGenerationCompletedPayload(string WorkflowId, string ArtifactPath, string TestArtifactPath, string Provider);
public sealed record TestExecutionFailedPayload(string WorkflowId, string Reason, bool Recoverable);
public sealed record TestExecutionPassedPayload(string WorkflowId, string Report);
public sealed record DebugCompletedPayload(string WorkflowId, string ArtifactPath, string Report);
public sealed record AgentFailedPayload(string WorkflowId, string AgentName, string ErrorCode, string ErrorMessage, bool Recoverable);
