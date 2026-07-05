using Microsoft.Extensions.Hosting;
using System.Text.Json;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddSingleton(sp => new FileOutputStore(sp.GetRequiredService<SqliteDatabase>()));
builder.Services.AddSingleton<ProviderAdapterFactory>();
builder.Services.AddHostedService<PlannerWorker>();

var host = builder.Build();
host.Run();

sealed class PlannerWorker : PollingEventWorker
{
    private static readonly string[] EventSet = [EventTypes.PlanRequested];
    private readonly FileOutputStore _outputStore;
    private readonly ProviderAdapterFactory _providerFactory;

    public PlannerWorker(SqliteDatabase database, FileOutputStore outputStore, ProviderAdapterFactory providerFactory) : base(database)
    {
        _outputStore = outputStore;
        _providerFactory = providerFactory;
    }

    protected override string ServiceName => ServiceNames.Planner;
    protected override IReadOnlyCollection<string> SubscribedEventTypes => EventSet;

    protected override async Task HandleEventAsync(EventEnvelope eventEnvelope, CancellationToken cancellationToken)
    {
        var workflow = Database.GetWorkflow(eventEnvelope.WorkflowId)
            ?? throw new InvalidOperationException($"Workflow {eventEnvelope.WorkflowId} not found.");

        var provider = _providerFactory.Get(workflow.Provider);
        var prompt = JsonSerializer.Serialize(new
        {
            workflow.WorkflowId,
            workflow.ModelDefinitionId,
            workflow.TenantId,
            workflow.MunicipalityId,
            workflow.ModelName
        });

        var response = await provider.GenerateAsync(new ProviderRequest(
            prompt,
            "Create a short implementation plan for the generated solution.",
            null,
            0.2,
            new Dictionary<string, string>
            {
                ["workflowId"] = workflow.WorkflowId,
                ["modelName"] = workflow.ModelName
            }), cancellationToken).ConfigureAwait(false);

        var planText = string.IsNullOrWhiteSpace(response.Content)
            ? $"Plan for {workflow.ModelName}: validate model, generate code, run tests, review output."
            : response.Content;

        var artifact = _outputStore.SaveText(workflow.WorkflowId, "plan.md", planText, "plan", new { provider = provider.ProviderName });
        Database.InsertAudit(ServiceNames.Planner, "plan_created", workflow.WorkflowId, eventEnvelope.EventId, new { artifact.ArtifactPath });

        var payload = JsonSerializer.SerializeToElement(new
        {
            workflowId = workflow.WorkflowId,
            planText,
            artifactPath = artifact.ArtifactPath,
            provider = provider.ProviderName
        });

        var outEvent = new EventEnvelope(
            Guid.NewGuid().ToString("N"),
            EventTypes.PlanCompleted,
            eventEnvelope.CorrelationId,
            eventEnvelope.EventId,
            workflow.TenantId,
            workflow.MunicipalityId,
            workflow.ModelDefinitionId,
            workflow.WorkflowId,
            ServiceNames.Planner,
            ServiceNames.Orchestrator,
            DateTimeOffset.UtcNow,
            payload);

        Database.InsertEvent(outEvent);
        Database.InsertAudit(ServiceNames.Planner, "event_published", workflow.WorkflowId, outEvent.EventId, new { outEvent.EventType });
    }
}
