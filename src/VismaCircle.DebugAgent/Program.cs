using Microsoft.Extensions.Hosting;
using System.Text.Json;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddSingleton(sp => new FileOutputStore(sp.GetRequiredService<SqliteDatabase>()));
builder.Services.AddSingleton<ProviderAdapterFactory>();
builder.Services.AddHostedService<DebugWorker>();

var host = builder.Build();
host.Run();

sealed class DebugWorker : PollingEventWorker
{
    private static readonly string[] EventSet = [EventTypes.DebugRequested];
    private readonly FileOutputStore _outputStore;
    private readonly ProviderAdapterFactory _providerFactory;

    public DebugWorker(SqliteDatabase database, FileOutputStore outputStore, ProviderAdapterFactory providerFactory) : base(database)
    {
        _outputStore = outputStore;
        _providerFactory = providerFactory;
    }

    protected override string ServiceName => ServiceNames.Debug;
    protected override IReadOnlyCollection<string> SubscribedEventTypes => EventSet;

    protected override async Task HandleEventAsync(EventEnvelope eventEnvelope, CancellationToken cancellationToken)
    {
        var workflow = Database.GetWorkflow(eventEnvelope.WorkflowId)
            ?? throw new InvalidOperationException($"Workflow {eventEnvelope.WorkflowId} not found.");
        var provider = _providerFactory.Get(workflow.Provider);
        var artifacts = Database.ListArtifacts(workflow.WorkflowId);
        var artifactSummaries = artifacts
            .Select(artifact => new
            {
                artifact.FileName,
                artifact.ArtifactType,
                Content = ReadArtifactPreview(artifact.ArtifactPath)
            })
            .ToArray();

        var failureReason = eventEnvelope.Payload.GetProperty("failureReason").GetString() ?? "unknown";
        var prompt = JsonSerializer.Serialize(new
        {
            workflow.WorkflowId,
            workflow.ModelName,
            workflow.Provider,
            workflow.Status,
            workflow.CurrentStep,
            failureReason,
            artifacts = artifactSummaries
        });

        var response = await provider.GenerateAsync(new ProviderRequest(
            prompt,
            "Je bent een senior QA/debug-agent voor een AI ontwikkelplatform. Analyseer waarom de gegenereerde webpagina of workflow review nodig heeft. Geef een kort Nederlands rapport met: probleem, bewijs uit artifacts, concrete verbeterinstructies voor de CoderAgent, en acceptatiecriteria. Wees praktisch en specifiek.",
            null,
            0.2,
            new Dictionary<string, string>
            {
                ["workflowId"] = workflow.WorkflowId,
                ["modelName"] = workflow.ModelName
            }), cancellationToken).ConfigureAwait(false);

        var report = string.IsNullOrWhiteSpace(response.Content)
            ? GenerateFallbackReport(workflow, failureReason)
            : response.Content;
        var artifact = _outputStore.SaveText(workflow.WorkflowId, "debug-report.md", report, "debug-report", new
        {
            source = eventEnvelope.Payload.TryGetProperty("agentName", out var agentName) ? agentName.GetString() : "tester",
            provider = provider.ProviderName
        });

        Database.InsertAudit(ServiceNames.Debug, "debug_created", workflow.WorkflowId, eventEnvelope.EventId, new { artifact.ArtifactPath });

        var payload = JsonSerializer.SerializeToElement(new
        {
            workflowId = workflow.WorkflowId,
            artifactPath = artifact.ArtifactPath,
            report
        });

        var outEvent = new EventEnvelope(
            Guid.NewGuid().ToString("N"),
            EventTypes.DebugCompleted,
            eventEnvelope.CorrelationId,
            eventEnvelope.EventId,
            workflow.TenantId,
            workflow.MunicipalityId,
            workflow.ModelDefinitionId,
            workflow.WorkflowId,
            ServiceNames.Debug,
            ServiceNames.Orchestrator,
            DateTimeOffset.UtcNow,
            payload);

        Database.InsertEvent(outEvent);
        Database.InsertAudit(ServiceNames.Debug, "event_published", workflow.WorkflowId, outEvent.EventId, new { outEvent.EventType });
    }

    private static string ReadArtifactPreview(string path)
    {
        if (!File.Exists(path))
        {
            return "Artifact file not found.";
        }

        var content = File.ReadAllText(path);
        return content.Length <= 6000 ? content : content[..6000];
    }

    private static string GenerateFallbackReport(WorkflowSnapshot workflow, string failureReason)
    {
        return string.Join(Environment.NewLine, new[]
        {
            $"# Debugrapport voor {workflow.ModelName}",
            string.Empty,
            $"Workflow: {workflow.WorkflowId}",
            $"Failure reason: {failureReason}",
            string.Empty,
            "## Analyse",
            "De workflow heeft review nodig. Controleer de gegenereerde HTML, het test-report en eventuele layoutproblemen.",
            string.Empty,
            "## Verbeterinstructies",
            "- Maak de pagina visueel stabiel zonder overlap of horizontale scroll.",
            "- Voeg ontbrekende UI-onderdelen toe die in het model gevraagd worden.",
            "- Gebruik realistische Nederlandse voorbeelddata.",
            "- Laat de pagina voelen als een bruikbaar intern werksysteem."
        });
    }
}
