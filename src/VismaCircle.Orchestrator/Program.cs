using Microsoft.Extensions.Hosting;
using System.Text.Json;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddHostedService<OrchestratorWorker>();

var host = builder.Build();
host.Run();

sealed class OrchestratorWorker : PollingEventWorker
{
    private static readonly string[] EventSet =
    [
        EventTypes.DesignSubmitted,
        EventTypes.RegenerationRequested,
        EventTypes.PlanCompleted,
        EventTypes.CodeGenerationCompleted,
        EventTypes.TestExecutionPassed,
        EventTypes.TestExecutionFailed,
        EventTypes.DebugCompleted,
        EventTypes.AgentFailed
    ];

    public OrchestratorWorker(SqliteDatabase database) : base(database) { }

    protected override string ServiceName => ServiceNames.Orchestrator;
    protected override IReadOnlyCollection<string> SubscribedEventTypes => EventSet;

    protected override Task HandleEventAsync(EventEnvelope eventEnvelope, CancellationToken cancellationToken)
    {
        var workflow = Database.GetWorkflow(eventEnvelope.WorkflowId)
            ?? throw new InvalidOperationException($"Workflow {eventEnvelope.WorkflowId} not found.");

        switch (eventEnvelope.EventType)
        {
            case EventTypes.DesignSubmitted:
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Received, "planning", null);
                Publish(eventEnvelope, EventTypes.PlanRequested, ServiceNames.Planner, new
                {
                    workflowId = workflow.WorkflowId,
                    modelDefinitionId = workflow.ModelDefinitionId,
                    modelName = workflow.ModelName,
                    provider = workflow.Provider
                });
                break;
            case EventTypes.RegenerationRequested:
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Regenerating, "coding", eventEnvelope.Payload.GetProperty("feedback").GetString());
                Publish(eventEnvelope, EventTypes.CodeGenerationRequested, ServiceNames.Coder, new
                {
                    workflowId = workflow.WorkflowId,
                    planText = eventEnvelope.Payload.GetProperty("planText").GetString() ?? string.Empty,
                    provider = workflow.Provider,
                    regeneration = true,
                    feedback = eventEnvelope.Payload.GetProperty("feedback").GetString() ?? string.Empty,
                    pageSpecPatch = TryGetPayloadString(eventEnvelope.Payload, "pageSpecPatch")
                });
                break;
            case EventTypes.PlanCompleted:
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Planned, "coding", null);
                Publish(eventEnvelope, EventTypes.CodeGenerationRequested, ServiceNames.Coder, new
                {
                    workflowId = workflow.WorkflowId,
                    planText = eventEnvelope.Payload.GetProperty("planText").GetString() ?? string.Empty,
                    provider = workflow.Provider
                });
                break;
            case EventTypes.CodeGenerationCompleted:
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.CodeGenerated, "testing", null);
                Publish(eventEnvelope, EventTypes.TestExecutionRequested, ServiceNames.Tester, new
                {
                    workflowId = workflow.WorkflowId,
                    artifactPath = eventEnvelope.Payload.GetProperty("artifactPath").GetString() ?? string.Empty,
                    testArtifactPath = eventEnvelope.Payload.GetProperty("testArtifactPath").GetString() ?? string.Empty
                });
                break;
            case EventTypes.TestExecutionPassed:
                var passedReport = eventEnvelope.Payload.GetProperty("report").GetString() ?? string.Empty;
                if (RequiresManualQualityReview(passedReport))
                {
                    SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.NeedsReview, "quality_gate_review", "Quality gate vraagt handmatige review: kwaliteitschecks of visual warnings.");
                    Database.InsertAudit(ServiceNames.Orchestrator, "quality_gate_needs_review", workflow.WorkflowId, eventEnvelope.EventId, new { eventEnvelope.EventType });
                    break;
                }

                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Tested, "completed", null);
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Completed, "done", null);
                Database.InsertAudit(ServiceNames.Orchestrator, "workflow_completed", workflow.WorkflowId, eventEnvelope.EventId, new { eventEnvelope.EventType });
                break;
            case EventTypes.TestExecutionFailed:
                var failureReason = eventEnvelope.Payload.GetProperty("reason").GetString() ?? "unknown";
                var testReportCount = Database.ListArtifacts(workflow.WorkflowId).Count(artifact =>
                    artifact.FileName.Equals("test-report.md", StringComparison.OrdinalIgnoreCase));
                var canAutoRetry = eventEnvelope.Payload.GetProperty("recoverable").GetBoolean() && testReportCount <= 2;
                if (canAutoRetry)
                {
                    var pageSpecLock = ReadLatestPageSpecLock(workflow.WorkflowId);
                    var retryPageSpecPatch = BuildRetryPageSpecPatch(pageSpecLock, failureReason);
                    SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Regenerating, "auto_regenerate", failureReason);
                    Publish(eventEnvelope, EventTypes.CodeGenerationRequested, ServiceNames.Coder, new
                    {
                        workflowId = workflow.WorkflowId,
                        planText = $"""
                            Automatische kwaliteitsretry door TesterAgent.
                            Los deze fouten concreet op:
                            {failureReason}

                            HARD RETRY LOCK:
                            - Paginatype blijft exact: {DisplayLockValue(pageSpecLock.PageType)}
                            - Hoofdobject blijft: {DisplayLockValue(pageSpecLock.PrimaryEntity)}
                            - Domein blijft: {DisplayLockValue(pageSpecLock.Domain)}
                            Maak geen ander paginatype dan de PageSpec vraagt. Verbeter layout, domeininhoud, compleetheid en professionele uitstraling.
                            """,
                        provider = workflow.Provider,
                        regeneration = true,
                        feedback = failureReason,
                        lockedPageType = pageSpecLock.PageType,
                        lockedPrimaryEntity = pageSpecLock.PrimaryEntity,
                        pageSpecPatch = retryPageSpecPatch
                    });
                    break;
                }

                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Failed, "debugging", failureReason);
                Publish(eventEnvelope, EventTypes.DebugRequested, ServiceNames.Debug, new
                {
                    workflowId = workflow.WorkflowId,
                    failureReason,
                    recoverable = eventEnvelope.Payload.GetProperty("recoverable").GetBoolean()
                });
                break;
            case EventTypes.DebugCompleted:
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.NeedsReview, "manual_review", null);
                break;
            case EventTypes.AgentFailed:
                var recoverable = eventEnvelope.Payload.GetProperty("recoverable").GetBoolean();
                var agentName = eventEnvelope.Payload.GetProperty("agentName").GetString() ?? "unknown";
                SetWorkflowState(workflow.WorkflowId, WorkflowStatuses.Failed, $"failed:{agentName}", eventEnvelope.Payload.GetProperty("errorMessage").GetString());
                if (recoverable && (agentName == ServiceNames.Coder || agentName == ServiceNames.Tester))
                {
                    Publish(eventEnvelope, EventTypes.DebugRequested, ServiceNames.Debug, new
                    {
                        workflowId = workflow.WorkflowId,
                        failureReason = eventEnvelope.Payload.GetProperty("errorMessage").GetString() ?? "unknown",
                        agentName
                    });
                }
                break;
        }

        return Task.CompletedTask;
    }

    private void SetWorkflowState(string workflowId, string status, string currentStep, string? lastError)
    {
        Database.UpdateWorkflow(workflowId, command =>
        {
            command.CommandText = """
                UPDATE workflows
                SET status = $status,
                    current_step = $current_step,
                    last_error = $last_error,
                    updated_at = $updated_at
                WHERE workflow_id = $workflow_id
                """;
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$current_step", currentStep);
            command.Parameters.AddWithValue("$last_error", (object?)lastError ?? DBNull.Value);
            command.Parameters.AddWithValue("$updated_at", Database.NowIso());
        });
    }

    private void Publish(EventEnvelope sourceEvent, string eventType, string targetService, object payload)
    {
        var workflow = Database.GetWorkflow(sourceEvent.WorkflowId);
        if (workflow is null)
        {
            return;
        }

        var eventEnvelope = new EventEnvelope(
            Guid.NewGuid().ToString("N"),
            eventType,
            sourceEvent.CorrelationId,
            sourceEvent.EventId,
            workflow.TenantId,
            workflow.MunicipalityId,
            workflow.ModelDefinitionId,
            workflow.WorkflowId,
            ServiceNames.Orchestrator,
            targetService,
            DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(payload));

        Database.InsertEvent(eventEnvelope);
        Database.InsertAudit(ServiceNames.Orchestrator, "event_published", workflow.WorkflowId, eventEnvelope.EventId, new { eventType, targetService });
    }

    private static string TryGetPayloadString(JsonElement payload, string propertyName)
    {
        return payload.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool RequiresManualQualityReview(string report)
    {
        if (report.Contains("- warning:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return report.Contains("- Quality gate: review", StringComparison.OrdinalIgnoreCase);
    }

    private PageSpecLock ReadLatestPageSpecLock(string workflowId)
    {
        var artifact = Database.ListArtifacts(workflowId)
            .LastOrDefault(item => item.FileName.Equals("page-spec.json", StringComparison.OrdinalIgnoreCase)
                && File.Exists(item.ArtifactPath));
        if (artifact is null)
        {
            return new PageSpecLock(string.Empty, string.Empty, string.Empty);
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(artifact.ArtifactPath));
            var root = document.RootElement;
            return new PageSpecLock(
                ReadJsonString(root, "pageType"),
                ReadJsonString(root, "primaryEntity"),
                ReadJsonString(root, "domain"));
        }
        catch
        {
            return new PageSpecLock(string.Empty, string.Empty, string.Empty);
        }
    }

    private static string BuildRetryPageSpecPatch(PageSpecLock pageSpecLock, string failureReason)
    {
        var requirements = new List<string>
        {
            "Los validatiefouten op.",
            "Verhoog layoutkwaliteit en compleetheid.",
            "Behoud het gevraagde paginatype en domein."
        };
        var forbidden = new List<string>();
        var patch = new Dictionary<string, object?>
        {
            ["retry"] = true,
            ["source"] = "TesterAgent",
            ["reason"] = failureReason
        };

        if (!string.IsNullOrWhiteSpace(pageSpecLock.PageType))
        {
            patch["lockedPageType"] = pageSpecLock.PageType;
            patch["pageType"] = pageSpecLock.PageType;
            requirements.Add($"Behoud exact het bestaande paginatype: {pageSpecLock.PageType}.");
            forbidden.Add("Geen ander paginatype maken tijdens automatische retry.");
        }

        if (!string.IsNullOrWhiteSpace(pageSpecLock.PrimaryEntity))
        {
            patch["lockedPrimaryEntity"] = pageSpecLock.PrimaryEntity;
            patch["primaryEntity"] = pageSpecLock.PrimaryEntity;
        }

        if (!string.IsNullOrWhiteSpace(pageSpecLock.Domain))
        {
            patch["lockedDomain"] = pageSpecLock.Domain;
            patch["domain"] = pageSpecLock.Domain;
        }

        patch["requirements"] = requirements.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        patch["forbidden"] = forbidden.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return JsonSerializer.Serialize(patch, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ReadJsonString(JsonElement root, string propertyName)
    {
        if (root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static string DisplayLockValue(string value) => string.IsNullOrWhiteSpace(value) ? "onbekend" : value;

    private sealed record PageSpecLock(string PageType, string PrimaryEntity, string Domain);
}
