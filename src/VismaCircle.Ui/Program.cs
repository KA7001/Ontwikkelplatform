using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:8080");
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddSingleton(sp => new FileOutputStore(sp.GetRequiredService<SqliteDatabase>()));
builder.Services.AddSingleton<LocalGitStore>();
builder.Services.AddSingleton(_ => new HttpClient());

var app = builder.Build();

app.MapGet("/api/workflows", (SqliteDatabase db) => Results.Ok(db.ListWorkflows().Select(workflow => BuildWorkflowListItem(workflow, db.ListArtifacts(workflow.WorkflowId)))));
app.MapGet("/api/workflow/{workflowId}", (string workflowId, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    return workflow is null
        ? Results.NotFound()
        : Results.Ok(new { workflow, artifacts = db.ListArtifacts(workflowId) });
});
app.MapGet("/api/workflow/{workflowId}/timeline", (string workflowId, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var artifacts = db.ListArtifacts(workflowId);
    return Results.Ok(new
    {
        workflow,
        artifactCount = artifacts.Count,
        timelineHtml = BuildTimelineHtml(db.ListAuditLog(workflowId), artifacts),
        shareCheckHtml = BuildShareCheckHtml(workflow, artifacts)
    });
});
app.MapPost("/api/design-assist", async (DesignAssistRequest request, HttpClient httpClient) =>
{
    using var response = await httpClient.PostAsJsonAsync($"{AppPaths.DesignServiceBaseUrl}/assist", request);
    response.EnsureSuccessStatusCode();
    var assist = await response.Content.ReadFromJsonAsync<DesignAssistResponse>();
    return assist is null ? Results.Problem("DesignAgent gaf geen antwoord.") : Results.Ok(assist);
});
app.MapPost("/api/provider-health", async (ProviderHealthRequest request, HttpClient httpClient) =>
{
    var started = DateTimeOffset.UtcNow;
    try
    {
        if (!request.Provider.StartsWith("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(new ProviderHealthResponse(false, request.Provider, request.Model, 0, "Alleen Ollama health-check is lokaal ondersteund."));
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? "llama3.2" : request.Model.Trim();
        using var response = await httpClient.PostAsJsonAsync("http://127.0.0.1:11434/api/chat", new
        {
            model,
            stream = false,
            messages = new[] { new { role = "user", content = "Antwoord alleen met JSON: {\"ok\":true}" } },
            options = new { temperature = 0 }
        });
        var raw = await response.Content.ReadAsStringAsync();
        var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
        return Results.Ok(new ProviderHealthResponse(response.IsSuccessStatusCode && raw.Contains("ok", StringComparison.OrdinalIgnoreCase), "ollama", model, elapsed, response.IsSuccessStatusCode ? "Model reageert." : raw));
    }
    catch (Exception exception)
    {
        var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
        return Results.Ok(new ProviderHealthResponse(false, request.Provider, request.Model, elapsed, exception.Message));
    }
});
app.MapPost("/api/provider-benchmark", async (ProviderBenchmarkRequest request, HttpClient httpClient) =>
{
    var models = request.Models
        .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .DefaultIfEmpty(string.IsNullOrWhiteSpace(request.Model) ? "llama3.2" : request.Model)
        .Take(5)
        .ToArray();
    var results = new List<ProviderHealthResponse>();
    foreach (var model in models)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            using var response = await httpClient.PostAsJsonAsync("http://127.0.0.1:11434/api/chat", new
            {
                model,
                stream = false,
                messages = new[] { new { role = "user", content = "Maak JSON voor een loginpagina. Antwoord alleen JSON met pageType en title." } },
                options = new { temperature = 0 }
            });
            var raw = await response.Content.ReadAsStringAsync();
            var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
            var ok = response.IsSuccessStatusCode && raw.Contains("pageType", StringComparison.OrdinalIgnoreCase);
            results.Add(new ProviderHealthResponse(ok, "ollama", model, elapsed, ok ? "JSON opdracht gelukt." : raw));
        }
        catch (Exception exception)
        {
            var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
            results.Add(new ProviderHealthResponse(false, "ollama", model, elapsed, exception.Message));
        }
    }

    var benchmarkDirectory = Path.Combine(AppPaths.OutputDirectory, "benchmarks");
    Directory.CreateDirectory(benchmarkDirectory);
    var benchmarkPath = Path.Combine(benchmarkDirectory, $"provider-benchmark-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json");
    File.WriteAllText(benchmarkPath, JsonSerializer.Serialize(new
    {
        createdAtUtc = DateTimeOffset.UtcNow,
        request.Provider,
        request.Models,
        results
    }, new JsonSerializerOptions { WriteIndented = true }));

    return Results.Ok(results);
});
app.MapGet("/", (SqliteDatabase db) => Results.Content(BuildHomePage(db), "text/html", Encoding.UTF8));
app.MapGet("/demo", () => Results.Content(BuildDemoPage(), "text/html", Encoding.UTF8));
app.MapGet("/architecture", () => Results.Content(BuildArchitecturePage(), "text/html", Encoding.UTF8));
app.MapGet("/workflow/{workflowId}", (string workflowId, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    return workflow is null
        ? Results.NotFound()
        : Results.Content(BuildWorkflowReviewPage(workflow, db.ListArtifacts(workflowId), db.ListAuditLog(workflowId)), "text/html", Encoding.UTF8);
});
app.MapGet("/workflow/{workflowId}/export.zip", (string workflowId, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
    {
        var artifacts = db.ListArtifacts(workflowId);
        var usedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in artifacts.Where(artifact => File.Exists(artifact.ArtifactPath)))
        {
            var entryName = EnsureUniqueZipEntry(GetExportEntryName(artifact), usedEntries);
            archive.CreateEntryFromFile(artifact.ArtifactPath, entryName);
        }

        var timeline = BuildTimelineMarkdown(workflow, db.ListAuditLog(workflowId), artifacts);
        var timelineEntry = archive.CreateEntry("workflow-timeline.md");
        using var writer = new StreamWriter(timelineEntry.Open(), Encoding.UTF8);
        writer.Write(timeline);

        var finalReport = BuildFinalReportMarkdown(workflow, db.ListAuditLog(workflowId), artifacts);
        var reportEntry = archive.CreateEntry(EnsureUniqueZipEntry("docs/eindrapport.md", usedEntries));
        using var reportWriter = new StreamWriter(reportEntry.Open(), Encoding.UTF8);
        reportWriter.Write(finalReport);
    }

    memory.Position = 0;
    return Results.File(memory.ToArray(), "application/zip", $"{workflow.ModelName}-{ShortId(workflow.WorkflowId)}.zip");
});
app.MapGet("/workflow/{workflowId}/report.md", (string workflowId, SqliteDatabase db, FileOutputStore outputStore) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var artifacts = db.ListArtifacts(workflowId);
    var report = BuildFinalReportMarkdown(workflow, db.ListAuditLog(workflowId), artifacts);
    outputStore.SaveText(workflowId, "eindrapport.md", report, "report", new { generatedAtUtc = DateTimeOffset.UtcNow });
    return Results.Text(report, "text/markdown", Encoding.UTF8);
});
app.MapGet("/artifact/{artifactId}/raw", (string artifactId, SqliteDatabase db) =>
{
    var artifact = db.GetArtifact(artifactId);
    if (artifact is null || !File.Exists(artifact.ArtifactPath))
    {
        return Results.NotFound();
    }

    var extension = Path.GetExtension(artifact.FileName).ToLowerInvariant();
    var contentType = extension switch
    {
        ".html" => "text/html; charset=utf-8",
        ".md" => "text/markdown; charset=utf-8",
        ".cs" => "text/plain; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        _ => "text/plain; charset=utf-8"
    };

    return Results.File(artifact.ArtifactPath, contentType);
});
app.MapPost("/workflow/{workflowId}/approve", (string workflowId, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    SetReviewState(db, workflowId, WorkflowStatuses.Approved, "approved", null);
    db.InsertAudit(ServiceNames.Design, "workflow_approved", workflowId, null, new { workflowId });
    return Results.Redirect($"/workflow/{workflowId}");
});
app.MapPost("/workflow/{workflowId}/reject", async (string workflowId, HttpContext context, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var form = await context.Request.ReadFormAsync();
    var feedback = form["feedback"].ToString().Trim();
    var eventEnvelope = RequestRegeneration(db, workflow, feedback, "Afgekeurd zonder feedback. Maak de pagina opnieuw en verbeter de kwaliteit zichtbaar.");
    db.InsertAudit(ServiceNames.Design, "workflow_rejected", workflowId, eventEnvelope.EventId, new { workflowId, feedback, regenerate = true });
    return Results.Redirect($"/workflow/{workflowId}");
});
app.MapPost("/workflow/{workflowId}/regenerate", async (string workflowId, HttpContext context, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var form = await context.Request.ReadFormAsync();
    var feedback = form["feedback"].ToString().Trim();
    var baseArtifactId = form["base_artifact_id"].ToString().Trim();
    RequestRegeneration(db, workflow, feedback, "Maak de pagina opnieuw op basis van de bestaande model- en configuratiegegevens.", baseArtifactId);
    return Results.Redirect($"/workflow/{workflowId}");
});
app.MapPost("/workflow/{workflowId}/best-version", async (string workflowId, HttpContext context, SqliteDatabase db, FileOutputStore outputStore) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var form = await context.Request.ReadFormAsync();
    var artifactId = form["artifact_id"].ToString();
    var artifact = db.GetArtifact(artifactId);
    if (artifact is null || artifact.WorkflowId != workflowId || !File.Exists(artifact.ArtifactPath))
    {
        return Results.NotFound();
    }

    var content = File.ReadAllText(artifact.ArtifactPath);
    outputStore.SaveText(workflowId, "best-version.html", content, "best-version", new { sourceArtifactId = artifactId, artifact.FileName });
    outputStore.SaveText(workflowId, "index.html", content, "web-page", new { sourceArtifactId = artifactId, selectedBest = true });
    outputStore.SaveText(workflowId, "project/src/index.html", content, "project-file", new { sourceArtifactId = artifactId, selectedBest = true });
    db.InsertAudit(ServiceNames.Design, "best_version_selected", workflowId, null, new { artifactId, artifact.FileName });
    return Results.Redirect($"/workflow/{workflowId}");
});
app.MapPost("/workflow/{workflowId}/publish-github", (string workflowId, SqliteDatabase db, FileOutputStore outputStore, LocalGitStore localGitStore) =>
{
    var workflow = db.GetWorkflow(workflowId);
    if (workflow is null)
    {
        return Results.NotFound();
    }

    var artifacts = db.ListArtifacts(workflowId);
    var pageSpecArtifact = artifacts.LastOrDefault(artifact =>
        artifact.FileName.Equals("page-spec.json", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(artifact.ArtifactPath));
    var pageSpec = ReadPageSpecFacts(pageSpecArtifact);
    var version = Math.Max(1, artifacts.Count(artifact => artifact.ArtifactType == "web-page-version"));
    var scmResult = localGitStore.PublishWorkflowVersion(
        workflow.WorkflowId,
        version,
        pageSpec.PageType,
        new
        {
            workflow.WorkflowId,
            workflow.ModelName,
            pageSpec.PageType,
            pageSpec.Domain,
            pageSpec.PrimaryEntity,
            version,
            publishedBy = "ui",
            publishedAtUtc = DateTimeOffset.UtcNow
        });

    SaveScmExportArtifact(outputStore, db, workflow, version, scmResult, "ui");
    db.InsertAudit(ServiceNames.Design, "github_publish_requested", workflowId, null, new { version, scmResult.Pushed, scmResult.Category, scmResult.GitHubPath, scmResult.PreviewPath, scmResult.Message });
    return Results.Redirect($"/workflow/{workflowId}");
});
app.MapPost("/workflow/{workflowId}/delete", (string workflowId, SqliteDatabase db) =>
{
    var outputPath = Path.Combine(AppPaths.OutputDirectory, workflowId);
    if (Directory.Exists(outputPath))
    {
        Directory.Delete(outputPath, recursive: true);
    }

    db.DeleteWorkflowData(workflowId);
    return Results.Redirect("/");
});
app.MapPost("/workflows/cleanup", (SqliteDatabase db) =>
{
    if (Directory.Exists(AppPaths.OutputDirectory))
    {
        Directory.Delete(AppPaths.OutputDirectory, recursive: true);
    }

    Directory.CreateDirectory(AppPaths.OutputDirectory);
    db.DeleteAllWorkflowData();
    return Results.Redirect("/");
});
app.MapPost("/submit", async (HttpContext context, HttpClient httpClient) =>
{
    var form = await context.Request.ReadFormAsync();
    var request = new DesignSubmissionRequest(
        form["tenant_id"].ToString(),
        form["municipality_id"].ToString(),
        form["model_name"].ToString(),
        form["model_json"].ToString(),
        form["config_json"].ToString(),
        BuildProviderKey(form["provider"].ToString(), form["provider_model"].ToString()));

    using var response = await httpClient.PostAsJsonAsync($"{AppPaths.DesignServiceBaseUrl}/submit", request);
    response.EnsureSuccessStatusCode();
    return Results.Redirect("/");
});

app.Run();

static void SaveScmExportArtifact(FileOutputStore outputStore, SqliteDatabase db, WorkflowSnapshot workflow, int version, ScmExportResult scmResult, string source)
{
    var scmRelativePath = Path.GetRelativePath(AppPaths.DataDirectory, scmResult.RepositoryPath);
    scmRelativePath = Path.Combine("data", scmRelativePath);
    var scmExportJson = JsonSerializer.Serialize(new
    {
        workflow.WorkflowId,
        version,
        repository = scmRelativePath,
        scmResult.GitAvailable,
        scmResult.Committed,
        scmResult.CommitHash,
        scmResult.RemoteConfigured,
        scmResult.Pushed,
        scmResult.RemoteUrl,
        scmResult.Branch,
        scmResult.Category,
        scmResult.GitHubPath,
        scmResult.PreviewPath,
        scmResult.Message,
        source,
        updatedAtUtc = DateTimeOffset.UtcNow
    }, new JsonSerializerOptions { WriteIndented = true });
    outputStore.SaveText(workflow.WorkflowId, "scm-export.json", scmExportJson, "scm-export", new { version, scmResult.GitAvailable, scmResult.Committed, scmResult.CommitHash, scmResult.RemoteConfigured, scmResult.Pushed, scmResult.Branch, scmResult.Category, scmResult.GitHubPath, scmResult.PreviewPath, source });
}

static EventEnvelope RequestRegeneration(SqliteDatabase db, WorkflowSnapshot workflow, string feedback, string fallbackInstruction, string? baseArtifactId = null)
{
    var workflowId = workflow.WorkflowId;
    var artifacts = db.ListArtifacts(workflowId);
    var latestPlan = artifacts.LastOrDefault(artifact =>
        artifact.FileName.Equals("plan.md", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(artifact.ArtifactPath));
    var latestPageSpec = artifacts.LastOrDefault(artifact =>
        artifact.FileName.Equals("page-spec.json", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(artifact.ArtifactPath));
    var currentSpec = ReadPageSpecFacts(latestPageSpec);
    var effectiveFeedback = string.IsNullOrWhiteSpace(feedback)
        ? fallbackInstruction
        : feedback;
    var pageSpecPatch = BuildPageSpecPatch(effectiveFeedback, currentSpec);
    var lockBlock = string.IsNullOrWhiteSpace(currentSpec.PageType)
        ? "Geen bestaande PageSpec gevonden; leid paginatype af uit Model JSON en feedback."
        : $"""
            HARD REGENERATE LOCK:
            - Paginatype blijft exact: {currentSpec.PageType}
            - Hoofdobject blijft: {currentSpec.PrimaryEntity}
            - Domein blijft: {currentSpec.Domain}
            - Feedback mag tekst, velden, kleur, spacing en ontbrekende onderdelen verbeteren.
            - Feedback mag niet naar een ander paginatype sturen.
            """;

    var oldPlanText = latestPlan is null
        ? string.Empty
        : File.ReadAllText(latestPlan.ArtifactPath);
    var baseArtifact = string.IsNullOrWhiteSpace(baseArtifactId)
        ? null
        : db.GetArtifact(baseArtifactId);
    var baseReference = BuildBaseVersionReference(workflowId, baseArtifact);
    var planText = $"""
        Nieuwe regenerate-opdracht:
        {effectiveFeedback}

        {lockBlock}

        Deze feedback is leidend binnen bovenstaande lock. Als feedback conflicteert met de locked PageSpec, behoud dan de locked PageSpec.
        Maak een nieuwe HTML-output die zichtbaar anders is waar de feedback daarom vraagt.

        Gestructureerde PageSpec-aanpassingen:
        {pageSpecPatch}

        Basisversie voor regenerate:
        {baseReference}

        Oud plan alleen als achtergrondcontext:
        {oldPlanText}
        """;

    db.UpdateWorkflow(workflowId, command =>
    {
        command.CommandText = """
            UPDATE workflows
            SET status = $status,
                current_step = $current_step,
                last_error = $last_error,
                updated_at = $updated_at
            WHERE workflow_id = $workflow_id
            """;
        command.Parameters.AddWithValue("$status", WorkflowStatuses.Regenerating);
        command.Parameters.AddWithValue("$current_step", "regenerate_requested");
        command.Parameters.AddWithValue("$last_error", effectiveFeedback);
        command.Parameters.AddWithValue("$updated_at", db.NowIso());
    });

    var payload = JsonSerializer.SerializeToElement(new
    {
        workflowId,
        planText,
        provider = workflow.Provider,
        regeneration = true,
        feedback = effectiveFeedback,
        baseArtifactId = baseArtifact?.ArtifactId,
        baseArtifactFileName = baseArtifact?.FileName,
        lockedPageType = currentSpec.PageType,
        lockedPrimaryEntity = currentSpec.PrimaryEntity,
        pageSpecPatch
    });
    var eventEnvelope = new EventEnvelope(
        Guid.NewGuid().ToString("N"),
        EventTypes.RegenerationRequested,
        workflow.CorrelationId,
        null,
        workflow.TenantId,
        workflow.MunicipalityId,
        workflow.ModelDefinitionId,
        workflow.WorkflowId,
        ServiceNames.Design,
        ServiceNames.Orchestrator,
        DateTimeOffset.UtcNow,
        payload);

    db.InsertEvent(eventEnvelope);
    db.InsertAudit(ServiceNames.Design, "workflow_regenerate_requested", workflowId, eventEnvelope.EventId, new { workflowId, feedback = effectiveFeedback, baseArtifactId = baseArtifact?.ArtifactId, baseArtifactFileName = baseArtifact?.FileName, lockedPageType = currentSpec.PageType, lockedPrimaryEntity = currentSpec.PrimaryEntity });
    return eventEnvelope;
}

static string BuildBaseVersionReference(string workflowId, ArtifactSnapshot? baseArtifact)
{
    if (baseArtifact is null || baseArtifact.WorkflowId != workflowId || !File.Exists(baseArtifact.ArtifactPath))
    {
        return "Geen expliciete basisversie gekozen. Gebruik de laatste PageSpec en bestaande workflowcontext.";
    }

    var content = File.ReadAllText(baseArtifact.ArtifactPath);
    var compactContent = content.Length > 12000
        ? content[..12000] + "\n<!-- inhoud ingekort voor regenerate-context -->"
        : content;
    return $"""
        Gebruik deze bestaande versie als visuele en structurele basis.
        Basis artifact: {baseArtifact.FileName}
        Behoud layout, paginatype, hoofdstructuur, navigatie en componentverhoudingen zo veel mogelijk.
        Pas alleen de nieuwste feedback toe.

        HTML basisversie:
        {compactContent}
        """;
}

static string BuildPageSpecPatch(string feedback, PageSpecFacts currentSpec)
{
    var lower = feedback.ToLowerInvariant();
    var requirements = new List<string>();
    var forbidden = new List<string>();
    var patch = new Dictionary<string, object?>();
    var lockedPageType = currentSpec.PageType.Trim();
    var hasLockedPageType = !string.IsNullOrWhiteSpace(lockedPageType);

    if (hasLockedPageType)
    {
        patch["lockedPageType"] = lockedPageType;
        patch["pageType"] = lockedPageType;
        requirements.Add($"Behoud exact het bestaande paginatype: {lockedPageType}.");
        forbidden.Add("Geen ander paginatype maken tijdens regenerate.");
        AddForbiddenPageTypeRules(lockedPageType, forbidden);
    }

    if (!string.IsNullOrWhiteSpace(currentSpec.PrimaryEntity))
    {
        patch["lockedPrimaryEntity"] = currentSpec.PrimaryEntity;
        patch["primaryEntity"] = currentSpec.PrimaryEntity;
        requirements.Add($"Behoud het hoofdobject: {currentSpec.PrimaryEntity}.");
    }

    if (!string.IsNullOrWhiteSpace(currentSpec.Domain))
    {
        patch["lockedDomain"] = currentSpec.Domain;
        patch["domain"] = currentSpec.Domain;
    }

    if (lower.Contains("login") || lower.Contains("inlog"))
    {
        if (lower.Contains("geen login") || lower.Contains("geen inlog") || lower.Contains("niet login") || lower.Contains("niet inlog"))
        {
            forbidden.Add("Geen loginpagina of wachtwoordformulier maken.");
            if (!hasLockedPageType)
            {
                patch["pageType"] = lower.Contains("dashboard") ? "dashboard" : "overview";
            }
        }
        else
        {
            if (!hasLockedPageType)
            {
                patch["pageType"] = "login";
            }
            if (!hasLockedPageType || lockedPageType.Equals("login", StringComparison.OrdinalIgnoreCase))
            {
                requirements.Add("Maak een echte loginpagina met e-mail, wachtwoord, primaire knop en alternatief account.");
            }
            else
            {
                forbidden.Add("Geen loginpagina maken; behoud het locked paginatype.");
            }
        }
    }

    if (lower.Contains("dashboard") || lower.Contains("kpi"))
    {
        if (!hasLockedPageType)
        {
            patch["pageType"] = "dashboard";
        }
        if (!hasLockedPageType || lockedPageType.Equals("dashboard", StringComparison.OrdinalIgnoreCase))
        {
            requirements.Add("Maak een operationeel dashboard met KPI-kaarten, filters, tabel, detailpaneel en actieknoppen.");
        }
        else
        {
            forbidden.Add("Geen dashboard maken; behoud het locked paginatype.");
        }
    }

    if (lower.Contains("formulier"))
    {
        if (!hasLockedPageType)
        {
            patch["pageType"] = "form";
        }
        if (!hasLockedPageType || lockedPageType.Equals("form", StringComparison.OrdinalIgnoreCase))
        {
            requirements.Add("Maak een formulier met invoervelden, validatie-indicatie en verzendactie.");
        }
    }

    if (lower.Contains("detail"))
    {
        if (!hasLockedPageType)
        {
            patch["pageType"] = "detail";
        }
        if (!hasLockedPageType || lockedPageType.Equals("detail", StringComparison.OrdinalIgnoreCase))
        {
            requirements.Add("Maak een detailpagina met status, verantwoordelijken, documenten, tijdlijn en acties.");
        }
    }

    if (lower.Contains("rapportage"))
    {
        if (!hasLockedPageType)
        {
            patch["pageType"] = "dashboard";
            patch["primaryEntity"] = "Rapportage";
        }
        if (!hasLockedPageType || lockedPageType.Equals("dashboard", StringComparison.OrdinalIgnoreCase))
        {
            requirements.Add("Maak een rapportagepagina met management-KPI's, filters, statusoverzicht en inzichten.");
        }
    }

    if (lower.Contains("vergunninghouder"))
    {
        if (!hasLockedPageType)
        {
            patch["domain"] = "vergunningverlening";
            patch["primaryEntity"] = "Vergunninghouder";
        }
        requirements.Add("Gebruik vergunninghouders, vergunningstypen, risico's, controles en deadlines als domeindata.");
    }
    else if (lower.Contains("vergunning"))
    {
        if (!hasLockedPageType)
        {
            patch["domain"] = "vergunningverlening";
            patch["primaryEntity"] = "Vergunningaanvraag";
        }
        requirements.Add("Gebruik vergunningaanvragen, behandelaren, termijnen, statussen en urgentie als domeindata.");
    }

    if (lower.Contains("minder rood") || lower.Contains("geen rood") || lower.Contains("rustig") || lower.Contains("neutraal"))
    {
        patch["primaryColor"] = "#123b66";
        patch["style"] = "rustig, professioneel, neutraal";
        forbidden.Add("Geen dominante rode vlakken gebruiken.");
    }
    else if (lower.Contains("rood") || lower.Contains("red"))
    {
        patch["primaryColor"] = "#b4232a";
    }
    else if (lower.Contains("groen") || lower.Contains("green"))
    {
        patch["primaryColor"] = "#146c43";
    }

    if (lower.Contains("compact"))
    {
        patch["density"] = "compact";
        requirements.Add("Maak de layout compacter zonder horizontale scroll of overlap.");
    }

    if (lower.Contains("basis") || lower.Contains("behoud layout") || lower.Contains("behoud structuur"))
    {
        patch["preserveExistingLayout"] = true;
        requirements.Add("Gebruik de gekozen basisversie als layoutbasis en behoud de hoofdstructuur.");
        requirements.Add("Pas alleen de nieuwste feedback toe en voorkom onnodige herontwerpen.");
    }

    if (lower.Contains("verkeerd paginatype"))
    {
        requirements.Add("Behoud exact het gevraagde paginatype uit de nieuwste feedback en PageSpec.");
    }

    if (lower.Contains("layout slecht") || lower.Contains("onprofessioneel"))
    {
        requirements.Add("Verbeter spacing, uitlijning, visuele hierarchie en professionele uitstraling.");
    }

    if (lower.Contains("mist tabel") || lower.Contains("gevulde tabel"))
    {
        requirements.Add("Voeg een gevulde tabel of lijst toe met realistische domeindata en rijacties.");
    }

    if (lower.Contains("mist styling") || lower.Contains("standaard browser"))
    {
        requirements.Add("Gebruik volledige CSS styling met navigatie, kaarten, badges, knoppen en responsieve layout.");
    }

    if (lower.Contains("te veel witruimte") || lower.Contains("lege panelen"))
    {
        requirements.Add("Vermijd lege panelen en overmatige witruimte; vul de interface met relevante domeininhoud.");
    }

    if (lower.Contains("domein klopt niet"))
    {
        requirements.Add("Gebruik expliciet de entiteiten, rollen, kolommen en termen uit Model JSON en PageSpec.");
    }

    if (lower.Contains("geen foutmelding") || lower.Contains("zonder foutmelding"))
    {
        patch["showDefaultError"] = false;
        forbidden.Add("Geen foutmelding of error-state standaard tonen.");
    }

    if (lower.Contains("filter"))
    {
        requirements.Add("Voeg duidelijke filters toe die bij het domein passen.");
    }

    if (lower.Contains("detailpaneel"))
    {
        requirements.Add("Voeg een detailpaneel toe voor het geselecteerde item.");
    }

    patch["requirements"] = requirements.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    patch["forbidden"] = forbidden.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    patch["feedback"] = feedback;

    return JsonSerializer.Serialize(patch, new JsonSerializerOptions { WriteIndented = true });
}

static void AddForbiddenPageTypeRules(string lockedPageType, List<string> forbidden)
{
    switch (lockedPageType.ToLowerInvariant())
    {
        case "login":
            forbidden.Add("Geen dashboard, tabeloverzicht of aanvraagformulier als hoofdscherm maken.");
            break;
        case "form":
            forbidden.Add("Geen dashboard, loginpagina of datatabel als hoofdscherm maken.");
            break;
        case "overview":
            forbidden.Add("Geen loginpagina, los formulier of detailpagina als hoofdscherm maken.");
            break;
        case "detail":
            forbidden.Add("Geen loginpagina, dashboard of overzichtstabel als hoofdscherm maken.");
            break;
        default:
            forbidden.Add("Geen loginpagina, los formulier of detailpagina als hoofdscherm maken.");
            break;
    }
}

static string BuildProviderKey(string provider, string providerModel)
{
    var cleanProvider = string.IsNullOrWhiteSpace(provider) ? "ollama" : provider.Trim();
    var cleanModel = providerModel.Trim();
    if (string.IsNullOrWhiteSpace(cleanModel) || cleanProvider.Contains(':', StringComparison.Ordinal))
    {
        return cleanProvider;
    }

    return $"{cleanProvider}:{cleanModel}";
}

static string SanitizeZipEntryName(string value)
{
    var invalid = Path.GetInvalidFileNameChars();
    var cleaned = new string(value.Select(character => invalid.Contains(character) ? '-' : character).ToArray());
    return cleaned.Replace('\\', '-').Replace('/', '-');
}

static string GetExportEntryName(ArtifactSnapshot artifact)
{
    var fileName = artifact.FileName.Replace('\\', '/');
    if (fileName.StartsWith("project/", StringComparison.OrdinalIgnoreCase))
    {
        return fileName["project/".Length..];
    }

    return artifact.FileName switch
    {
        "page-spec.json" => "docs/page-spec.json",
        "page-blueprint.json" => "docs/page-blueprint.json",
        "page-contract-check.json" => "docs/page-contract-check.json",
        "test-report.md" => "docs/test-report.md",
        "visual-check.json" => "docs/visual-check.json",
        "design-review.md" => "docs/design-review.md",
        "plan.md" => "docs/plan.md",
        "debug-report.md" => "docs/debug-report.md",
        "coder-page-spec-prompt.json" => "docs/prompts/coder-page-spec-prompt.json",
        "GeneratedPageSmokeTests.cs" => "tests/GeneratedPageSmokeTests.cs",
        "index.html" => "src/index.html",
        _ when artifact.ArtifactType.Contains("prompt", StringComparison.OrdinalIgnoreCase) => $"docs/prompts/{SanitizeZipEntryName(fileName)}",
        _ when artifact.ArtifactType.Contains("version", StringComparison.OrdinalIgnoreCase) => fileName,
        _ => $"docs/artifacts/{artifact.CreatedAtUtc:yyyyMMdd-HHmmss}-{SanitizeZipEntryName(fileName)}"
    };
}

static string EnsureUniqueZipEntry(string entryName, HashSet<string> usedEntries)
{
    var normalized = entryName.Replace('\\', '/');
    if (usedEntries.Add(normalized))
    {
        return normalized;
    }

    var directory = Path.GetDirectoryName(normalized)?.Replace('\\', '/');
    var name = Path.GetFileNameWithoutExtension(normalized);
    var extension = Path.GetExtension(normalized);
    for (var index = 2; ; index++)
    {
        var candidateName = $"{name}-{index}{extension}";
        var candidate = string.IsNullOrWhiteSpace(directory) ? candidateName : $"{directory}/{candidateName}";
        if (usedEntries.Add(candidate))
        {
            return candidate;
        }
    }
}

static string BuildTimelineMarkdown(WorkflowSnapshot workflow, IReadOnlyList<AuditLogSnapshot> audits, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var builder = new StringBuilder();
    builder.AppendLine($"# Workflow timeline - {workflow.ModelName}");
    builder.AppendLine();
    builder.AppendLine($"- Workflow: {workflow.WorkflowId}");
    builder.AppendLine($"- Status: {workflow.Status}");
    builder.AppendLine($"- Stap: {workflow.CurrentStep}");
    builder.AppendLine($"- Provider: {workflow.Provider}");
    builder.AppendLine();
    builder.AppendLine("## Timeline");
    foreach (var audit in audits)
    {
        builder.AppendLine($"- {audit.OccurredAtUtc:yyyy-MM-dd HH:mm:ss} UTC | {audit.ServiceName} | {audit.Action}");
    }

    builder.AppendLine();
    builder.AppendLine("## Artifacts");
    foreach (var artifact in artifacts)
    {
        builder.AppendLine($"- {artifact.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC | {artifact.FileName} | {artifact.ArtifactType}");
    }

    return builder.ToString();
}

static string BuildShareCheckHtml(WorkflowSnapshot workflow, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var checks = new[]
    {
        new { Label = "Lokale machinepaden", Needles = new[] { "C:\\Users\\", "C:/Users/", "\\Documents\\", "/Documents/" } },
        new { Label = "Agent/Codex werkbestanden", Needles = new[] { ".agents", ".codex" } },
        new { Label = "API keys of secrets", Needles = new[] { "OPENAI_API_KEY", "AZURE_OPENAI_API_KEY", "api_key", "secret" } },
        new { Label = "Lokale database/output-paden", Needles = new[] { "visma_circle.db", "data\\output", "AppData" } }
    };
    var searchableArtifacts = artifacts
        .Where(artifact => File.Exists(artifact.ArtifactPath))
        .Select(artifact => new { artifact.FileName, Content = File.ReadAllText(artifact.ArtifactPath) })
        .ToArray();

    var html = new StringBuilder();
    html.AppendLine("          <h3>Deelcheck</h3>");
    html.AppendLine("          <p class=\"muted\">Controleert de gegenereerde artifacts op lokale paden of gevoelige markers voordat je iets deelt.</p>");
    html.AppendLine("          <div class=\"check-list\">");
    foreach (var check in checks)
    {
        var hits = searchableArtifacts
            .Where(artifact => check.Needles.Any(needle => artifact.Content.Contains(needle, StringComparison.OrdinalIgnoreCase)))
            .Select(artifact => artifact.FileName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var ok = hits.Length == 0;
        html.AppendLine($"            <div class=\"check-row {(ok ? "ok" : "warn")}\"><span>{Html(check.Label)}</span><strong>{(ok ? "OK" : Html(string.Join(", ", hits.Take(3))))}</strong></div>");
    }
    html.AppendLine($"            <div class=\"check-row ok\"><span>Workflow-ID</span><strong>{Html(ShortId(workflow.WorkflowId))}</strong></div>");
    html.AppendLine("          </div>");
    return html.ToString();
}

static string BuildFinalReportMarkdown(WorkflowSnapshot workflow, IReadOnlyList<AuditLogSnapshot> audits, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var testReport = artifacts.LastOrDefault(artifact => artifact.FileName.Equals("test-report.md", StringComparison.OrdinalIgnoreCase) && File.Exists(artifact.ArtifactPath));
    var pageSpec = artifacts.LastOrDefault(artifact => artifact.FileName.Equals("page-spec.json", StringComparison.OrdinalIgnoreCase) && File.Exists(artifact.ArtifactPath));
    var contractCheck = artifacts.LastOrDefault(artifact => artifact.FileName.Equals("page-contract-check.json", StringComparison.OrdinalIgnoreCase) && File.Exists(artifact.ArtifactPath));
    var htmlArtifact = artifacts.LastOrDefault(artifact => artifact.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase));
    var report = new StringBuilder();
    report.AppendLine($"# Eindrapport - {workflow.ModelName}");
    report.AppendLine();
    report.AppendLine($"- Workflow: {workflow.WorkflowId}");
    report.AppendLine($"- Gemeente: {workflow.MunicipalityId}");
    report.AppendLine($"- Provider: {workflow.Provider}");
    report.AppendLine($"- Status: {workflow.Status}");
    report.AppendLine($"- Stap: {workflow.CurrentStep}");
    report.AppendLine($"- Gegenereerd: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
    report.AppendLine();
    report.AppendLine("## Resultaat");
    report.AppendLine(htmlArtifact is null
        ? "- Er is nog geen HTML-resultaat beschikbaar."
        : $"- Laatste HTML artifact: `{htmlArtifact.FileName}`");
    report.AppendLine($"- Aantal artifacts: {artifacts.Count}");
    report.AppendLine($"- Aantal timeline-events: {audits.Count}");
    report.AppendLine();

    if (pageSpec is not null)
    {
        report.AppendLine("## PageSpec");
        report.AppendLine("```json");
        report.AppendLine(PrettyJsonOrOriginal(File.ReadAllText(pageSpec.ArtifactPath)));
        report.AppendLine("```");
        report.AppendLine();
    }

    if (testReport is not null)
    {
        report.AppendLine("## Kwaliteitsrapport");
        report.AppendLine(File.ReadAllText(testReport.ArtifactPath));
        report.AppendLine();
    }

    if (contractCheck is not null)
    {
        report.AppendLine("## Contract-check");
        report.AppendLine("```json");
        report.AppendLine(PrettyJsonOrOriginal(File.ReadAllText(contractCheck.ArtifactPath)));
        report.AppendLine("```");
        report.AppendLine();
    }

    report.AppendLine("## Timeline");
    foreach (var audit in audits)
    {
        report.AppendLine($"- {audit.OccurredAtUtc:yyyy-MM-dd HH:mm:ss} UTC | {audit.ServiceName} | {audit.Action}");
    }
    report.AppendLine();
    report.AppendLine("## Deeladvies");
    report.AppendLine("- Gebruik de export-zip voor delen van de gegenereerde output.");
    report.AppendLine("- Controleer de Deelcheck-tab voordat je artifacts buiten je eigen machine deelt.");
    report.AppendLine("- Laat bij needs_review altijd minstens een korte feedback-regenerate draaien.");
    return report.ToString();
}

static string BuildArchitecturePage()
{
    return """
        <!doctype html>
        <html lang="nl">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>Architectuur - Visma Circle PoC</title>
          <style>
            :root { --bg:#eef2f6; --panel:#fff; --ink:#182231; --muted:#607083; --line:#d9e1ea; --primary:#123b66; --green:#1d7f45; --orange:#b45a1b; --purple:#7056c9; }
            * { box-sizing:border-box; } body { margin:0; font-family:Arial,sans-serif; background:var(--bg); color:var(--ink); }
            main { max-width:1180px; margin:0 auto; padding:24px; } a { color:var(--primary); font-weight:700; text-decoration:none; }
            header { display:flex; justify-content:space-between; gap:18px; align-items:end; border-bottom:1px solid var(--line); padding-bottom:18px; margin-bottom:18px; }
            h1,h2,h3 { margin:0; } p { color:var(--muted); line-height:1.5; }
            .grid { display:grid; grid-template-columns:repeat(3,minmax(0,1fr)); gap:14px; } .flow { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:12px; margin:18px 0; }
            .card { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:16px; box-shadow:0 10px 24px rgba(20,32,48,.06); }
            .service { border-top:4px solid var(--primary); } .agent { border-top-color:var(--green); } .orchestrator { border-top-color:var(--orange); } .integration { border-top-color:var(--purple); }
            .arrow { align-self:center; text-align:center; color:var(--muted); font-weight:800; }
            ul { margin:10px 0 0 18px; padding:0; color:#34465c; line-height:1.55; }
            code { background:#eef3f8; padding:2px 5px; border-radius:4px; }
            @media(max-width:900px){.grid,.flow{grid-template-columns:1fr}header{align-items:flex-start;flex-direction:column}.arrow{text-align:left}}
          </style>
        </head>
        <body>
          <main>
            <header><div><h1>Development View - PoC architectuur</h1><p>Hoe de huidige demo aansluit op het Visma Circle AI Ontwikkelplatform.</p></div><a href="/">Terug naar PoC</a></header>
            <section class="flow">
              <article class="card service"><h2>User Interface</h2><p>Start workflows, spar met DesignAgent, review outputs, download zip en eindrapport.</p></article>
              <div class="arrow">naar</div>
              <article class="card orchestrator"><h2>Orchestrator</h2><p>Verdeelt events, bewaakt statussen, vraagt retries/regenerates aan.</p></article>
              <div class="arrow">naar agents</div>
            </section>
            <section class="grid">
              <article class="card agent"><h3>DesignAgent</h3><ul><li>Helpt de gebruiker de wens scherp te krijgen.</li><li>Maakt Model JSON en Config JSON voorstel.</li><li>Vertaalt vrije tekst naar PageSpec.</li></ul></article>
              <article class="card agent"><h3>PlannerAgent</h3><ul><li>Analyseert modeldefinitie.</li><li>Maakt plan en taakomschrijving.</li><li>Geeft domeincontext door.</li></ul></article>
              <article class="card agent"><h3>CoderAgent</h3><ul><li>Genereert HTML/CSS.</li><li>Slaat versies, PageSpec en projectbestanden op.</li><li>Gebruikt vaste rendererpaden voor bekende paginatypes.</li></ul></article>
              <article class="card agent"><h3>TesterAgent</h3><ul><li>Controleert HTML, CSS, labels, overflow en kwaliteit.</li><li>Geeft checks en waarschuwingen.</li><li>Kan quality gate naar review sturen.</li></ul></article>
              <article class="card agent"><h3>DebugAgent</h3><ul><li>Kan via gekozen provider/Ollama feedback analyseren.</li><li>Levert concrete verbeterinstructies voor regenerate.</li></ul></article>
              <article class="card integration"><h3>Provider Adapter</h3><ul><li>Nu lokaal vooral Ollama.</li><li>Ontworpen om later Claude/Azure OpenAI/Llama te wisselen zonder agents te herschrijven.</li></ul></article>
            </section>
            <section class="card" style="margin-top:16px"><h2>Wat is nog PoC?</h2><ul><li>De metamodel DB is nu SQLite en output store op disk, geen echte cluster/source-of-truth.</li><li>Git/SCM export maakt lokale commits en kan optioneel naar GitHub pushen, maar gebruikt nog geen enterprise SCM-integratie.</li><li>Designkwaliteit leunt deels op vaste renderers om zwakke lokale modellen te compenseren.</li></ul></section>
          </main>
        </body>
        </html>
        """;
}

static string BuildHomePage(SqliteDatabase db)
{
    var workflows = db.ListWorkflows();
    var completedCount = workflows.Count(workflow => workflow.Status == WorkflowStatuses.Completed || workflow.Status == WorkflowStatuses.Approved);
    var reviewCount = workflows.Count(workflow => workflow.Status == WorkflowStatuses.NeedsReview || workflow.Status == WorkflowStatuses.Failed || workflow.Status == WorkflowStatuses.Rejected);
    var activeCount = workflows.Count(workflow => workflow.Status is not WorkflowStatuses.Completed and not WorkflowStatuses.Approved and not WorkflowStatuses.NeedsReview and not WorkflowStatuses.Failed and not WorkflowStatuses.Rejected);
    var rows = BuildWorkflowRows(workflows.Select(workflow => BuildWorkflowListItem(workflow, db.ListArtifacts(workflow.WorkflowId))));

    var html = new StringBuilder();
    html.AppendLine("<html>");
    html.AppendLine("<head>");
    html.AppendLine("  <title>Visma Circle PoC</title>");
    html.AppendLine("  <style>");
    html.AppendLine("    :root { color-scheme: light; --bg: #eef2f6; --panel: #ffffff; --ink: #182231; --muted: #607083; --line: #d9e1ea; --primary: #123b66; --primary-2: #0e5a8a; --ok: #146c3e; --warn: #8a5a00; --bad: #a83232; --soft: #f7f9fc; }");
    html.AppendLine("    * { box-sizing: border-box; }");
    html.AppendLine("    body { font-family: Arial, sans-serif; margin: 0; background: linear-gradient(180deg, #eaf0f6 0, #f4f7fa 320px, var(--bg) 100%); color: var(--ink); }");
    html.AppendLine("    .shell { max-width: 1320px; margin: 0 auto; padding: 24px; }");
    html.AppendLine("    .app-header { display: flex; align-items: center; justify-content: space-between; gap: 24px; padding: 18px; border: 1px solid var(--line); border-radius: 8px; margin-bottom: 16px; background: rgba(255,255,255,.72); box-shadow: 0 10px 24px rgba(20,32,48,.06); }");
    html.AppendLine("    h1, h2 { margin: 0; letter-spacing: 0; }");
    html.AppendLine("    h1 { font-size: 1.8rem; line-height: 1.2; }");
    html.AppendLine("    h2 { font-size: 1.08rem; }");
    html.AppendLine("    .subtitle { margin: 8px 0 0; color: var(--muted); }");
    html.AppendLine("    .header-actions { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; justify-content: flex-end; }");
    html.AppendLine("    .provider-pill { border: 1px solid #b7c6d6; background: #f8fbfe; border-radius: 8px; padding: 10px 12px; color: #30465d; font-weight: 700; white-space: nowrap; text-decoration: none; }");
    html.AppendLine("    .status-strip { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; margin-bottom: 16px; }");
    html.AppendLine("    .metric { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 14px 16px; box-shadow: 0 8px 20px rgba(20,32,48,.05); }");
    html.AppendLine("    .metric span { display: block; color: var(--muted); font-size: .78rem; font-weight: 700; text-transform: uppercase; margin-bottom: 8px; }");
    html.AppendLine("    .metric strong { display: block; font-size: 1.55rem; line-height: 1; }");
    html.AppendLine("    .layout { display: grid; grid-template-columns: minmax(420px, 0.92fr) minmax(620px, 1.08fr); gap: 18px; align-items: start; }");
    html.AppendLine("    .card { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 18px; box-shadow: 0 10px 24px rgba(20, 32, 48, 0.07); }");
    html.AppendLine("    .workflow-form-card { max-height: calc(100vh - 170px); overflow-y: auto; padding-bottom: 0; }");
    html.AppendLine("    .form-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }");
    html.AppendLine("    .field-wide { grid-column: 1 / -1; }");
    html.AppendLine("    .inline-toggle { display: flex; align-items: center; gap: 0.45rem; margin-top: 0.35rem; color: var(--muted); font-size: 0.84rem; font-weight: 700; }");
    html.AppendLine("    .inline-toggle input { width: auto; }");
    html.AppendLine("    .template-section { margin: 14px 0 16px; padding: 12px; border: 1px solid var(--line); border-radius: 8px; background: #fbfdff; }");
    html.AppendLine("    .section-label { display: flex; justify-content: space-between; align-items: baseline; gap: 12px; margin-bottom: 10px; }");
    html.AppendLine("    .section-label strong { font-size: 0.92rem; }");
    html.AppendLine("    .section-label span { color: var(--muted); font-size: 0.8rem; }");
    html.AppendLine("    .templates { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }");
    html.AppendLine("    .template-button { min-height: auto; text-align: left; padding: 0.78rem; background: var(--soft); color: #24364a; border: 1px solid #cbd7e5; border-left: 4px solid #8ea9c4; position: relative; }");
    html.AppendLine("    .template-button:hover { background: #edf5fb; border-color: #95b2cd; border-left-color: var(--primary-2); transform: translateY(-1px); }");
    html.AppendLine("    .template-button.active { background: #e9f3fb; border-color: #85abc9; border-left-color: var(--primary); box-shadow: inset 0 0 0 1px rgba(14,90,138,0.12); }");
    html.AppendLine("    .template-type { display: inline-block; margin-bottom: 0.35rem; border-radius: 999px; padding: 0.16rem 0.45rem; background: #e8eef5; color: #43566b; font-size: 0.72rem; font-weight: 700; }");
    html.AppendLine("    .template-button strong { display: block; font-size: 0.92rem; margin-bottom: 0.2rem; }");
    html.AppendLine("    .template-button span { display: block; color: var(--muted); font-size: 0.8rem; line-height: 1.35; }");
    html.AppendLine("    .design-agent-panel { margin: 0 0 16px; padding: 12px; border: 1px solid #bfd0df; border-radius: 8px; background: #f8fbfe; }");
    html.AppendLine("    .design-agent-panel textarea { min-height: 96px; font-family: Arial, sans-serif; }");
    html.AppendLine("    .assist-actions { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-top: 10px; }");
    html.AppendLine("    .assist-actions span { color: var(--muted); font-size: 0.82rem; }");
    html.AppendLine("    .assist-result { display: none; margin-top: 10px; border: 1px solid var(--line); border-radius: 8px; background: white; padding: 10px; color: #25364a; font-size: 0.88rem; line-height: 1.45; }");
    html.AppendLine("    .assist-result ul { margin: 8px 0 0 18px; padding: 0; }");
    html.AppendLine("    .proposal-grid { display: grid; grid-template-columns: 1fr; gap: 8px; margin-top: 10px; }");
    html.AppendLine("    .proposal-card { width: 100%; min-height: 0; text-align: left; background: #f7f9fc; color: #25364a; border: 1px solid #cbd7e5; border-radius: 8px; padding: 10px; }");
    html.AppendLine("    .proposal-card strong { display: block; margin-bottom: 4px; }");
    html.AppendLine("    .proposal-card span { display: block; color: var(--muted); font-size: .8rem; line-height: 1.35; }");
    html.AppendLine("    .spec-editor { grid-column: 1 / -1; border: 1px solid var(--line); border-radius: 8px; background: #fbfdff; padding: 12px; }");
    html.AppendLine("    .spec-editor h3 { margin: 0 0 10px; font-size: .95rem; }");
    html.AppendLine("    .spec-editor textarea { min-height: 84px; font-family: Arial, sans-serif; }");
    html.AppendLine("    .spec-preview { grid-column: 1 / -1; border: 1px solid #b9cde0; border-left: 4px solid var(--primary); border-radius: 8px; background: #f8fbfe; padding: 12px; }");
    html.AppendLine("    .spec-preview h3 { margin: 0 0 8px; font-size: .95rem; }");
    html.AppendLine("    .preview-grid { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 8px; margin-top: 8px; }");
    html.AppendLine("    .preview-item { border: 1px solid var(--line); border-radius: 8px; background: white; padding: 9px; overflow-wrap: anywhere; }");
    html.AppendLine("    .preview-item span { display: block; color: var(--muted); font-size: .72rem; font-weight: 800; text-transform: uppercase; margin-bottom: 4px; }");
    html.AppendLine("    .preview-list { margin: 10px 0 0 18px; padding: 0; color: #34465c; font-size: .84rem; }");
    html.AppendLine("    .lock-banner { display: inline-flex; align-items: center; gap: 8px; border-radius: 999px; padding: 6px 10px; background: #e9f3fb; color: var(--primary); font-size: .78rem; font-weight: 800; }");
    html.AppendLine("    .toolbar-control { display: inline-flex; align-items: center; gap: 7px; color: var(--muted); font-size: .82rem; font-weight: 700; }");
    html.AppendLine("    .toolbar-control input { width: auto; }");
    html.AppendLine("    .preset-row { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 8px; margin: 10px 0 14px; }");
    html.AppendLine("    .preset-button { min-height: 0; padding: 9px; background: #eef3f8; color: #26384c; border: 1px solid #cbd7e5; }");
    html.AppendLine("    .preset-button.active { background: var(--primary); color: white; border-color: var(--primary); }");
    html.AppendLine("    .mini-actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 8px; }");
    html.AppendLine("    .mini-actions button { min-height: 0; padding: 8px 10px; background: #eef3f8; color: #26384c; border: 1px solid #cbd7e5; }");
    html.AppendLine("    .danger-zone { margin-top: 12px; padding-top: 12px; border-top: 1px solid var(--line); }");
    html.AppendLine("    .danger-zone button { background: #fdecec; color: var(--bad); border: 1px solid #f1c9c9; }");
    html.AppendLine("    .advanced-fields { grid-column: 1 / -1; border: 1px solid var(--line); border-radius: 8px; background: #fbfdff; overflow: hidden; }");
    html.AppendLine("    .advanced-fields summary { cursor: pointer; padding: 12px; font-weight: 800; color: #26384c; list-style-position: inside; }");
    html.AppendLine("    .advanced-fields summary span { display: block; margin-top: 3px; color: var(--muted); font-size: 0.8rem; font-weight: 400; }");
    html.AppendLine("    .advanced-body { padding: 0 12px 12px; display: grid; gap: 12px; }");
    html.AppendLine("    textarea, input, select { width: 100%; padding: 0.72rem 0.78rem; border-radius: 6px; border: 1px solid #bdcad8; background: #fbfdff; color: var(--ink); font: inherit; }");
    html.AppendLine("    textarea { min-height: 132px; resize: vertical; font-family: Consolas, 'Courier New', monospace; font-size: 0.9rem; }");
    html.AppendLine("    input:focus, textarea:focus, select:focus { outline: 2px solid rgba(14,90,138,0.2); border-color: var(--primary-2); background: white; }");
    html.AppendLine("    label { display:block; margin-bottom: 0.28rem; font-size: 0.86rem; font-weight: 700; color: #304050; }");
    html.AppendLine("    .actions { display: flex; justify-content: flex-end; margin-top: 14px; }");
    html.AppendLine("    .submit-bar { position: sticky; bottom: 0; margin: 14px -18px 0; padding: 12px 18px; background: rgba(255,255,255,0.96); border-top: 1px solid var(--line); }");
    html.AppendLine("    button { min-height: 42px; padding: 0.75rem 1rem; border: none; border-radius: 6px; background: var(--primary); color: white; font-weight: 700; cursor: pointer; }");
    html.AppendLine("    button:hover { background: var(--primary-2); }");
    html.AppendLine("    .workflows-card { max-height: calc(100vh - 170px); overflow: hidden; display: flex; flex-direction: column; }");
    html.AppendLine("    .table-wrap { overflow-y: auto; border: 1px solid var(--line); border-radius: 8px; }");
    html.AppendLine("    table { width: 100%; table-layout: fixed; border-collapse: collapse; background: white; }");
    html.AppendLine("    th, td { text-align: left; padding: 0.68rem 0.65rem; border-bottom: 1px solid #e7edf4; font-size: 0.88rem; vertical-align: middle; overflow: hidden; text-overflow: ellipsis; }");
    html.AppendLine("    th:nth-child(1), td:nth-child(1) { width: 92px; }");
    html.AppendLine("    th:nth-child(2), td:nth-child(2) { width: 27%; }");
    html.AppendLine("    th:nth-child(3), td:nth-child(3) { width: 84px; }");
    html.AppendLine("    th:nth-child(4), td:nth-child(4) { width: 112px; }");
    html.AppendLine("    th:nth-child(5), td:nth-child(5) { width: 64px; }");
    html.AppendLine("    th:nth-child(6), td:nth-child(6) { width: 104px; }");
    html.AppendLine("    th:nth-child(7), td:nth-child(7) { width: 112px; }");
    html.AppendLine("    th { position: sticky; top: 0; z-index: 1; background: #f7f9fc; color: #46586b; font-size: 0.78rem; text-transform: uppercase; }");
    html.AppendLine("    tbody tr:hover { background: #f8fbfe; }");
    html.AppendLine("    tr:last-child td { border-bottom: 0; }");
    html.AppendLine("    code { background: #eef3f8; padding: 0.2rem 0.4rem; border-radius: 6px; font-size: 0.82rem; }");
    html.AppendLine("    .id-link { color: inherit; text-decoration: none; }");
    html.AppendLine("    .id-link:hover code { background: #dceafa; }");
    html.AppendLine("    .table-head { display: flex; align-items: center; justify-content: space-between; gap: 1rem; margin-bottom: 0.85rem; }");
    html.AppendLine("    .live { display: inline-flex; align-items: center; gap: 0.45rem; color: var(--muted); font-size: 0.86rem; white-space: nowrap; }");
    html.AppendLine("    .dot { width: 0.55rem; height: 0.55rem; border-radius: 999px; background: #1f9d55; box-shadow: 0 0 0 4px rgba(31,157,85,0.12); }");
    html.AppendLine("    .status, .quality { display: inline-block; width: 100%; max-width: 7rem; border-radius: 999px; padding: 0.28rem 0.42rem; text-align: center; font-weight: 700; font-size: 0.76rem; background: #eef3f8; color: #304050; }");
    html.AppendLine("    .status-completed, .status-tested, .status-approved { background: #e6f6ed; color: var(--ok); }");
    html.AppendLine("    .status-failed, .status-needs_review, .status-rejected { background: #fdecec; color: var(--bad); }");
    html.AppendLine("    .status-received, .status-planned, .status-code_generated, .status-regenerating { background: #fff4d8; color: var(--warn); }");
    html.AppendLine("    .quality-ok { background: #e6f6ed; color: var(--ok); } .quality-warn { background: #fdecec; color: var(--bad); } .quality-wait { background: #fff4d8; color: var(--warn); }");
    html.AppendLine("    @media (max-width: 960px) { .shell { padding: 16px; } .layout, .status-strip { grid-template-columns: 1fr; } .app-header { align-items: start; flex-direction: column; } .header-actions { justify-content: flex-start; } }");
    html.AppendLine("    @media (max-width: 640px) { .form-grid, .templates, .preview-grid { grid-template-columns: 1fr; } .field-wide { grid-column: auto; } .table-head { align-items: start; flex-direction: column; } h1 { font-size: 1.45rem; } }");
    html.AppendLine("  </style>");
    html.AppendLine("</head>");
    html.AppendLine("<body>");
    html.AppendLine("  <main class=\"shell\">");
    html.AppendLine("    <header class=\"app-header\">");
    html.AppendLine("      <div>");
    html.AppendLine("        <h1>Visma Circle AI Ontwikkelplatform PoC</h1>");
    html.AppendLine("        <p class=\"subtitle\">Genereer webpagina's vanuit model- en configuratiegegevens.</p>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"header-actions\">");
    html.AppendLine("        <a class=\"provider-pill\" href=\"/architecture\">Architectuur</a>");
    html.AppendLine("        <a class=\"provider-pill\" href=\"/demo\">Demo flow</a>");
    html.AppendLine("        <div class=\"provider-pill\">Provider: <span id=\"provider-display\">ollama</span></div>");
    html.AppendLine("        <form method=\"post\" action=\"/workflows/cleanup\" onsubmit=\"return confirm('Alle workflows en artifacts verwijderen?')\"><button type=\"submit\" class=\"preset-button\">Cleanup</button></form>");
    html.AppendLine("      </div>");
    html.AppendLine("    </header>");
    html.AppendLine("    <section class=\"status-strip\" aria-label=\"Workflow samenvatting\">");
    html.AppendLine($"      <article class=\"metric\"><span>Totaal</span><strong>{workflows.Count}</strong></article>");
    html.AppendLine($"      <article class=\"metric\"><span>Voltooid</span><strong>{completedCount}</strong></article>");
    html.AppendLine($"      <article class=\"metric\"><span>Review nodig</span><strong>{reviewCount}</strong></article>");
    html.AppendLine($"      <article class=\"metric\"><span>Bezig</span><strong>{activeCount}</strong></article>");
    html.AppendLine("    </section>");
    html.AppendLine("    <section class=\"layout\">");
    html.AppendLine("  <div class=\"card workflow-form-card\">");
    html.AppendLine("    <h2>Nieuwe workflow</h2>");
    html.AppendLine("    <div class=\"template-section\">");
    html.AppendLine("      <div class=\"section-label\"><strong>Kies een hoogwaardige template</strong><span id=\"selected-template\">Vernietigingstaken geselecteerd</span></div>");
    html.AppendLine("      <div class=\"templates\" aria-label=\"Pagina templates\">");
    html.AppendLine("      <button class=\"template-button\" type=\"button\" data-template=\"vernietigingstaken\"><span class=\"template-type\">Dashboard</span><strong>Vernietigingstaken</strong><span>Beste demo-template voor het ontvangen metamodel.</span></button>");
    html.AppendLine("      <button class=\"template-button\" type=\"button\" data-template=\"login\"><span class=\"template-type\">Login</span><strong>Medewerkerslogin</strong><span>Strakke inlogpagina zonder dashboard-elementen.</span></button>");
    html.AppendLine("      <button class=\"template-button\" type=\"button\" data-template=\"vergunningaanvragen\"><span class=\"template-type\">Dashboard</span><strong>Vergunningaanvragen</strong><span>Werkvoorraad, deadlines, filters en zaakbehandeling.</span></button>");
    html.AppendLine("      <button class=\"template-button\" type=\"button\" data-template=\"aanvragen\"><span class=\"template-type\">Overzicht</span><strong>Zaakoverzicht</strong><span>Tabelweergave met filters, status en prioriteit.</span></button>");
    html.AppendLine("      <button class=\"template-button\" type=\"button\" data-template=\"zaakdetail\"><span class=\"template-type\">Detail</span><strong>Zaakdetail</strong><span>Samenvatting, tijdlijn, documenten en acties.</span></button>");
    html.AppendLine("      <button class=\"template-button\" type=\"button\" data-template=\"aanvraagformulier\"><span class=\"template-type\">Formulier</span><strong>Aanvraagformulier</strong><span>Geleid formulier met bijlagen en controle.</span></button>");
    html.AppendLine("      </div>");
    html.AppendLine("    </div>");
    html.AppendLine("    <div class=\"template-section\">");
    html.AppendLine("      <div class=\"section-label\"><strong>Quality preset</strong><span>Stuurt layout, validatie en stijl</span></div>");
    html.AppendLine("      <div class=\"preset-row\">");
    html.AppendLine("        <button class=\"preset-button active\" type=\"button\" data-preset=\"internal\">Interne tool</button>");
    html.AppendLine("        <button class=\"preset-button\" type=\"button\" data-preset=\"citizen\">Inwonersportaal</button>");
    html.AppendLine("        <button class=\"preset-button\" type=\"button\" data-preset=\"management\">Management</button>");
    html.AppendLine("        <button class=\"preset-button\" type=\"button\" data-preset=\"casework\">Zaakbehandeling</button>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"mini-actions\"><button id=\"save_template_button\" type=\"button\">Template opslaan</button><button id=\"load_template_button\" type=\"button\">Mijn template laden</button></div>");
    html.AppendLine("    </div>");
    html.AppendLine("    <div class=\"design-agent-panel\">");
    html.AppendLine("      <div class=\"section-label\"><strong>Sparren met DesignAgent</strong><span>Beschrijf vrij wat je wilt maken</span></div>");
    html.AppendLine("      <textarea id=\"design_prompt\" placeholder=\"Bijvoorbeeld: Ik wil een dashboard voor vergunningaanvragen waarin medewerkers open aanvragen, deadlines, behandelaars en urgente zaken kunnen zien.\"></textarea>");
    html.AppendLine("      <div class=\"assist-actions\">");
    html.AppendLine("        <span id=\"assist_status\">De agent vult Model JSON en Config JSON als voorstel.</span>");
    html.AppendLine("        <button id=\"design_assist_button\" type=\"button\">Spar met DesignAgent</button>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div id=\"assist_result\" class=\"assist-result\"></div>");
    html.AppendLine("    </div>");
    html.AppendLine("    <div class=\"design-agent-panel\">");
    html.AppendLine("      <div class=\"section-label\"><strong>Metamodel-importer</strong><span>Plak tekstdefinitie of gebruik demo</span></div>");
    html.AppendLine("      <textarea id=\"metamodel_text\" placeholder=\"Plak hier de GEGEVENSMODEL DEFINITIE IN TEKST...\"></textarea>");
    html.AppendLine("      <div class=\"mini-actions\"><button id=\"parse_metamodel_button\" type=\"button\">Zet om naar PageSpec</button><button id=\"demo_mode_button\" type=\"button\">Laad demo vernietigingstaken</button><span id=\"metamodel_status\" class=\"muted\"></span></div>");
    html.AppendLine("    </div>");
    html.AppendLine("    <form method=\"post\" action=\"/submit\">");
    html.AppendLine("      <div class=\"form-grid\">");
    html.AppendLine("      <div>");
    html.AppendLine("      <label>Tenant ID</label>");
    html.AppendLine("      <input name=\"tenant_id\" value=\"visma\" />");
    html.AppendLine("      </div>");
    html.AppendLine("      <div>");
    html.AppendLine("      <label>Gemeente ID</label>");
    html.AppendLine("      <input name=\"municipality_id\" value=\"gemeente-utrecht\" />");
    html.AppendLine("      </div>");
    html.AppendLine("      <input id=\"page_type\" type=\"hidden\" value=\"dashboard\" />");
    html.AppendLine("      <div>");
    html.AppendLine("      <label>Domein</label>");
    html.AppendLine("      <input id=\"domain\" value=\"archiefbeheer\" />");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"field-wide\">");
    html.AppendLine("      <label>Hoofdobject</label>");
    html.AppendLine("      <input id=\"primary_entity\" value=\"Vernietigingstaak\" />");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"spec-editor\">");
    html.AppendLine("        <h3>PageSpec editor</h3>");
    html.AppendLine("        <div class=\"form-grid\">");
    html.AppendLine("          <div class=\"field-wide\"><label>Doel van de pagina</label><input id=\"spec_goal\" placeholder=\"Bijvoorbeeld: behandel open vergunningaanvragen en bewaak deadlines\" /></div>");
    html.AppendLine("          <div><label>Doelgroep</label><input id=\"spec_audience\" placeholder=\"gemeente medewerker\" /></div>");
    html.AppendLine("          <div><label>Primaire kleur</label><input id=\"spec_primary_color\" placeholder=\"#123b66\" /></div>");
    html.AppendLine("          <div class=\"field-wide\"><label>Eisen</label><textarea id=\"spec_requirements\" placeholder=\"Een eis per regel, bijvoorbeeld: Toon KPI's, filters, tabel en detailpaneel\"></textarea></div>");
    html.AppendLine("          <div class=\"field-wide\"><label>Niet doen</label><textarea id=\"spec_forbidden\" placeholder=\"Een regel per verboden output, bijvoorbeeld: Geen loginpagina\"></textarea></div>");
    html.AppendLine("          <div class=\"field-wide\"><label>Voorbeelddata</label><textarea id=\"sample_data\" placeholder=\"Een voorbeeld per regel, bijvoorbeeld: Bouwbedrijf Janssen | In behandeling | 01-07-2026\"></textarea></div>");
    html.AppendLine("        </div>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div id=\"pagespec_preview\" class=\"spec-preview field-wide\"></div>");
    html.AppendLine("      <div class=\"field-wide\">");
    html.AppendLine("      <label>Modelnaam</label>");
    html.AppendLine("      <input id=\"model_name\" name=\"model_name\" value=\"VernietigingstaakDashboard\" readonly />");
    html.AppendLine("      <label class=\"inline-toggle\"><input id=\"custom_model_name\" type=\"checkbox\" /> Eigen naam gebruiken</label>");
    html.AppendLine("      </div>");
    html.AppendLine("      <details class=\"advanced-fields\">");
    html.AppendLine("      <summary>Geavanceerd <span>Model JSON en Config JSON voor debugging of handmatige aanpassing.</span></summary>");
    html.AppendLine("      <div class=\"advanced-body\">");
    html.AppendLine("      <div>");
    html.AppendLine("      <label>Model JSON</label>");
    html.AppendLine("      <textarea id=\"model_json\" name=\"model_json\" rows=\"8\">{\"pageType\":\"dashboard\",\"domain\":\"archiefbeheer\",\"audience\":\"gemeente medewerker\",\"goal\":\"Beheer en review vernietigingstaken voor archiefbeheer\",\"primaryEntity\":\"Vernietigingstaak\",\"entities\":[{\"name\":\"Vernietigingstaak\",\"fields\":[{\"name\":\"Aantekeningen\",\"type\":\"text\"},{\"name\":\"Datum\",\"type\":\"date\"},{\"name\":\"Status\",\"type\":\"text\"}],\"relationships\":[{\"target\":\"Gebruiker\",\"role\":\"Behandelaar\",\"cardinality\":\"exactly_one\"},{\"target\":\"Gebruiker\",\"role\":\"Proceseigenaar\",\"cardinality\":\"exactly_one\"},{\"target\":\"Gebruiker\",\"role\":\"Archivaris\",\"cardinality\":\"exactly_one\"},{\"target\":\"Bron\",\"role\":\"Bronnen\",\"cardinality\":\"zero_or_more\"}]},{\"name\":\"Gebruiker\",\"fields\":[{\"name\":\"Emailadres\",\"type\":\"text\"},{\"name\":\"Naam\",\"type\":\"text\"}]},{\"name\":\"Bron\",\"fields\":[{\"name\":\"Naam\",\"type\":\"text\"},{\"name\":\"Beschrijving\",\"type\":\"text\"}],\"relationships\":[{\"target\":\"Vernietigingstaak\",\"cardinality\":\"exactly_one\"}]}],\"uiRequirements\":[\"Maak een operationeel dashboard, geen simpele entiteitenlijst\",\"Toon Vernietigingstaak als hoofdobject\",\"Maak KPI-kaarten voor Open, In behandeling, Wacht op akkoord en Afgerond\",\"Maak een tabel met vernietigingstaken\",\"Gebruik kolommen: Datum, Status, Behandelaar, Proceseigenaar, Archivaris en Aantal bronnen\",\"Voeg filters toe voor Status, Datum en Behandelaar\",\"Voeg een detailpaneel toe voor de geselecteerde vernietigingstaak\",\"Toon in het detailpaneel de bronnen met Naam en Beschrijving\",\"Voeg actieknoppen toe zoals Nieuwe taak, Review taak en Markeer als afgerond\",\"Gebruik realistische voorbeelddata in het Nederlands\"]}</textarea>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div>");
    html.AppendLine("      <label>Config JSON</label>");
    html.AppendLine("      <textarea id=\"config_json\" name=\"config_json\" rows=\"8\">{\"theme\":\"municipal\",\"primaryColor\":\"#123b66\",\"secondaryColor\":\"#0e5a8a\",\"layout\":\"sidebar dashboard\",\"style\":\"professional operational\",\"density\":\"compact\",\"language\":\"nl\",\"accessibility\":\"WCAG friendly\",\"visualRequirements\":[\"Gebruik een zakelijke overheidstijl\",\"Gebruik een sidebar of topnavigatie\",\"Gebruik duidelijke statusbadges\",\"Gebruik kaarten voor KPI's\",\"Gebruik een overzichtelijke datatabel\",\"Gebruik geen marketing hero layout\",\"Zorg dat het scherm voelt als een intern werksysteem voor medewerkers\"]}</textarea>");
    html.AppendLine("      </div>");
    html.AppendLine("      </div>");
    html.AppendLine("      </details>");
    html.AppendLine("      <div class=\"field-wide\">");
    html.AppendLine("      <label>Provider</label>");
    html.AppendLine("      <input id=\"provider\" name=\"provider\" value=\"ollama\" />");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"field-wide\">");
    html.AppendLine("      <label>Modelnaam provider</label>");
    html.AppendLine("      <input id=\"provider_model\" name=\"provider_model\" value=\"\" placeholder=\"Bijvoorbeeld qwen2.5-coder of llama3.2\" />");
    html.AppendLine("      <div class=\"mini-actions\"><button id=\"provider_health_button\" type=\"button\">Test provider</button><span id=\"provider_health_result\" class=\"muted\"></span></div>");
    html.AppendLine("      <div class=\"mini-actions\"><button id=\"provider_benchmark_button\" type=\"button\">Benchmark modellen</button><input id=\"benchmark_models\" placeholder=\"llama3.2, qwen2.5-coder\" /><span id=\"benchmark_result\" class=\"muted\"></span></div>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"field-wide\">");
    html.AppendLine("      <label class=\"inline-toggle\"><input id=\"strict_mode\" type=\"checkbox\" checked /> Strikt volgen: behoud paginatype, hoofdobject en verboden output</label>");
    html.AppendLine("      <input id=\"prompt_profile\" name=\"prompt_profile\" type=\"hidden\" value=\"strict\" />");
    html.AppendLine("      </div>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"actions submit-bar\">");
    html.AppendLine("      <button type=\"submit\">Start workflow</button>");
    html.AppendLine("      </div>");
    html.AppendLine("    </form>");
    html.AppendLine("  </div>");
    html.AppendLine("  <div class=\"card workflows-card\">");
    html.AppendLine("    <div class=\"table-head\">");
    html.AppendLine("      <h2>Workflows</h2>");
    html.AppendLine("      <div class=\"header-actions\"><label class=\"toolbar-control\"><input id=\"hide_completed\" type=\"checkbox\" /> Verberg afgerond</label><span class=\"live\"><span class=\"dot\"></span><span id=\"live-status\">Live status actief</span></span></div>");
    html.AppendLine("    </div>");
    html.AppendLine("    <div class=\"table-wrap\">");
    html.AppendLine("    <table>");
    html.AppendLine("      <thead><tr><th>ID</th><th>Model</th><th>Gemeente</th><th>Status</th><th>Versie</th><th>Kwaliteit</th><th>Stap</th></tr></thead>");
    html.AppendLine("      <tbody id=\"workflow-rows\">");
    html.AppendLine(rows);
    html.AppendLine("      </tbody>");
    html.AppendLine("    </table>");
    html.AppendLine("    </div>");
    html.AppendLine("  </div>");
    html.AppendLine("    </section>");
    html.AppendLine("  </main>");
    html.AppendLine("  <script>");
    html.AppendLine("    const rows = document.getElementById('workflow-rows');");
    html.AppendLine("    const liveStatus = document.getElementById('live-status');");
    html.AppendLine("    const providerInput = document.getElementById('provider');");
    html.AppendLine("    const providerDisplay = document.getElementById('provider-display');");
    html.AppendLine("    const selectedTemplate = document.getElementById('selected-template');");
    html.AppendLine("    const pageTypeInput = document.getElementById('page_type');");
    html.AppendLine("    const domainInput = document.getElementById('domain');");
    html.AppendLine("    const primaryEntityInput = document.getElementById('primary_entity');");
    html.AppendLine("    const modelNameInput = document.getElementById('model_name');");
    html.AppendLine("    const customModelNameInput = document.getElementById('custom_model_name');");
    html.AppendLine("    const modelJsonInput = document.getElementById('model_json');");
    html.AppendLine("    const configJsonInput = document.getElementById('config_json');");
    html.AppendLine("    const specGoalInput = document.getElementById('spec_goal');");
    html.AppendLine("    const specAudienceInput = document.getElementById('spec_audience');");
    html.AppendLine("    const specPrimaryColorInput = document.getElementById('spec_primary_color');");
    html.AppendLine("    const specRequirementsInput = document.getElementById('spec_requirements');");
    html.AppendLine("    const specForbiddenInput = document.getElementById('spec_forbidden');");
    html.AppendLine("    const sampleDataInput = document.getElementById('sample_data');");
    html.AppendLine("    const providerModelInput = document.getElementById('provider_model');");
    html.AppendLine("    const promptProfileInput = document.getElementById('prompt_profile');");
    html.AppendLine("    const strictModeInput = document.getElementById('strict_mode');");
    html.AppendLine("    const pageSpecPreview = document.getElementById('pagespec_preview');");
    html.AppendLine("    const hideCompletedInput = document.getElementById('hide_completed');");
    html.AppendLine("    const providerHealthButton = document.getElementById('provider_health_button');");
    html.AppendLine("    const providerHealthResult = document.getElementById('provider_health_result');");
    html.AppendLine("    const providerBenchmarkButton = document.getElementById('provider_benchmark_button');");
    html.AppendLine("    const benchmarkModelsInput = document.getElementById('benchmark_models');");
    html.AppendLine("    const benchmarkResult = document.getElementById('benchmark_result');");
    html.AppendLine("    const saveTemplateButton = document.getElementById('save_template_button');");
    html.AppendLine("    const loadTemplateButton = document.getElementById('load_template_button');");
    html.AppendLine("    const metamodelTextInput = document.getElementById('metamodel_text');");
    html.AppendLine("    const parseMetamodelButton = document.getElementById('parse_metamodel_button');");
    html.AppendLine("    const demoModeButton = document.getElementById('demo_mode_button');");
    html.AppendLine("    const metamodelStatus = document.getElementById('metamodel_status');");
    html.AppendLine("    const designPromptInput = document.getElementById('design_prompt');");
    html.AppendLine("    const designAssistButton = document.getElementById('design_assist_button');");
    html.AppendLine("    const assistStatus = document.getElementById('assist_status');");
    html.AppendLine("    const assistResult = document.getElementById('assist_result');");
    html.AppendLine("    let pendingAssistResult = null;");
    html.AppendLine("    function syncProviderDisplay() { const provider = providerInput.value.trim() || 'niet ingesteld'; const model = providerModelInput.value.trim(); providerDisplay.textContent = model ? `${provider}:${model}` : provider; }");
    html.AppendLine("    providerInput.addEventListener('input', syncProviderDisplay);");
    html.AppendLine("    providerModelInput.addEventListener('input', syncProviderDisplay);");
    html.AppendLine("    syncProviderDisplay();");
    html.AppendLine("    function readModelJson() {");
    html.AppendLine("      try { return JSON.parse(modelJsonInput.value || '{}'); } catch { return {}; }");
    html.AppendLine("    }");
    html.AppendLine("    function syncModelControlsFromJson() {");
    html.AppendLine("      const model = readModelJson();");
    html.AppendLine("      pageTypeInput.value = model.pageType || 'dashboard';");
    html.AppendLine("      domainInput.value = model.domain || '';");
    html.AppendLine("      primaryEntityInput.value = model.primaryEntity || '';");
    html.AppendLine("      specGoalInput.value = model.goal || model.designBrief?.purpose || '';");
    html.AppendLine("      specAudienceInput.value = model.audience || '';");
    html.AppendLine("      specRequirementsInput.value = Array.isArray(model.uiRequirements) ? model.uiRequirements.join('\\n') : Array.isArray(model.designBrief?.requiredComponents) ? model.designBrief.requiredComponents.join('\\n') : '';");
    html.AppendLine("      specForbiddenInput.value = Array.isArray(model.forbiddenOutput) ? model.forbiddenOutput.join('\\n') : Array.isArray(model.designBrief?.forbiddenOutput) ? model.designBrief.forbiddenOutput.join('\\n') : '';");
    html.AppendLine("      sampleDataInput.value = Array.isArray(model.sampleData) ? model.sampleData.join('\\n') : '';");
    html.AppendLine("      promptProfileInput.value = model.promptProfile || 'strict';");
    html.AppendLine("      strictModeInput.checked = promptProfileInput.value !== 'demo-proof';");
    html.AppendLine("      try { const cfg = JSON.parse(configJsonInput.value || '{}'); specPrimaryColorInput.value = cfg.primaryColor || model.primaryColor || '#123b66'; } catch { specPrimaryColorInput.value = model.primaryColor || '#123b66'; }");
    html.AppendLine("      syncModelName();");
    html.AppendLine("      renderPageSpecPreview();");
    html.AppendLine("    }");
    html.AppendLine("    function pascalCase(value) {");
    html.AppendLine("      return String(value || '').normalize('NFD').replace(/[\\u0300-\\u036f]/g, '').replace(/[^a-zA-Z0-9]+/g, ' ').trim().split(/\\s+/).filter(Boolean).map(part => part.charAt(0).toUpperCase() + part.slice(1)).join('');");
    html.AppendLine("    }");
    html.AppendLine("    function pageTypeSuffix(value) {");
    html.AppendLine("      return ({ dashboard: 'Dashboard', login: 'Login', form: 'Formulier', 'case list': 'Overzicht', detail: 'Detail' })[value] || pascalCase(value);");
    html.AppendLine("    }");
    html.AppendLine("    function syncModelName() {");
    html.AppendLine("      if (customModelNameInput.checked) return;");
    html.AppendLine("      const entity = pascalCase(primaryEntityInput.value || domainInput.value || 'Pagina');");
    html.AppendLine("      modelNameInput.value = `${entity}${pageTypeSuffix(pageTypeInput.value)}`;");
    html.AppendLine("    }");
    html.AppendLine("    function syncModelJsonFromControls() {");
    html.AppendLine("      const model = readModelJson();");
    html.AppendLine("      model.pageType = pageTypeInput.value;");
    html.AppendLine("      model.domain = domainInput.value.trim();");
    html.AppendLine("      model.primaryEntity = primaryEntityInput.value.trim();");
    html.AppendLine("      model.goal = specGoalInput.value.trim();");
    html.AppendLine("      model.audience = specAudienceInput.value.trim() || 'gemeente medewerker';");
    html.AppendLine("      model.uiRequirements = specRequirementsInput.value.split('\\n').map(item => item.trim()).filter(Boolean);");
    html.AppendLine("      model.forbiddenOutput = specForbiddenInput.value.split('\\n').map(item => item.trim()).filter(Boolean);");
    html.AppendLine("      model.sampleData = sampleDataInput.value.split('\\n').map(item => item.trim()).filter(Boolean);");
    html.AppendLine("      model.promptProfile = strictModeInput.checked ? 'strict' : 'demo-proof';");
    html.AppendLine("      promptProfileInput.value = model.promptProfile;");
    html.AppendLine("      if (strictModeInput.checked) {");
    html.AppendLine("        model.uiRequirements = [...new Set([...(model.uiRequirements || []), 'Behoud exact dit paginatype tijdens generatie en regenerate.', 'Gebruik het hoofdobject als basis voor de inhoud.'])];");
    html.AppendLine("        model.forbiddenOutput = [...new Set([...(model.forbiddenOutput || []), 'Geen ander paginatype maken dan pageType vraagt.'])];");
    html.AppendLine("      }");
    html.AppendLine("      modelJsonInput.value = JSON.stringify(model, null, 2);");
    html.AppendLine("      try { const cfg = JSON.parse(configJsonInput.value || '{}'); cfg.primaryColor = specPrimaryColorInput.value.trim() || cfg.primaryColor || '#123b66'; configJsonInput.value = JSON.stringify(cfg, null, 2); } catch {}");
    html.AppendLine("      syncModelName();");
    html.AppendLine("      renderPageSpecPreview();");
    html.AppendLine("    }");
    html.AppendLine("    function renderPageSpecPreview() {");
    html.AppendLine("      const reqs = specRequirementsInput.value.split('\\n').map(item => item.trim()).filter(Boolean);");
    html.AppendLine("      const forbidden = specForbiddenInput.value.split('\\n').map(item => item.trim()).filter(Boolean);");
    html.AppendLine("      const type = pageTypeInput.value || 'dashboard';");
    html.AppendLine("      pageSpecPreview.innerHTML = `<div class=\"section-label\"><strong>Controle voor start</strong><span class=\"lock-banner\">Type-lock: ${escapeHtml(type)}</span></div><div class=\"preview-grid\"><div class=\"preview-item\"><span>Type</span>${escapeHtml(type)}</div><div class=\"preview-item\"><span>Domein</span>${escapeHtml(domainInput.value || '-')}</div><div class=\"preview-item\"><span>Hoofdobject</span>${escapeHtml(primaryEntityInput.value || '-')}</div></div><ul class=\"preview-list\">${reqs.slice(0, 4).map(item => `<li>${escapeHtml(item)}</li>`).join('') || '<li>Geen eisen ingevuld.</li>'}</ul>${forbidden.length ? `<ul class=\"preview-list\"><li><strong>Niet doen:</strong> ${escapeHtml(forbidden.slice(0, 3).join(', '))}</li></ul>` : ''}`;");
    html.AppendLine("    }");
    html.AppendLine("    [pageTypeInput, domainInput, primaryEntityInput, specGoalInput, specAudienceInput, specPrimaryColorInput, specRequirementsInput, specForbiddenInput, sampleDataInput].forEach(input => input.addEventListener('input', syncModelJsonFromControls));");
    html.AppendLine("    const presets = {");
    html.AppendLine("      internal: { audience: 'gemeente medewerker', layout: 'sidebar dashboard', style: 'professional operational', requirements: ['Gebruik een compacte interne werkinterface.', 'Toon status, filters, tabel, detailpaneel en primaire acties.'] },");
    html.AppendLine("      citizen: { audience: 'inwoner', layout: 'guided citizen portal', style: 'toegankelijk rustig inwonersportaal', requirements: ['Gebruik duidelijke taal voor inwoners.', 'Toon voortgang, hulptekst en bevestiging.'] },");
    html.AppendLine("      management: { audience: 'teamleider', layout: 'rapportage dashboard', style: 'management professional', requirements: ['Toon KPI\\'s, trends, status per team en exportactie.'] },");
    html.AppendLine("      casework: { audience: 'zaakbehandelaar', layout: 'casework detail overview', style: 'zaakgericht operationeel', requirements: ['Toon zaakstatus, documenten, tijdlijn, behandelaar en beslisacties.'] }");
    html.AppendLine("    };");
    html.AppendLine("    function applyPreset(key) {");
    html.AppendLine("      const preset = presets[key]; if (!preset) return;");
    html.AppendLine("      specAudienceInput.value = preset.audience;");
    html.AppendLine("      const currentRequirements = specRequirementsInput.value.split('\\n').map(item => item.trim()).filter(Boolean);");
    html.AppendLine("      specRequirementsInput.value = [...new Set([...currentRequirements, ...preset.requirements])].join('\\n');");
    html.AppendLine("      try { const cfg = JSON.parse(configJsonInput.value || '{}'); cfg.layout = preset.layout; cfg.style = preset.style; configJsonInput.value = JSON.stringify(cfg, null, 2); } catch {}");
    html.AppendLine("      document.querySelectorAll('[data-preset]').forEach(button => button.classList.toggle('active', button.dataset.preset === key));");
    html.AppendLine("      syncModelJsonFromControls();");
    html.AppendLine("    }");
    html.AppendLine("    document.querySelectorAll('[data-preset]').forEach(button => button.addEventListener('click', () => applyPreset(button.dataset.preset)));");
    html.AppendLine("    strictModeInput.addEventListener('change', syncModelJsonFromControls);");
    html.AppendLine("    saveTemplateButton.addEventListener('click', () => {");
    html.AppendLine("      syncModelJsonFromControls();");
    html.AppendLine("      localStorage.setItem('vismaCustomTemplate', JSON.stringify({ name: modelNameInput.value, model: modelJsonInput.value, config: configJsonInput.value }));");
    html.AppendLine("      selectedTemplate.textContent = 'Eigen template opgeslagen';");
    html.AppendLine("    });");
    html.AppendLine("    loadTemplateButton.addEventListener('click', () => {");
    html.AppendLine("      const saved = localStorage.getItem('vismaCustomTemplate');");
    html.AppendLine("      if (!saved) { selectedTemplate.textContent = 'Geen eigen template gevonden'; return; }");
    html.AppendLine("      const template = JSON.parse(saved);");
    html.AppendLine("      modelNameInput.value = template.name || 'EigenTemplate';");
    html.AppendLine("      modelJsonInput.value = template.model || '{}';");
    html.AppendLine("      configJsonInput.value = template.config || '{}';");
    html.AppendLine("      syncModelControlsFromJson();");
    html.AppendLine("      selectedTemplate.textContent = 'Eigen template geladen';");
    html.AppendLine("    });");
    html.AppendLine("    providerHealthButton.addEventListener('click', async () => {");
    html.AppendLine("      providerHealthResult.textContent = 'Provider wordt getest...';");
    html.AppendLine("      try {");
    html.AppendLine("        const response = await fetch('/api/provider-health', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ provider: providerInput.value || 'ollama', model: providerModelInput.value || 'llama3.2' }) });");
    html.AppendLine("        const result = await response.json();");
    html.AppendLine("        providerHealthResult.textContent = result.ok ? `OK ${result.model} (${result.elapsedMs} ms)` : `Niet OK: ${result.message}`;");
    html.AppendLine("      } catch (error) { providerHealthResult.textContent = 'Health-check mislukt'; }");
    html.AppendLine("    });");
    html.AppendLine("    providerBenchmarkButton.addEventListener('click', async () => {");
    html.AppendLine("      benchmarkResult.textContent = 'Benchmark draait...';");
    html.AppendLine("      try {");
    html.AppendLine("        const response = await fetch('/api/provider-benchmark', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ provider: providerInput.value || 'ollama', model: providerModelInput.value || 'llama3.2', models: benchmarkModelsInput.value || providerModelInput.value || 'llama3.2' }) });");
    html.AppendLine("        const results = await response.json();");
    html.AppendLine("        benchmarkResult.textContent = results.map(item => `${item.model}: ${item.ok ? 'OK' : 'fail'} ${item.elapsedMs}ms`).join(' | ');");
    html.AppendLine("      } catch { benchmarkResult.textContent = 'Benchmark mislukt'; }");
    html.AppendLine("    });");
    html.AppendLine("    const demoMetamodel = `Het gegevensmodel heeft de volgende entiteiten:");
    html.AppendLine("Vernietigingstaak");
    html.AppendLine("Gebruiker");
    html.AppendLine("Bron");
    html.AppendLine("");
    html.AppendLine("De entiteit Bron heeft attribuut Beschrijving met datatype text.");
    html.AppendLine("De entiteit Bron heeft attribuut Naam met datatype text.");
    html.AppendLine("De entiteit Gebruiker heeft attribuut Emailadres met datatype text.");
    html.AppendLine("De entiteit Gebruiker heeft attribuut Naam met datatype text.");
    html.AppendLine("De entiteit Vernietigingstaak heeft attribuut Aantekeningen met datatype text.");
    html.AppendLine("De entiteit Vernietigingstaak heeft attribuut Datum met datatype datum.");
    html.AppendLine("De entiteit Vernietigingstaak heeft attribuut Status met datatype text.");
    html.AppendLine("");
    html.AppendLine("Vernietigingstaak heeft exact één Gebruiker met de rol Behandelaar.");
    html.AppendLine("Vernietigingstaak heeft exact één Gebruiker met de rol Proceseigenaar.");
    html.AppendLine("Vernietigingstaak heeft exact één Gebruiker met de rol Archivaris.");
    html.AppendLine("Vernietigingstaken hebben nul of meer Bronnen.");
    html.AppendLine("Bron heeft exact één Vernietigingstaak.`;");
    html.AppendLine("    function parseMetamodel(text) {");
    html.AppendLine("      const lines = text.split(/\\r?\\n/).map(line => line.trim()).filter(Boolean);");
    html.AppendLine("      const entityNames = [];");
    html.AppendLine("      const entities = {};");
    html.AppendLine("      let readingEntities = false;");
    html.AppendLine("      for (const line of lines) {");
    html.AppendLine("        if (/entiteiten:/i.test(line)) { readingEntities = true; continue; }");
    html.AppendLine("        if (readingEntities && /^De entiteit/i.test(line)) readingEntities = false;");
    html.AppendLine("        if (readingEntities && !line.includes('heeft')) { entityNames.push(line); entities[line] = { name: line, fields: [], relationships: [] }; }");
    html.AppendLine("        const attr = line.match(/^De entiteit (.+?) heeft attribuut (.+?) met datatype (.+?)\\.?$/i);");
    html.AppendLine("        if (attr) { const name = attr[1]; entities[name] ||= { name, fields: [], relationships: [] }; entities[name].fields.push({ name: attr[2], type: attr[3].replace('datum','date') }); }");
    html.AppendLine("        const rel = line.match(/^(.+?) heeft exact één (.+?)(?: met de rol (.+?))?\\.?$/i) || line.match(/^(.+?) hebben nul of meer (.+?)\\.?$/i);");
    html.AppendLine("        if (rel) { const source = rel[1].replace(/en$/,'').trim(); const target = rel[2].trim(); const role = rel[3] || target; entities[source] ||= { name: source, fields: [], relationships: [] }; entities[source].relationships.push({ target, role, cardinality: /nul of meer/i.test(line) ? 'zero_or_more' : 'exactly_one' }); }");
    html.AppendLine("      }");
    html.AppendLine("      const primary = entityNames.find(name => /taak|zaak|aanvraag/i.test(name)) || entityNames[0] || 'Zaak';");
    html.AppendLine("      return { pageType: 'dashboard', domain: /Vernietiging/i.test(text) ? 'archiefbeheer' : 'gemeentelijke dienstverlening', audience: 'gemeente medewerker', primaryEntity: primary, goal: `Beheer en review ${primary} op basis van het metamodel`, entities: Object.values(entities), uiRequirements: ['Maak een professioneel operationeel dashboard', `Toon ${primary} als hoofdobject`, 'Gebruik KPI-kaarten, filters, tabel, detailpaneel en acties', 'Gebruik realistische Nederlandse voorbeelddata'], forbiddenOutput: ['Geen simpele entiteitenlijst', 'Geen loginpagina tenzij expliciet gevraagd'] };");
    html.AppendLine("    }");
    html.AppendLine("    function applyMetamodel(text) { const model = parseMetamodel(text); modelJsonInput.value = JSON.stringify(model, null, 2); configJsonInput.value = JSON.stringify({ theme: 'municipal', primaryColor: '#123b66', layout: 'sidebar dashboard', density: 'compact', style: 'demo-proof professional operational', language: 'nl' }, null, 2); syncModelControlsFromJson(); modelNameInput.value = `${pascalCase(model.primaryEntity)}Dashboard`; metamodelStatus.textContent = 'Metamodel omgezet naar PageSpec.'; }");
    html.AppendLine("    parseMetamodelButton.addEventListener('click', () => applyMetamodel(metamodelTextInput.value));");
    html.AppendLine("    demoModeButton.addEventListener('click', () => { metamodelTextInput.value = demoMetamodel; applyMetamodel(demoMetamodel); designPromptInput.value = 'Maak een demo-proof vernietigingstaken dashboard voor archiefbeheer met timeline, kwaliteitscontrole en export.'; selectedTemplate.textContent = 'Demo mode geladen'; });");
    html.AppendLine("    customModelNameInput.addEventListener('change', () => {");
    html.AppendLine("      modelNameInput.readOnly = !customModelNameInput.checked;");
    html.AppendLine("      if (!customModelNameInput.checked) syncModelName();");
    html.AppendLine("    });");
    html.AppendLine("    modelJsonInput.addEventListener('blur', syncModelControlsFromJson);");
    html.AppendLine("    document.querySelector('form[action=\"/submit\"]').addEventListener('submit', syncModelJsonFromControls);");
    html.AppendLine("    syncModelControlsFromJson();");
    html.AppendLine("    function renderAssistResult(result) {");
    html.AppendLine("      pendingAssistResult = result;");
    html.AppendLine("      const questions = Array.isArray(result.openQuestions) && result.openQuestions.length");
    html.AppendLine("        ? `<strong>Vragen om scherper te maken</strong><ul>${result.openQuestions.map(item => `<li>${escapeHtml(item)}</li>`).join('')}</ul>`");
    html.AppendLine("        : '';");
    html.AppendLine("      assistResult.style.display = 'block';");
    html.AppendLine("      const proposals = Array.isArray(result.proposals) && result.proposals.length ? result.proposals : [{ title: 'Aanbevolen voorstel', summary: 'Meest passend bij je beschrijving.', modelName: result.modelName, modelJson: result.modelJson, configJson: result.configJson }];");
    html.AppendLine("      const proposalHtml = `<div class=\"proposal-grid\">${proposals.map((proposal, index) => `<button class=\"proposal-card\" type=\"button\" data-proposal-index=\"${index}\"><strong>${escapeHtml(proposal.title || proposal.modelName || 'Voorstel')}</strong><span>${escapeHtml(proposal.summary || 'Klik om dit voorstel in de PageSpec editor te zetten.')}</span></button>`).join('')}</div>`;");
    html.AppendLine("      assistResult.innerHTML = `<strong>Voorstel DesignAgent</strong><p>${escapeHtml(result.replyMarkdown || '').replace(/\\n/g, '<br>')}</p>${questions}${proposalHtml}<div class=\"assist-actions\"><span>Kies eerst een voorstel hierboven of gebruik de aanbevolen variant.</span><div class=\"mini-actions\"><button id=\"apply_assist_button\" type=\"button\">Gebruik voorstel</button><button id=\"apply_start_assist_button\" type=\"button\">Gebruik en start workflow</button></div></div>`;");
    html.AppendLine("      pendingAssistResult.proposals = proposals;");
    html.AppendLine("      assistResult.querySelectorAll('[data-proposal-index]').forEach(button => button.addEventListener('click', () => applyProposal(Number(button.dataset.proposalIndex || 0))));");
    html.AppendLine("      document.getElementById('apply_assist_button').addEventListener('click', applyAssistResult);");
    html.AppendLine("      document.getElementById('apply_start_assist_button').addEventListener('click', applyAssistResultAndStart);");
    html.AppendLine("    }");
    html.AppendLine("    function applyProposal(index) {");
    html.AppendLine("      const proposal = pendingAssistResult?.proposals?.[index];");
    html.AppendLine("      if (!proposal) return;");
    html.AppendLine("      applyJsonProposal(proposal);");
    html.AppendLine("      assistStatus.textContent = `Voorstel toegepast: ${proposal.title || proposal.modelName || 'voorstel'}. Je kunt het nu nog aanpassen in de PageSpec editor.`;");
    html.AppendLine("    }");
    html.AppendLine("    function applyJsonProposal(result) {");
    html.AppendLine("      if (result.modelName) { modelNameInput.value = result.modelName; customModelNameInput.checked = true; modelNameInput.readOnly = false; }");
    html.AppendLine("      if (result.modelJson) modelJsonInput.value = result.modelJson;");
    html.AppendLine("      if (result.configJson) configJsonInput.value = result.configJson;");
    html.AppendLine("      syncModelControlsFromJson();");
    html.AppendLine("    }");
    html.AppendLine("    function applyAssistResult() {");
    html.AppendLine("      const result = pendingAssistResult;");
    html.AppendLine("      if (!result) return;");
    html.AppendLine("      applyJsonProposal(result.proposals?.[0] || result);");
    html.AppendLine("      assistStatus.textContent = 'Voorstel toegepast op Model JSON en Config JSON.';");
    html.AppendLine("    }");
    html.AppendLine("    function applyAssistResultAndStart() {");
    html.AppendLine("      applyAssistResult();");
    html.AppendLine("      syncModelJsonFromControls();");
    html.AppendLine("      assistStatus.textContent = 'Voorstel toegepast. Workflow wordt gestart...';");
    html.AppendLine("      document.querySelector('form[action=\"/submit\"]').requestSubmit();");
    html.AppendLine("    }");
    html.AppendLine("    designAssistButton.addEventListener('click', async () => {");
    html.AppendLine("      const prompt = designPromptInput.value.trim();");
    html.AppendLine("      if (!prompt) {");
    html.AppendLine("        assistStatus.textContent = 'Beschrijf eerst kort wat je wilt maken.';");
    html.AppendLine("        designPromptInput.focus();");
    html.AppendLine("        return;");
    html.AppendLine("      }");
    html.AppendLine("      designAssistButton.disabled = true;");
    html.AppendLine("      assistStatus.textContent = 'DesignAgent denkt mee...';");
    html.AppendLine("      try {");
    html.AppendLine("        const response = await fetch('/api/design-assist', {");
    html.AppendLine("          method: 'POST',");
    html.AppendLine("          headers: { 'Content-Type': 'application/json' },");
    html.AppendLine("          body: JSON.stringify({");
    html.AppendLine("            prompt,");
    html.AppendLine("            tenantId: document.querySelector('[name=\"tenant_id\"]').value,");
    html.AppendLine("            municipalityId: document.querySelector('[name=\"municipality_id\"]').value,");
    html.AppendLine("            pageType: pageTypeInput.value,");
    html.AppendLine("            domain: domainInput.value,");
    html.AppendLine("            primaryEntity: primaryEntityInput.value,");
    html.AppendLine("            currentModelJson: modelJsonInput.value,");
    html.AppendLine("            currentConfigJson: configJsonInput.value,");
    html.AppendLine("            provider: providerModelInput.value.trim() ? `${providerInput.value || 'ollama'}:${providerModelInput.value.trim()}` : (providerInput.value || 'ollama')");
    html.AppendLine("          })");
    html.AppendLine("        });");
    html.AppendLine("        if (!response.ok) throw new Error(`HTTP ${response.status}`);");
    html.AppendLine("        const result = await response.json();");
    html.AppendLine("        renderAssistResult(result);");
    html.AppendLine("        assistStatus.textContent = result.fallbackUsed ? 'Voorstel klaar. Klik Gebruik voorstel als JSON.' : `Voorstel klaar via ${result.provider || 'provider'}. Klik Gebruik voorstel als JSON.`;");
    html.AppendLine("      } catch (error) {");
    html.AppendLine("        assistStatus.textContent = 'DesignAgent kon nu geen voorstel maken.';");
    html.AppendLine("      } finally {");
    html.AppendLine("        designAssistButton.disabled = false;");
    html.AppendLine("      }");
    html.AppendLine("    });");
    html.AppendLine("    const templates = {");
    html.AppendLine("      'burger-dashboard': {");
    html.AppendLine("        name: 'BurgerDashboard',");
    html.AppendLine("        model: { pageType: 'dashboard', audience: 'gemeente medewerker', navigation: ['Dashboard', 'Burgers', 'Aanvragen', 'Rapportages'], entities: [{ name: 'Citizen', fields: ['id', 'naam', 'email', 'status', 'laatste contact'] }], widgets: ['open aanvragen', 'recente burgers', 'status overzicht', 'gemiddelde behandeltijd'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'sidebar dashboard', density: 'compact', style: 'clean professional' }");
    html.AppendLine("      },");
    html.AppendLine("      login: {");
    html.AppendLine("        name: 'MedewerkerLogin',");
    html.AppendLine("        model: { pageType: 'login', domain: 'toegangsbeheer', audience: 'gemeente medewerker', primaryEntity: 'MedewerkerLogin', goal: 'Laat medewerkers veilig inloggen op een gemeentelijke werkomgeving', fields: ['e-mailadres', 'wachtwoord'], actions: ['inloggen', 'wachtwoord vergeten', 'inloggen met organisatieaccount'], trustSignals: ['beveiligde omgeving', 'organisatieaccount ondersteund', 'toegankelijk en Nederlandstalig'], uiRequirements: ['Maak exact een loginpagina', 'Plaats een compact loginformulier centraal of rechts', 'Gebruik een professionele overheidsstijl', 'Toon privacy, toegankelijkheid en help als secundaire links'], forbiddenOutput: ['Geen dashboard', 'Geen KPI kaarten', 'Geen datatabel', 'Geen standaard foutmelding zichtbaar bij laden'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#b91c1c', secondaryColor: '#7f1d1d', layout: 'centered split login', density: 'comfortable', style: 'secure calm professional', visualRequirements: ['Rustige loginpagina met duidelijke focus', 'Geen dashboard-elementen', 'Geen tabel', 'Geen foutmelding standaard', 'Gebruik voldoende witruimte en goede contrasten'] }");
    html.AppendLine("      },");
    html.AppendLine("      'medewerkers-login': {");
    html.AppendLine("        name: 'MedewerkersLogin',");
    html.AppendLine("        model: { pageType: 'login', domain: 'toegangsbeheer', audience: 'gemeente medewerker', primaryEntity: 'MedewerkerLogin', fields: ['e-mail', 'wachtwoord'], actions: ['inloggen', 'wachtwoord vergeten', 'inloggen met organisatieaccount'], trustSignals: ['veilig portaal', 'gemeente omgeving'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'centered split login', style: 'secure calm professional', visualRequirements: ['Geen dashboard', 'Geen tabel', 'Toon geen foutmelding standaard'] }");
    html.AppendLine("      },");
    html.AppendLine("      'inwoners-login': {");
    html.AppendLine("        name: 'InwonersLogin',");
    html.AppendLine("        model: { pageType: 'login', domain: 'dienstverlening', audience: 'inwoner', primaryEntity: 'InwonerLogin', fields: ['e-mailadres', 'wachtwoord'], actions: ['inloggen', 'wachtwoord vergeten', 'inloggen met DigiD'], trustSignals: ['veilig portaal', 'privacy', 'toegankelijk'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#0e5a8a', layout: 'centered split login', style: 'rustig toegankelijk inwonersportaal', visualRequirements: ['Gebruik DigiD als secundaire actie', 'Geen foutmelding standaard'] }");
    html.AppendLine("      },");
    html.AppendLine("      vergunninghouders: {");
    html.AppendLine("        name: 'VergunninghoudersDashboard',");
    html.AppendLine("        model: { pageType: 'dashboard', domain: 'vergunningverlening', audience: 'gemeente medewerker', primaryEntity: 'Vergunninghouder', goal: 'Overzicht op vergunninghouders, actieve vergunningen, risico en verloopdata', filters: ['status', 'vergunningstype', 'wijk', 'risiconiveau'], tableColumns: ['vergunninghouder', 'vergunningstype', 'status', 'verloopdatum', 'risiconiveau', 'behandelaar'], widgets: ['actieve vergunningen', 'hoog risico', 'verloopt binnen 30 dagen', 'controles gepland'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'sidebar dashboard', density: 'compact', style: 'professional operational' }");
    html.AppendLine("      },");
    html.AppendLine("      vergunningaanvragen: {");
    html.AppendLine("        name: 'VergunningaanvraagDashboard',");
    html.AppendLine("        model: { pageType: 'dashboard', domain: 'vergunningverlening', audience: 'zaakbehandelaar', primaryEntity: 'Vergunningaanvraag', goal: 'Behandel open vergunningaanvragen en bewaak deadlines', filters: ['status', 'prioriteit', 'deadline', 'behandelaar'], tableColumns: ['zaaknummer', 'aanvrager', 'type aanvraag', 'status', 'deadline', 'behandelaar'], widgets: ['open aanvragen', 'urgent', 'deadline vandaag', 'afgerond deze week'], actions: ['nieuwe aanvraag', 'toewijzen', 'open detail'], sampleData: ['ZK-2026-1042 | Dakkapel plaatsen | In behandeling | 27-06-2026 | Fatima El Amrani', 'ZK-2026-1088 | Evenementenvergunning | Urgent | 25-06-2026 | Lars de Vries'], uiRequirements: ['Maak een operationeel dashboard', 'Toon KPI-kaarten bovenaan', 'Toon filters boven een brede datatabel', 'Gebruik realistische Nederlandse voorbeelddata', 'Maak status en urgentie visueel herkenbaar'], forbiddenOutput: ['Geen loginpagina', 'Geen formulier als hoofdscherm', 'Geen lege witte pagina'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#0e5a8a', secondaryColor: '#123b66', layout: 'sidebar dashboard', density: 'compact', style: 'professional operational', visualRequirements: ['Zakelijke overheidstijl', 'Compacte dashboardindeling', 'Duidelijke statusbadges', 'Geen marketing hero'] }");
    html.AppendLine("      },");
    html.AppendLine("      aanvragen: {");
    html.AppendLine("        name: 'ZaakOverzicht',");
    html.AppendLine("        model: { pageType: 'overview', domain: 'zaakafhandeling', audience: 'zaakbehandelaar', primaryEntity: 'Zaak', goal: 'Geef medewerkers snel overzicht en grip op lopende zaken', navigation: ['Alle zaken', 'Nieuw', 'In behandeling', 'Afgerond'], filters: ['status', 'prioriteit', 'datum', 'afdeling'], tableColumns: ['zaaknummer', 'aanvrager', 'type zaak', 'status', 'deadline', 'behandelaar'], actions: ['nieuwe zaak', 'filter toepassen', 'open zaak'], sampleData: ['ZK-2026-2110 | Verhuizing | Open | 26-06-2026 | Noa Bakker', 'ZK-2026-2094 | Subsidieaanvraag | Wacht op akkoord | 01-07-2026 | Sem Jansen'], uiRequirements: ['Maak een overzichtspagina met tabel als hoofdelement', 'Plaats filters direct boven de tabel', 'Toon statusbadges en duidelijke rijacties'], forbiddenOutput: ['Geen loginpagina', 'Geen KPI dashboard als hoofdscherm'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#0e5a8a', layout: 'data table overview', density: 'compact', style: 'operational professional', visualRequirements: ['Breed bruikbaar tabelscherm', 'Geen marketinglayout', 'Geen grote lege vlakken'] }");
    html.AppendLine("      },");
    html.AppendLine("      zaakdetail: {");
    html.AppendLine("        name: 'ZaakDetail',");
    html.AppendLine("        model: { pageType: 'detail', domain: 'zaakafhandeling', audience: 'zaakbehandelaar', primaryEntity: 'Zaak', goal: 'Laat een medewerker een zaak beoordelen, documenten controleren en acties uitvoeren', sections: ['samenvatting', 'status', 'aanvrager', 'documenten', 'tijdlijn', 'acties'], actions: ['status wijzigen', 'document toevoegen', 'notitie plaatsen'], sampleData: ['Zaak ZK-2026-2110 | Verhuizing doorgeven | In behandeling | Behandelaar: Noa Bakker'], uiRequirements: ['Maak een detailpagina, geen dashboard', 'Gebruik een duidelijke header met zaaknummer en status', 'Toon documentlijst en tijdlijn naast of onder de samenvatting', 'Maak primaire acties zichtbaar'], forbiddenOutput: ['Geen loginpagina', 'Geen KPI dashboard'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'detail page', density: 'comfortable', style: 'professional operational', visualRequirements: ['Duidelijke detailheader', 'Goed scanbare secties', 'Acties als knoppen rechtsboven of in actiebalk'] }");
    html.AppendLine("      },");
    html.AppendLine("      rapportage: {");
    html.AppendLine("        name: 'ManagementRapportage',");
    html.AppendLine("        model: { pageType: 'dashboard', domain: 'rapportage', audience: 'teamleider', primaryEntity: 'Rapportage', goal: 'Managementoverzicht met trends, KPI\\'s en werkvoorraad', widgets: ['afgehandeld deze maand', 'gemiddelde doorlooptijd', 'achterstanden', 'kwaliteitssignalen'], tableColumns: ['team', 'open', 'afgerond', 'doorlooptijd', 'achterstand'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'rapportage dashboard', density: 'comfortable', style: 'management professional' }");
    html.AppendLine("      },");
    html.AppendLine("      medewerkersportaal: {");
    html.AppendLine("        name: 'MedewerkersPortaal',");
    html.AppendLine("        model: { pageType: 'dashboard', domain: 'interne dienstverlening', audience: 'gemeente medewerker', primaryEntity: 'Werkvoorraad', goal: 'Geef medewerkers een startpunt met taken, berichten, aanvragen en snelle acties', widgets: ['mijn taken', 'open verzoeken', 'nieuwe berichten', 'urgent vandaag'], tableColumns: ['taak', 'type', 'status', 'deadline', 'eigenaar'], sampleData: ['Paspoortaanvraag | Open | Vandaag', 'Vergunningadvies | In behandeling | 27-06-2026', 'Documentreview | Wacht op akkoord | 28-06-2026'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'employee portal dashboard', density: 'compact', style: 'calm professional operational' }");
    html.AppendLine("      },");
    html.AppendLine("      inwonersportaal: {");
    html.AppendLine("        name: 'InwonersPortaal',");
    html.AppendLine("        model: { pageType: 'overview', domain: 'dienstverlening', audience: 'inwoner', primaryEntity: 'Aanvraag', goal: 'Laat inwoners hun aanvragen, status, berichten en acties zien', filters: ['status', 'type aanvraag'], tableColumns: ['aanvraag', 'status', 'laatste wijziging', 'actie'], sampleData: ['Verhuizing doorgeven | In behandeling | 23-06-2026', 'Uittreksel aanvragen | Afgerond | 20-06-2026'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#0e5a8a', layout: 'citizen portal overview', density: 'comfortable', style: 'clear accessible citizen friendly' }");
    html.AppendLine("      },");
    html.AppendLine("      documentbeheer: {");
    html.AppendLine("        name: 'DocumentbeheerOverzicht',");
    html.AppendLine("        model: { pageType: 'overview', domain: 'documentbeheer', audience: 'gemeente medewerker', primaryEntity: 'Document', goal: 'Beheer documenten, metadata, versies en bewaartermijnen', filters: ['documenttype', 'status', 'eigenaar', 'bewaartermijn'], tableColumns: ['document', 'type', 'status', 'versie', 'eigenaar', 'bewaartermijn'], sampleData: ['B&W besluit 2026-14 | Besluit | Definitief', 'Aanvraagformulier APV | Formulier | Concept'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'data table', density: 'compact', style: 'document management professional' }");
    html.AppendLine("      },");
    html.AppendLine("      archiefdashboard: {");
    html.AppendLine("        name: 'ArchiefDashboard',");
    html.AppendLine("        model: { pageType: 'dashboard', domain: 'archiefbeheer', audience: 'archivaris', primaryEntity: 'Archiefdossier', goal: 'Stuur op dossiers, vernietigingstaken, controles en achterstanden', widgets: ['te vernietigen dossiers', 'controle nodig', 'achterstand', 'afgerond deze maand'], tableColumns: ['dossier', 'status', 'bewaartermijn', 'eigenaar', 'actie'], sampleData: ['Dossier APV-2021-044 | Controle nodig | 7 jaar', 'Subsidiedossier 2019-12 | Te vernietigen | 5 jaar'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'sidebar dashboard', density: 'compact', style: 'archive professional operational' }");
    html.AppendLine("      },");
    html.AppendLine("      aanvraagformulier: {");
    html.AppendLine("        name: 'AanvraagFormulier',");
    html.AppendLine("        model: { pageType: 'form', domain: 'dienstverlening', audience: 'inwoner', primaryEntity: 'Aanvraag', goal: 'Laat een inwoner stap voor stap een aanvraag indienen met gegevens, bijlagen en controle', fields: ['naam', 'e-mail', 'adres', 'aanvraagtype', 'omschrijving', 'bijlage'], actions: ['concept opslaan', 'aanvraag controleren', 'aanvraag verzenden'], uiRequirements: ['Maak een geleid formulier', 'Toon secties voor persoonsgegevens, aanvraaggegevens, bijlagen en controle', 'Gebruik heldere validatiestates', 'Maak verzenden de primaire actie'], forbiddenOutput: ['Geen dashboard', 'Geen KPI kaarten', 'Geen datatabel als hoofdscherm', 'Geen loginpagina'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#0e5a8a', layout: 'guided form', density: 'comfortable', style: 'accessible clear form', visualRequirements: ['Toegankelijk formulier', 'Duidelijke labels', 'Rustige witruimte', 'Voortgang of stapstructuur zichtbaar'] }");
    html.AppendLine("      },");
    html.AppendLine("      melding: {");
    html.AppendLine("        name: 'MeldingOpenbareRuimte',");
    html.AppendLine("        model: { pageType: 'form', audience: 'inwoner', purpose: 'melding openbare ruimte indienen', fields: ['naam', 'e-mail', 'categorie', 'locatie', 'omschrijving', 'foto upload'], actions: ['melding indienen', 'concept opslaan'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', layout: 'guided form', style: 'accessible clear citizen friendly' }");
    html.AppendLine("      },");
    html.AppendLine("      vernietigingstaken: {");
    html.AppendLine("        name: 'VernietigingstakenDashboard',");
    html.AppendLine("        model: { pageType: 'dashboard', domain: 'archiefbeheer', audience: 'gemeente medewerker', goal: 'Beheer en review vernietigingstaken voor archiefbeheer', primaryEntity: 'Vernietigingstaak', entities: [{ name: 'Vernietigingstaak', fields: [{ name: 'Aantekeningen', type: 'text' }, { name: 'Datum', type: 'date' }, { name: 'Status', type: 'text' }], relationships: [{ target: 'Gebruiker', role: 'Behandelaar', cardinality: 'exactly_one' }, { target: 'Gebruiker', role: 'Proceseigenaar', cardinality: 'exactly_one' }, { target: 'Gebruiker', role: 'Archivaris', cardinality: 'exactly_one' }, { target: 'Bron', role: 'Bronnen', cardinality: 'zero_or_more' }] }, { name: 'Gebruiker', fields: [{ name: 'Emailadres', type: 'text' }, { name: 'Naam', type: 'text' }] }, { name: 'Bron', fields: [{ name: 'Naam', type: 'text' }, { name: 'Beschrijving', type: 'text' }], relationships: [{ target: 'Vernietigingstaak', cardinality: 'exactly_one' }] }], uiRequirements: ['Maak een operationeel dashboard, geen simpele entiteitenlijst', 'Toon Vernietigingstaak als hoofdobject', 'Maak KPI-kaarten voor Open, In behandeling, Wacht op akkoord en Afgerond', 'Maak een tabel met vernietigingstaken', 'Gebruik kolommen: Datum, Status, Behandelaar, Proceseigenaar, Archivaris en Aantal bronnen', 'Voeg filters toe voor Status, Datum en Behandelaar', 'Voeg een detailpaneel toe voor de geselecteerde vernietigingstaak', 'Toon in het detailpaneel de bronnen met Naam en Beschrijving', 'Voeg actieknoppen toe zoals Nieuwe taak, Review taak en Markeer als afgerond', 'Gebruik realistische voorbeelddata in het Nederlands'] },");
    html.AppendLine("        config: { theme: 'municipal', primaryColor: '#123b66', secondaryColor: '#0e5a8a', layout: 'sidebar dashboard', style: 'professional operational', density: 'compact', language: 'nl', accessibility: 'WCAG friendly', visualRequirements: ['Gebruik een zakelijke overheidstijl', 'Gebruik een sidebar of topnavigatie', 'Gebruik duidelijke statusbadges', 'Gebruik kaarten voor KPI\\'s', 'Gebruik een overzichtelijke datatabel', 'Gebruik geen marketing hero layout', 'Zorg dat het scherm voelt als een intern werksysteem voor medewerkers'] }");
    html.AppendLine("      }");
    html.AppendLine("    };");
    html.AppendLine("    function setActiveTemplate(button) {");
    html.AppendLine("      document.querySelectorAll('[data-template]').forEach(item => item.classList.remove('active'));");
    html.AppendLine("      button.classList.add('active');");
    html.AppendLine("      const title = button.querySelector('strong')?.textContent || 'Template';");
    html.AppendLine("      selectedTemplate.textContent = `${title} geselecteerd`;");
    html.AppendLine("    }");
    html.AppendLine("    document.querySelectorAll('[data-template]').forEach(button => {");
    html.AppendLine("      button.addEventListener('click', () => {");
    html.AppendLine("        const template = templates[button.dataset.template];");
    html.AppendLine("        modelNameInput.value = template.name;");
    html.AppendLine("        document.getElementById('model_json').value = JSON.stringify(template.model, null, 2);");
    html.AppendLine("        document.getElementById('config_json').value = JSON.stringify(template.config, null, 2);");
    html.AppendLine("        syncModelControlsFromJson();");
    html.AppendLine("        setActiveTemplate(button);");
    html.AppendLine("      });");
    html.AppendLine("    });");
    html.AppendLine("    const defaultTemplateButton = document.querySelector('[data-template=\"vernietigingstaken\"]');");
    html.AppendLine("    if (defaultTemplateButton) setActiveTemplate(defaultTemplateButton);");
    html.AppendLine("    function escapeHtml(value) {");
    html.AppendLine("      return String(value ?? '').replace(/[&<>'\"]/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', \"'\": '&#39;', '\"': '&quot;' }[char]));");
    html.AppendLine("    }");
    html.AppendLine("    function renderWorkflows(workflows) {");
    html.AppendLine("      const hideDone = hideCompletedInput.checked;");
    html.AppendLine("      const visible = hideDone ? workflows.filter(workflow => !['completed', 'approved'].includes(String(workflow.status || '').toLowerCase())) : workflows;");
    html.AppendLine("      rows.innerHTML = visible.map(workflow => {");
    html.AppendLine("        const status = escapeHtml(workflow.status);");
    html.AppendLine("        const shortId = escapeHtml(workflow.workflowId).slice(0, 8);");
    html.AppendLine("        const municipality = escapeHtml(workflow.municipalityId).replace(/^gemeente-/, '');");
    html.AppendLine("        const modelName = escapeHtml(workflow.modelName);");
    html.AppendLine("        const version = escapeHtml(workflow.version || '-');");
    html.AppendLine("        const quality = escapeHtml(workflow.quality || 'wacht');");
    html.AppendLine("        const qualityClass = escapeHtml(workflow.qualityClass || 'wait');");
    html.AppendLine("        return `<tr><td><a class=\"id-link\" href=\"/workflow/${encodeURIComponent(workflow.workflowId)}\" title=\"${escapeHtml(workflow.workflowId)}\"><code>${shortId}</code></a></td><td title=\"${modelName}\">${modelName}</td><td title=\"${escapeHtml(workflow.municipalityId)}\">${municipality}</td><td><span class=\"status status-${status}\">${status}</span></td><td>${version}</td><td><span class=\"quality quality-${qualityClass}\">${quality}</span></td><td title=\"${escapeHtml(workflow.currentStep)}\">${escapeHtml(workflow.currentStep)}</td></tr>`;");
    html.AppendLine("      }).join('');");
    html.AppendLine("      if (!visible.length) rows.innerHTML = '<tr><td colspan=\"7\">Geen workflows zichtbaar met deze filter.</td></tr>'; ");
    html.AppendLine("    }");
    html.AppendLine("    async function refreshWorkflows() {");
    html.AppendLine("      try {");
    html.AppendLine("        const response = await fetch('/api/workflows', { cache: 'no-store' });");
    html.AppendLine("        if (!response.ok) throw new Error(`HTTP ${response.status}`);");
    html.AppendLine("        renderWorkflows(await response.json());");
    html.AppendLine("        liveStatus.textContent = `Live bijgewerkt om ${new Date().toLocaleTimeString()}`;");
    html.AppendLine("      } catch (error) {");
    html.AppendLine("        liveStatus.textContent = 'Live status tijdelijk niet bereikbaar';");
    html.AppendLine("      }");
    html.AppendLine("    }");
    html.AppendLine("    refreshWorkflows();");
    html.AppendLine("    hideCompletedInput.checked = localStorage.getItem('vismaHideCompleted') === 'true';");
    html.AppendLine("    hideCompletedInput.addEventListener('change', () => { localStorage.setItem('vismaHideCompleted', hideCompletedInput.checked ? 'true' : 'false'); refreshWorkflows(); });");
    html.AppendLine("    setInterval(refreshWorkflows, 1000);");
    html.AppendLine("  </script>");
    html.AppendLine("</body>");
    html.AppendLine("</html>");
    return html.ToString();
}

static object BuildWorkflowListItem(WorkflowSnapshot workflow, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var version = artifacts.Count(artifact => artifact.ArtifactType == "web-page-version");
    var quality = BuildWorkflowQualityLabel(workflow, artifacts);
    return new
    {
        workflow.WorkflowId,
        workflow.ModelName,
        workflow.MunicipalityId,
        workflow.Status,
        workflow.CurrentStep,
        workflow.UpdatedAtUtc,
        Version = version == 0 ? "-" : $"v{version}",
        Quality = quality.Label,
        QualityClass = quality.CssClass
    };
}

static string BuildWorkflowRows(IEnumerable<object> workflowItems)
{
    return string.Join(Environment.NewLine, workflowItems.Select(item =>
    {
        var json = JsonSerializer.SerializeToElement(item);
        var workflowId = json.GetProperty("WorkflowId").GetString() ?? json.GetProperty("workflowId").GetString() ?? string.Empty;
        var modelName = json.GetProperty("ModelName").GetString() ?? json.GetProperty("modelName").GetString() ?? string.Empty;
        var municipalityId = json.GetProperty("MunicipalityId").GetString() ?? json.GetProperty("municipalityId").GetString() ?? string.Empty;
        var status = json.GetProperty("Status").GetString() ?? json.GetProperty("status").GetString() ?? string.Empty;
        var currentStep = json.GetProperty("CurrentStep").GetString() ?? json.GetProperty("currentStep").GetString() ?? string.Empty;
        var version = json.GetProperty("Version").GetString() ?? json.GetProperty("version").GetString() ?? "-";
        var quality = json.GetProperty("Quality").GetString() ?? json.GetProperty("quality").GetString() ?? "wacht";
        var qualityClass = json.GetProperty("QualityClass").GetString() ?? json.GetProperty("qualityClass").GetString() ?? "wait";
        return $"<tr><td><a class=\"id-link\" href=\"/workflow/{Html(workflowId)}\"><code>{Html(ShortId(workflowId))}</code></a></td><td title=\"{Html(modelName)}\">{Html(modelName)}</td><td title=\"{Html(municipalityId)}\">{Html(ShortMunicipality(municipalityId))}</td><td><span class=\"status status-{Html(status)}\">{Html(status)}</span></td><td>{Html(version)}</td><td><span class=\"quality quality-{Html(qualityClass)}\">{Html(quality)}</span></td><td title=\"{Html(currentStep)}\">{Html(currentStep)}</td></tr>";
    }));
}

static (string Label, string CssClass) BuildWorkflowQualityLabel(WorkflowSnapshot workflow, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var contractArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("page-contract-check.json", StringComparison.OrdinalIgnoreCase)
        || item.ArtifactType.Equals("page-contract-check", StringComparison.OrdinalIgnoreCase));
    var testArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("test-report.md", StringComparison.OrdinalIgnoreCase));
    var contract = ReadContractCheckFacts(contractArtifact);
    var tester = ReadTestResult(testArtifact);

    if (contract.Passed == false)
    {
        return ("contract", "warn");
    }

    if (tester.Equals("FAILED", StringComparison.OrdinalIgnoreCase))
    {
        return ("test", "warn");
    }

    if (contract.Passed == true && tester.Equals("PASSED", StringComparison.OrdinalIgnoreCase))
    {
        return ("ok", "ok");
    }

    if (workflow.Status is WorkflowStatuses.Completed or WorkflowStatuses.Approved or WorkflowStatuses.Tested)
    {
        return ("ok?", "ok");
    }

    return ("wacht", "wait");
}

static string BuildDemoPage()
{
    return """
        <!doctype html>
        <html lang="nl">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>Visma Circle PoC Demo</title>
          <style>
            :root { --bg:#eef2f6; --panel:#fff; --ink:#182231; --muted:#607083; --line:#d9e1ea; --primary:#123b66; }
            * { box-sizing: border-box; }
            body { margin:0; font-family:Arial,sans-serif; background:var(--bg); color:var(--ink); }
            main { max-width: 1040px; margin: 0 auto; padding: 28px; }
            .hero, .step { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:18px; box-shadow:0 10px 24px rgba(20,32,48,.07); }
            .hero { margin-bottom:16px; }
            h1, h2 { margin:0; }
            p { color:var(--muted); line-height:1.5; }
            .steps { display:grid; gap:12px; }
            .step { display:grid; grid-template-columns: 44px minmax(0,1fr); gap:12px; align-items:start; }
            .nr { width:36px; height:36px; border-radius:999px; background:var(--primary); color:white; display:grid; place-items:center; font-weight:800; }
            a.button { display:inline-block; margin-top:10px; background:var(--primary); color:white; border-radius:6px; padding:10px 13px; text-decoration:none; font-weight:800; }
          </style>
        </head>
        <body>
          <main>
            <section class="hero">
              <h1>Demo flow - Visma Circle AI Ontwikkelplatform</h1>
              <p>Gebruik deze pagina als presentatiescript. Open de app, laad het vernietigingstaken-metamodel, genereer een pagina en toon daarna kwaliteit, timeline, versies en export.</p>
              <a class="button" href="/">Open PoC en laad demo</a>
            </section>
            <section class="steps">
              <article class="step"><div class="nr">1</div><div><h2>Laad demo</h2><p>Klik op de startpagina op <strong>Laad demo vernietigingstaken</strong>. De metamodeltekst wordt omgezet naar PageSpec en JSON.</p></div></article>
              <article class="step"><div class="nr">2</div><div><h2>Spar of start</h2><p>Gebruik eventueel DesignAgent voor varianten, kies een voorstel en start daarna de workflow.</p></div></article>
              <article class="step"><div class="nr">3</div><div><h2>Bekijk workflow</h2><p>Open de workflowrij en toon Preview, Kwaliteit, Timeline, Prompts en Artifacts.</p></div></article>
              <article class="step"><div class="nr">4</div><div><h2>Vergelijk versies</h2><p>Gebruik regenerate met feedback en vergelijk v1/v2 in de tab Versies. Markeer de beste versie.</p></div></article>
              <article class="step"><div class="nr">5</div><div><h2>Export</h2><p>Download de zip met HTML, PageSpec, testreport, timeline en projectstructuur.</p></div></article>
            </section>
          </main>
        </body>
        </html>
        """;
}

static string BuildWorkflowReviewPage(WorkflowSnapshot workflow, IReadOnlyList<ArtifactSnapshot> artifacts, IReadOnlyList<AuditLogSnapshot> audits)
{
    var htmlArtifact = artifacts.LastOrDefault(item => item.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase));
    var pageSpecArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("page-spec.json", StringComparison.OrdinalIgnoreCase));
    var testReportArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("test-report.md", StringComparison.OrdinalIgnoreCase));
    var visualCheckArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("visual-check.json", StringComparison.OrdinalIgnoreCase));
    var scmExportArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("scm-export.json", StringComparison.OrdinalIgnoreCase));
    var contractCheckArtifact = artifacts.LastOrDefault(item => item.FileName.Equals("page-contract-check.json", StringComparison.OrdinalIgnoreCase)
        || item.ArtifactType.Equals("page-contract-check", StringComparison.OrdinalIgnoreCase));
    var promptArtifacts = artifacts
        .Where(item => item.FileName.Contains("prompt", StringComparison.OrdinalIgnoreCase) || item.ArtifactType.Contains("prompt", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    var versionArtifacts = artifacts
        .Where(item => item.ArtifactType == "web-page-version")
        .ToArray();
    var validationErrors = ExtractValidationErrors(testReportArtifact, workflow.LastError);
    var contractErrors = ExtractContractErrors(contractCheckArtifact);
    var textArtifacts = artifacts
        .Where(item => !item.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    var html = new StringBuilder();
    html.AppendLine("<!doctype html>");
    html.AppendLine("<html lang=\"nl\">");
    html.AppendLine("<head>");
    html.AppendLine("  <meta charset=\"utf-8\" />");
    html.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
    html.AppendLine($"  <title>Review {Html(workflow.ModelName)}</title>");
    html.AppendLine("  <style>");
    html.AppendLine("    :root { --bg: #eef2f6; --panel: #fff; --ink: #182231; --muted: #607083; --line: #d9e1ea; --primary: #123b66; --ok: #146c3e; --warn: #8a5a00; --bad: #a83232; }");
    html.AppendLine("    * { box-sizing: border-box; }");
    html.AppendLine("    body { margin: 0; font-family: Arial, sans-serif; background: var(--bg); color: var(--ink); }");
    html.AppendLine("    .shell { max-width: 1320px; margin: 0 auto; padding: 24px; }");
    html.AppendLine("    .top { display: flex; justify-content: space-between; align-items: end; gap: 18px; margin-bottom: 18px; padding-bottom: 18px; border-bottom: 1px solid var(--line); }");
    html.AppendLine("    h1, h2, h3 { margin: 0; letter-spacing: 0; }");
    html.AppendLine("    h1 { font-size: 1.6rem; } h2 { font-size: 1.05rem; } h3 { font-size: 0.95rem; }");
    html.AppendLine("    .muted { color: var(--muted); margin: 6px 0 0; }");
    html.AppendLine("    .back { display: inline-block; color: var(--primary); font-weight: 700; text-decoration: none; margin-bottom: 12px; }");
    html.AppendLine("    .grid { display: grid; grid-template-columns: minmax(540px, 1.35fr) minmax(340px, 0.65fr); gap: 18px; align-items: start; }");
    html.AppendLine("    .card { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 16px; box-shadow: 0 10px 24px rgba(20,32,48,.07); }");
    html.AppendLine("    .status { display: inline-block; border-radius: 999px; padding: .3rem .7rem; font-weight: 700; font-size: .82rem; background: #eef3f8; color: #304050; }");
    html.AppendLine("    .status-completed, .status-tested, .status-approved { background: #e6f6ed; color: var(--ok); }");
    html.AppendLine("    .status-failed, .status-needs_review, .status-rejected { background: #fdecec; color: var(--bad); }");
    html.AppendLine("    .status-received, .status-planned, .status-code_generated, .status-regenerating { background: #fff4d8; color: var(--warn); }");
    html.AppendLine("    .facts { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; margin-top: 14px; }");
    html.AppendLine("    .fact { border: 1px solid var(--line); border-radius: 8px; padding: 10px; background: #f8fbfe; }");
    html.AppendLine("    .fact span { display: block; color: var(--muted); font-size: .78rem; margin-bottom: 4px; }");
    html.AppendLine("    .review-alert { margin-top: 14px; border: 1px solid #f1c9c9; border-left: 4px solid var(--bad); border-radius: 8px; padding: 12px; background: #fff7f7; }");
    html.AppendLine("    .review-alert ul { margin: 10px 0 12px 18px; padding: 0; color: #5e2f35; }");
    html.AppendLine("    .regen-banner { display: none; margin: 12px 0; border: 1px solid #cbd7e5; border-left: 4px solid var(--primary); border-radius: 8px; padding: 10px 12px; background: #f8fbfe; color: #25364a; font-weight: 700; }");
    html.AppendLine("    .spec-summary { margin-top: 14px; border: 1px solid var(--line); border-radius: 8px; padding: 12px; background: #fbfdff; }");
    html.AppendLine("    .lock-banner { display: inline-flex; align-items: center; gap: 8px; border-radius: 999px; padding: 6px 10px; background: #e9f3fb; color: var(--primary); font-size: .78rem; font-weight: 800; margin-top: 8px; }");
    html.AppendLine("    .spec-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; margin-top: 10px; }");
    html.AppendLine("    .spec-item { border: 1px solid var(--line); border-radius: 8px; padding: 9px; background: white; overflow-wrap: anywhere; }");
    html.AppendLine("    .spec-item span { display: block; color: var(--muted); font-size: .76rem; font-weight: 700; margin-bottom: 4px; text-transform: uppercase; }");
    html.AppendLine("    .spec-list { margin: 10px 0 0 18px; padding: 0; color: #34465c; }");
    html.AppendLine("    .preview { width: 100%; height: 720px; border: 1px solid var(--line); border-radius: 8px; background: white; }");
    html.AppendLine("    .tabs { display: flex; gap: 8px; flex-wrap: wrap; margin: 14px 0; border-bottom: 1px solid var(--line); padding-bottom: 10px; }");
    html.AppendLine("    .tab-button { min-height: 0; padding: 8px 10px; border: 1px solid #cbd7e5; border-radius: 999px; background: #eef3f8; color: #2e4055; }");
    html.AppendLine("    .tab-button.active { background: var(--primary); color: white; border-color: var(--primary); }");
    html.AppendLine("    .tab-panel { display: none; }");
    html.AppendLine("    .tab-panel.active { display: block; }");
    html.AppendLine("    .artifact { border: 1px solid var(--line); border-radius: 8px; margin-top: 12px; overflow: hidden; }");
    html.AppendLine("    .artifact-head { display: flex; justify-content: space-between; align-items: center; gap: 10px; padding: 10px 12px; background: #f7f9fc; border-bottom: 1px solid var(--line); }");
    html.AppendLine("    .artifact-meta { color: var(--muted); font-size: .78rem; margin-top: 3px; }");
    html.AppendLine("    .artifact-preview { padding: 12px; background: #fbfdff; }");
    html.AppendLine("    .artifact-preview h1, .artifact-preview h2, .artifact-preview h3 { margin: 10px 0 6px; }");
    html.AppendLine("    .artifact-preview ul { margin: 8px 0 8px 20px; padding: 0; }");
    html.AppendLine("    details.source { border-top: 1px solid var(--line); }");
    html.AppendLine("    details.source summary { cursor: pointer; padding: 10px 12px; font-weight: 700; background: #f7f9fc; }");
    html.AppendLine("    .timeline { display: grid; gap: 8px; margin-top: 12px; }");
    html.AppendLine("    .timeline-item { border-left: 4px solid var(--primary); background: #f8fbfe; border-radius: 6px; padding: 9px 10px; }");
    html.AppendLine("    .timeline-item strong { display: block; }");
    html.AppendLine("    .check-list { display: grid; gap: 8px; margin-top: 12px; }");
    html.AppendLine("    .check-row { display: flex; justify-content: space-between; gap: 12px; border: 1px solid var(--line); border-radius: 8px; padding: 10px; background: #fbfdff; }");
    html.AppendLine("    .check-row.ok strong { color: var(--ok); } .check-row.warn strong { color: var(--bad); }");
    html.AppendLine("    .visual-grid { display: grid; grid-template-columns: minmax(0, 1fr) 380px; gap: 12px; align-items: start; }");
    html.AppendLine("    .visual-grid iframe { width: 100%; height: 560px; border: 1px solid var(--line); border-radius: 8px; background: white; }");
    html.AppendLine("    .visual-grid .mobile-frame { max-width: 380px; height: 680px; }");
    html.AppendLine("    .agent-grid { display: grid; gap: 10px; }");
    html.AppendLine("    .agent-card { border: 1px solid var(--line); border-radius: 8px; padding: 12px; background: #fbfdff; }");
    html.AppendLine("    .agent-card h3 { display: flex; justify-content: space-between; gap: 10px; }");
    html.AppendLine("    .toolbar-links { display: flex; gap: 10px; flex-wrap: wrap; align-items: center; justify-content: flex-end; }");
    html.AppendLine("    .download { display: inline-block; border-radius: 6px; padding: 10px 13px; background: var(--primary); color: white; font-weight: 700; text-decoration: none; }");
    html.AppendLine("    .compare-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; margin-bottom: 14px; }");
    html.AppendLine("    .compare-grid iframe { width: 100%; height: 520px; border: 1px solid var(--line); border-radius: 8px; background: white; }");
    html.AppendLine("    .version-insights { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; margin-bottom: 14px; }");
    html.AppendLine("    .version-insights div { border: 1px solid var(--line); border-radius: 8px; padding: 10px; background: #fbfdff; }");
    html.AppendLine("    .version-insights span { display: block; color: var(--muted); font-size: .76rem; font-weight: 700; margin-bottom: 4px; text-transform: uppercase; }");
    html.AppendLine("    .quality-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; margin-bottom: 14px; }");
    html.AppendLine("    .quality-card { border: 1px solid var(--line); border-radius: 8px; padding: 12px; background: #fbfdff; }");
    html.AppendLine("    .quality-card strong { display: block; margin-top: 4px; font-size: 1rem; }");
    html.AppendLine("    .quality-card span { display: block; color: var(--muted); font-size: .76rem; font-weight: 700; text-transform: uppercase; }");
    html.AppendLine("    .quality-card.ok { border-left: 4px solid var(--ok); } .quality-card.warn { border-left: 4px solid var(--bad); } .quality-card.wait { border-left: 4px solid var(--warn); }");
    html.AppendLine("    .repair-box { border: 1px solid #cbd7e5; border-left: 4px solid var(--primary); border-radius: 8px; background: #f8fbfe; padding: 12px; margin: 12px 0; }");
    html.AppendLine("    .repair-box ul { margin: 8px 0 12px 18px; padding: 0; color: #34465c; }");
    html.AppendLine("    .inline-form { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; }");
    html.AppendLine("    .inline-form input[type='text'] { flex: 1 1 260px; border: 1px solid #bdcad8; border-radius: 6px; padding: 9px 10px; font: inherit; }");
    html.AppendLine("    .diff-list { margin: 0 0 14px 18px; padding: 0; color: #34465c; }");
    html.AppendLine("    .review-actions { margin-top: 14px; border: 1px solid var(--line); border-radius: 8px; padding: 12px; background: #fbfdff; }");
    html.AppendLine("    .review-actions form { margin: 0; }");
    html.AppendLine("    .review-actions textarea { width: 100%; min-height: 92px; margin: 8px 0 10px; border: 1px solid #bdcad8; border-radius: 6px; padding: 10px; font: inherit; resize: vertical; }");
    html.AppendLine("    .quick-feedback { display: flex; flex-wrap: wrap; gap: 7px; margin: 10px 0 2px; }");
    html.AppendLine("    .quick-feedback button { min-height: 0; padding: 7px 9px; border: 1px solid #cbd7e5; border-radius: 999px; background: #eef3f8; color: #2e4055; font-size: .78rem; }");
    html.AppendLine("    .quick-feedback button:hover { background: #dceafa; }");
    html.AppendLine("    .feedback-checklist { display: grid; grid-template-columns: 1fr 1fr; gap: 7px; margin: 10px 0; }");
    html.AppendLine("    .feedback-checklist label { display: flex; align-items: center; gap: 7px; border: 1px solid var(--line); border-radius: 8px; padding: 8px; background: white; color: #34465c; font-size: .82rem; }");
    html.AppendLine("    .feedback-checklist input { width: auto; }");
    html.AppendLine("    .review-buttons { display: flex; gap: 8px; flex-wrap: wrap; }");
    html.AppendLine("    button { border: 0; border-radius: 6px; padding: 10px 13px; font-weight: 700; cursor: pointer; }");
    html.AppendLine("    .approve { background: #146c3e; color: white; }");
    html.AppendLine("    .reject { background: #a83232; color: white; }");
    html.AppendLine("    .regenerate { background: #123b66; color: white; }");
    html.AppendLine("    pre { margin: 0; padding: 12px; max-height: 260px; overflow: auto; white-space: pre-wrap; font: 0.86rem Consolas, 'Courier New', monospace; background: #fbfdff; }");
    html.AppendLine("    .open-link { color: var(--primary); font-weight: 700; text-decoration: none; }");
    html.AppendLine("    .empty { color: var(--muted); padding: 20px; border: 1px dashed var(--line); border-radius: 8px; background: #fbfdff; }");
    html.AppendLine("    @media (max-width: 980px) { .shell { padding: 16px; } .grid, .quality-grid, .compare-grid, .version-insights { grid-template-columns: 1fr; } .top { align-items: start; flex-direction: column; } .preview { height: 560px; } }");
    html.AppendLine("  </style>");
    html.AppendLine("</head>");
    html.AppendLine("<body>");
    html.AppendLine("  <main class=\"shell\">");
    html.AppendLine("    <a class=\"back\" href=\"/\">Terug naar workflows</a>");
    html.AppendLine("    <header class=\"top\">");
    html.AppendLine("      <div>");
    html.AppendLine($"        <h1>{Html(workflow.ModelName)} review</h1>");
    html.AppendLine($"        <p class=\"muted\"><code>{Html(workflow.WorkflowId)}</code></p>");
    html.AppendLine("      </div>");
    html.AppendLine("      <div class=\"toolbar-links\">");
    html.AppendLine($"        <a class=\"download\" href=\"/workflow/{Html(workflow.WorkflowId)}/export.zip\">Download zip</a>");
    html.AppendLine($"        <a class=\"download\" href=\"/workflow/{Html(workflow.WorkflowId)}/report.md\" target=\"_blank\">Eindrapport</a>");
    html.AppendLine($"      <span class=\"status status-{Html(workflow.Status)}\">{Html(workflow.Status)} / {Html(workflow.CurrentStep)}</span>");
    html.AppendLine("      </div>");
    html.AppendLine("    </header>");
    html.AppendLine("    <section class=\"grid\">");
    html.AppendLine("      <div class=\"card\">");
    html.AppendLine("        <h2>Gegenereerde pagina</h2>");
    html.AppendLine("        <p class=\"muted\">Bekijk hier direct wat de agent heeft gemaakt.</p>");
    html.AppendLine("        <div id=\"regenerate-status\" class=\"regen-banner\"></div>");
    html.AppendLine("        <div class=\"tabs\" role=\"tablist\">");
    html.AppendLine("          <button class=\"tab-button active\" type=\"button\" data-tab=\"preview\">Preview</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"html\">HTML</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"quality\">Kwaliteit</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"visual\">Visual check</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"timeline\">Timeline</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"agents\">Agents</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"versions\">Versies</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"scm\">Git / SCM</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"prompts\">Prompts</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"sharecheck\">Deelcheck</button>");
    html.AppendLine("          <button class=\"tab-button\" type=\"button\" data-tab=\"artifacts\">Artifacts</button>");
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel active\" data-tab-panel=\"preview\">");
    if (htmlArtifact is null)
    {
        html.AppendLine("        <div class=\"empty\">Er is nog geen HTML-pagina gegenereerd voor deze workflow.</div>");
    }
    else
    {
        var previewVersion = Uri.EscapeDataString(workflow.UpdatedAtUtc.ToUnixTimeMilliseconds().ToString());
        html.AppendLine($"        <p><a class=\"open-link\" href=\"/artifact/{Html(htmlArtifact.ArtifactId)}/raw?v={previewVersion}\" target=\"_blank\">Open in nieuw tabblad</a></p>");
        html.AppendLine($"        <iframe class=\"preview\" src=\"/artifact/{Html(htmlArtifact.ArtifactId)}/raw?v={previewVersion}\" title=\"Preview van {Html(htmlArtifact.FileName)}\"></iframe>");
    }
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"html\">");
    if (htmlArtifact is not null && File.Exists(htmlArtifact.ArtifactPath))
    {
        html.AppendLine($"          <pre>{Html(File.ReadAllText(htmlArtifact.ArtifactPath))}</pre>");
    }
    else
    {
        html.AppendLine("          <div class=\"empty\">Nog geen HTML artifact.</div>");
    }
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"quality\">");
    html.AppendLine(BuildQualityOverviewHtml(workflow, pageSpecArtifact, contractCheckArtifact, testReportArtifact, visualCheckArtifact, htmlArtifact));
    if (testReportArtifact is not null && File.Exists(testReportArtifact.ArtifactPath))
    {
        html.AppendLine("          <h3>Ruw TesterAgent rapport</h3>");
        html.AppendLine($"          <pre>{Html(File.ReadAllText(testReportArtifact.ArtifactPath))}</pre>");
    }
    else
    {
        html.AppendLine("          <div class=\"empty\">Nog geen test- of kwaliteitsrapport.</div>");
    }
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"visual\">");
    html.AppendLine(BuildVisualCheckHtml(htmlArtifact, visualCheckArtifact, testReportArtifact));
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"timeline\">");
    html.AppendLine(BuildTimelineHtml(audits, artifacts));
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"agents\">");
    html.AppendLine(BuildAgentDetailsHtml(audits, artifacts));
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"versions\">");
    if (versionArtifacts.Length == 0)
    {
        html.AppendLine("          <div class=\"empty\">Nog geen extra versies. Elke regenerate krijgt vanaf nu een v1/v2/v3 artifact.</div>");
    }
    else
    {
        html.AppendLine(BuildVersionComparisonHtml(versionArtifacts));
        var latestVersions = versionArtifacts.TakeLast(2).ToArray();
        if (latestVersions.Length == 2)
        {
            html.AppendLine("          <div class=\"compare-grid\">");
            foreach (var artifact in latestVersions)
            {
                html.AppendLine($"            <div><h3>{Html(artifact.FileName)}</h3><iframe src=\"/artifact/{Html(artifact.ArtifactId)}/raw\" title=\"{Html(artifact.FileName)}\"></iframe></div>");
            }
            html.AppendLine("          </div>");
        }

        foreach (var artifact in versionArtifacts)
        {
            html.AppendLine("          <div class=\"artifact\">");
            html.AppendLine($"            <div class=\"artifact-head\"><h3>{Html(artifact.FileName)}</h3><div class=\"toolbar-links\"><a class=\"open-link\" href=\"/artifact/{Html(artifact.ArtifactId)}/raw\" target=\"_blank\">Open versie</a><form method=\"post\" action=\"/workflow/{Html(workflow.WorkflowId)}/best-version\"><input type=\"hidden\" name=\"artifact_id\" value=\"{Html(artifact.ArtifactId)}\" /><button type=\"submit\">Gebruik als huidige versie</button></form></div></div>");
            html.AppendLine("            <div class=\"artifact-preview\">");
            html.AppendLine($"              <form class=\"inline-form\" method=\"post\" action=\"/workflow/{Html(workflow.WorkflowId)}/regenerate\">");
            html.AppendLine($"                <input type=\"hidden\" name=\"base_artifact_id\" value=\"{Html(artifact.ArtifactId)}\" />");
            html.AppendLine("                <input type=\"text\" name=\"feedback\" value=\"Gebruik deze versie als basis. Behoud layout en structuur; pas alleen mijn feedback toe.\" />");
            html.AppendLine("                <button class=\"regenerate\" type=\"submit\">Gebruik als basis + maak opnieuw</button>");
            html.AppendLine("              </form>");
            html.AppendLine("            </div>");
            html.AppendLine($"            <pre>{Html(artifact.MetadataJson)}</pre>");
            html.AppendLine("          </div>");
        }
    }
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"scm\">");
    html.AppendLine(BuildScmExportHtml(workflow, scmExportArtifact));
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"prompts\">");
    if (promptArtifacts.Length == 0)
    {
        html.AppendLine("          <div class=\"empty\">Nog geen prompt-artifacts opgeslagen voor deze workflow.</div>");
    }
    else
    {
        foreach (var artifact in promptArtifacts)
        {
            html.AppendLine(BuildArtifactBlock(artifact));
        }
    }
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"sharecheck\">");
    html.AppendLine(BuildShareCheckHtml(workflow, artifacts));
    html.AppendLine("        </div>");
    html.AppendLine("        <div class=\"tab-panel\" data-tab-panel=\"artifacts\">");
    foreach (var artifact in artifacts)
    {
        html.AppendLine(BuildArtifactBlock(artifact));
    }
    html.AppendLine("        </div>");
    html.AppendLine("      </div>");
    html.AppendLine("      <aside class=\"card\">");
    html.AppendLine("        <h2>Workflowgegevens</h2>");
    html.AppendLine("        <div class=\"facts\">");
    html.AppendLine($"          <div class=\"fact\"><span>Gemeente</span>{Html(workflow.MunicipalityId)}</div>");
    html.AppendLine($"          <div class=\"fact\"><span>Provider</span>{Html(workflow.Provider)}</div>");
    html.AppendLine($"          <div class=\"fact\"><span>Status</span>{Html(workflow.Status)}</div>");
    html.AppendLine($"          <div class=\"fact\"><span>Stap</span>{Html(workflow.CurrentStep)}</div>");
    html.AppendLine("        </div>");
    var repairErrors = validationErrors.Concat(contractErrors).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray();
    if (repairErrors.Length > 0)
    {
        var errorFeedback = "Los deze kwaliteits- en contractfouten op en maak de output opnieuw: " + string.Join(" ", repairErrors);
        html.AppendLine("        <div class=\"review-alert\">");
        html.AppendLine("          <h3>Kwaliteitsmeldingen</h3>");
        html.AppendLine("          <ul>");
        foreach (var validationError in repairErrors)
        {
            html.AppendLine($"            <li>{Html(validationError)}</li>");
        }
        html.AppendLine("          </ul>");
        html.AppendLine($"          <form method=\"post\" action=\"/workflow/{Html(workflow.WorkflowId)}/regenerate\">");
        html.AppendLine($"            <input type=\"hidden\" name=\"feedback\" value=\"{Html(errorFeedback)}\" />");
        if (htmlArtifact is not null)
        {
            html.AppendLine($"            <input type=\"hidden\" name=\"base_artifact_id\" value=\"{Html(htmlArtifact.ArtifactId)}\" />");
        }
        html.AppendLine("            <button class=\"regenerate\" type=\"submit\">Herstel automatisch met deze fouten</button>");
        html.AppendLine("          </form>");
        html.AppendLine("        </div>");
    }
    html.AppendLine(BuildPageSpecSummary(pageSpecArtifact));
    html.AppendLine("        <div class=\"review-actions\">");
    html.AppendLine("          <h3>Review</h3>");
    html.AppendLine($"          <form method=\"post\" action=\"/workflow/{Html(workflow.WorkflowId)}/regenerate\">");
    if (htmlArtifact is not null)
    {
        html.AppendLine($"            <input type=\"hidden\" name=\"base_artifact_id\" value=\"{Html(htmlArtifact.ArtifactId)}\" />");
    }
    html.AppendLine("            <div class=\"feedback-checklist\">");
    html.AppendLine("              <label><input type=\"checkbox\" data-feedback-check=\"Verkeerd paginatype gegenereerd. Behoud exact het gevraagde paginatype.\"> Verkeerd paginatype</label>");
    html.AppendLine("              <label><input type=\"checkbox\" data-feedback-check=\"Layout ziet er onprofessioneel uit. Verbeter spacing, hierarchie, uitlijning en rust.\"> Layout slecht</label>");
    html.AppendLine("              <label><input type=\"checkbox\" data-feedback-check=\"Mist belangrijke tabel of lijst met domeindata. Voeg een gevulde tabel toe.\"> Mist tabel</label>");
    html.AppendLine("              <label><input type=\"checkbox\" data-feedback-check=\"Mist styling of lijkt op standaard browser HTML. Gebruik duidelijke CSS en componenten.\"> Mist styling</label>");
    html.AppendLine("              <label><input type=\"checkbox\" data-feedback-check=\"Te veel witruimte of lege panelen. Maak de interface compacter en gevulder.\"> Te veel witruimte</label>");
    html.AppendLine("              <label><input type=\"checkbox\" data-feedback-check=\"Domein klopt niet. Gebruik de entiteiten, rollen en termen uit Model JSON/PageSpec.\"> Domein klopt niet</label>");
    html.AppendLine("            </div>");
    html.AppendLine("            <div class=\"quick-feedback\" aria-label=\"Snelle feedback\">");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Maak de pagina professioneler en consistenter, met betere spacing en visuele hierarchie.\">Professioneler</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Behoud exact het huidige paginatype en maak geen login, dashboard, formulier, overzicht of detailpagina als dat niet gevraagd is.\">Behoud paginatype</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Maak de pagina compacter, met minder witruimte en zonder horizontale scroll.\">Compacter</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Gebruik meer realistische domeindata, labels en acties die passen bij het hoofdobject.\">Meer domeindata</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Gebruik een rustigere huisstijl met minder rood en meer neutrale vlakken.\">Minder rood</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Toon geen foutmelding of error-state standaard op de pagina.\">Geen foutmelding</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Voeg duidelijke filters toe die passen bij het domein.\">Filters toevoegen</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Voeg een detailpaneel toe voor het geselecteerde item.\">Detailpaneel</button>");
    html.AppendLine("              <button type=\"button\" data-feedback=\"Maak nadrukkelijk geen loginpagina; maak hiervan een dashboard of overzichtspagina.\">Geen loginpagina</button>");
    html.AppendLine("            </div>");
    html.AppendLine("            <textarea id=\"regenerate-feedback\" name=\"feedback\" placeholder=\"Wat moet anders in de nieuwe versie? Bijvoorbeeld: maak compacter, behoud paginatype, voeg velden toe.\"></textarea>");
    html.AppendLine("            <div class=\"review-buttons\"><button class=\"regenerate\" type=\"submit\">Maak opnieuw met feedback</button></div>");
    html.AppendLine("          </form>");
    html.AppendLine($"          <form method=\"post\" action=\"/workflow/{Html(workflow.WorkflowId)}/approve\">");
    html.AppendLine("            <div class=\"review-buttons\"><button class=\"approve\" type=\"submit\">Goedkeuren</button></div>");
    html.AppendLine("          </form>");
    html.AppendLine("        </div>");
    if (!string.IsNullOrWhiteSpace(workflow.LastError))
    {
        html.AppendLine($"        <div class=\"artifact\"><div class=\"artifact-head\"><h3>Laatste fout</h3></div><pre>{Html(workflow.LastError)}</pre></div>");
    }
    html.AppendLine("      </aside>");
    html.AppendLine("    </section>");
    html.AppendLine("    <script>");
    html.AppendLine($"      const workflowId = '{Html(workflow.WorkflowId)}';");
    html.AppendLine($"      let lastUpdatedAt = '{Html(workflow.UpdatedAtUtc.ToString("O"))}';");
    html.AppendLine("      async function refreshWhenChanged() {");
    html.AppendLine("        try {");
    html.AppendLine("          const response = await fetch(`/api/workflow/${encodeURIComponent(workflowId)}`, { cache: 'no-store' });");
    html.AppendLine("          if (!response.ok) return;");
    html.AppendLine("          const data = await response.json();");
    html.AppendLine("          const updatedAt = data.workflow.updatedAtUtc || data.workflow.UpdatedAtUtc;");
    html.AppendLine("          const status = data.workflow.status || data.workflow.Status;");
    html.AppendLine("          const step = data.workflow.currentStep || data.workflow.CurrentStep;");
    html.AppendLine("          const statusNode = document.querySelector('.status');");
    html.AppendLine("          if (statusNode && status && step) {");
    html.AppendLine("            statusNode.textContent = `${status} / ${step}`;");
    html.AppendLine("            statusNode.className = `status status-${status}`;");
    html.AppendLine("          }");
    html.AppendLine("          if (updatedAt && updatedAt !== lastUpdatedAt) {");
    html.AppendLine("            lastUpdatedAt = updatedAt;");
    html.AppendLine("            await refreshWorkflowPanels();");
    html.AppendLine("          }");
    html.AppendLine("        } catch { }");
    html.AppendLine("      }");
    html.AppendLine("      async function refreshWorkflowPanels() {");
    html.AppendLine("        try {");
    html.AppendLine("          const response = await fetch(`/api/workflow/${encodeURIComponent(workflowId)}/timeline`, { cache: 'no-store' });");
    html.AppendLine("          if (!response.ok) return;");
    html.AppendLine("          const data = await response.json();");
    html.AppendLine("          const timelinePanel = document.querySelector('[data-tab-panel=\"timeline\"]');");
    html.AppendLine("          const sharePanel = document.querySelector('[data-tab-panel=\"sharecheck\"]');");
    html.AppendLine("          if (timelinePanel && data.timelineHtml) timelinePanel.innerHTML = data.timelineHtml;");
    html.AppendLine("          if (sharePanel && data.shareCheckHtml) sharePanel.innerHTML = data.shareCheckHtml;");
    html.AppendLine("        } catch { }");
    html.AppendLine("      }");
    html.AppendLine("      const regenerateStatus = document.getElementById('regenerate-status');");
    html.AppendLine("      function showRegenerateStatus(text) {");
    html.AppendLine("        if (!regenerateStatus) return;");
    html.AppendLine("        regenerateStatus.style.display = 'block';");
    html.AppendLine("        regenerateStatus.textContent = text;");
    html.AppendLine("      }");
    html.AppendLine("      document.querySelectorAll('form[action$=\"/regenerate\"]').forEach(form => {");
    html.AppendLine("        form.addEventListener('submit', async event => {");
    html.AppendLine("          event.preventDefault();");
    html.AppendLine("          const button = form.querySelector('button[type=\"submit\"]');");
    html.AppendLine("          if (button) button.disabled = true;");
    html.AppendLine("          showRegenerateStatus('Regenerate is aangevraagd: queued...');");
    html.AppendLine("          try {");
    html.AppendLine("            const response = await fetch(form.action, { method: 'POST', body: new FormData(form), redirect: 'follow' });");
    html.AppendLine("            if (!response.ok) throw new Error(`HTTP ${response.status}`);");
    html.AppendLine("            showRegenerateStatus('Regenerate staat in de wachtrij. Status wordt live bijgewerkt...');");
    html.AppendLine("            await refreshWhenChanged();");
    html.AppendLine("            setTimeout(refreshWhenChanged, 800);");
    html.AppendLine("          } catch {");
    html.AppendLine("            showRegenerateStatus('Regenerate kon niet via de browser worden aangevraagd. Probeer opnieuw of herstart services.');");
    html.AppendLine("          } finally {");
    html.AppendLine("            if (button) button.disabled = false;");
    html.AppendLine("          }");
    html.AppendLine("        });");
    html.AppendLine("      });");
    html.AppendLine("      setInterval(refreshWhenChanged, 1500);");
    html.AppendLine("      const regenerateFeedback = document.getElementById('regenerate-feedback');");
    html.AppendLine("      document.querySelectorAll('[data-feedback]').forEach(button => {");
    html.AppendLine("        button.addEventListener('click', () => {");
    html.AppendLine("          const text = button.dataset.feedback || '';");
    html.AppendLine("          const current = regenerateFeedback.value.trim();");
    html.AppendLine("          regenerateFeedback.value = current ? `${current}\\n${text}` : text;");
    html.AppendLine("          regenerateFeedback.focus();");
    html.AppendLine("        });");
    html.AppendLine("      });");
    html.AppendLine("      document.querySelectorAll('[data-feedback-check]').forEach(input => {");
    html.AppendLine("        input.addEventListener('change', () => {");
    html.AppendLine("          if (!input.checked) return;");
    html.AppendLine("          const text = input.dataset.feedbackCheck || '';");
    html.AppendLine("          const current = regenerateFeedback.value.trim();");
    html.AppendLine("          if (!current.includes(text)) regenerateFeedback.value = current ? `${current}\\n${text}` : text;");
    html.AppendLine("          regenerateFeedback.focus();");
    html.AppendLine("        });");
    html.AppendLine("      });");
    html.AppendLine("      document.querySelectorAll('[data-tab]').forEach(button => {");
    html.AppendLine("        button.addEventListener('click', () => {");
    html.AppendLine("          const tab = button.dataset.tab;");
    html.AppendLine("          document.querySelectorAll('[data-tab]').forEach(item => item.classList.toggle('active', item === button));");
    html.AppendLine("          document.querySelectorAll('[data-tab-panel]').forEach(panel => panel.classList.toggle('active', panel.dataset.tabPanel === tab));");
    html.AppendLine("        });");
    html.AppendLine("      });");
    html.AppendLine("    </script>");
    html.AppendLine("  </main>");
    html.AppendLine("</body>");
    html.AppendLine("</html>");
    return html.ToString();
}

static string BuildTimelineHtml(IReadOnlyList<AuditLogSnapshot> audits, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var html = new StringBuilder();
    html.AppendLine("          <div class=\"timeline\">");
    foreach (var audit in audits)
    {
        html.AppendLine("            <div class=\"timeline-item\">");
        html.AppendLine($"              <strong>{Html(audit.ServiceName)} - {Html(audit.Action)}</strong>");
        html.AppendLine($"              <span class=\"muted\">{Html(audit.OccurredAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))}</span>");
        html.AppendLine("            </div>");
    }

    foreach (var artifact in artifacts)
    {
        html.AppendLine("            <div class=\"timeline-item\">");
        html.AppendLine($"              <strong>artifact - {Html(artifact.FileName)}</strong>");
        html.AppendLine($"              <span class=\"muted\">{Html(artifact.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))} | {Html(artifact.ArtifactType)}</span>");
        html.AppendLine("            </div>");
    }

    if (audits.Count == 0 && artifacts.Count == 0)
    {
        html.AppendLine("            <div class=\"empty\">Nog geen timeline-items.</div>");
    }

    html.AppendLine("          </div>");
    return html.ToString();
}

static string BuildVisualCheckHtml(ArtifactSnapshot? htmlArtifact, ArtifactSnapshot? visualCheckArtifact, ArtifactSnapshot? testReportArtifact)
{
    var html = new StringBuilder();
    if (htmlArtifact is null)
    {
        return "          <div class=\"empty\">Nog geen HTML artifact om visueel te controleren.</div>";
    }

    html.AppendLine("          <div class=\"visual-grid\">");
    html.AppendLine($"            <div><h3>Desktop</h3><iframe src=\"/artifact/{Html(htmlArtifact.ArtifactId)}/raw\" title=\"Desktop visual check\"></iframe></div>");
    html.AppendLine($"            <div><h3>Mobiel</h3><iframe class=\"mobile-frame\" src=\"/artifact/{Html(htmlArtifact.ArtifactId)}/raw\" title=\"Mobiele visual check\"></iframe></div>");
    html.AppendLine("          </div>");
    html.AppendLine("          <div class=\"check-list\">");
    if (visualCheckArtifact is not null && File.Exists(visualCheckArtifact.ArtifactPath))
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(visualCheckArtifact.ArtifactPath));
            var root = document.RootElement;
            AppendCheck(html, "Inline CSS", ReadBool(root, "hasInlineCss"));
            AppendCheck(html, "Responsive viewport", ReadBool(root, "hasResponsiveViewport"));
            AppendCheck(html, "Geen horizontale-scroll risico", !ReadBool(root, "hasHorizontalScrollRisk"));
            AppendCheck(html, "Geen absolute positioning", !ReadBool(root, "hasAbsolutePositioning"));
            html.AppendLine($"            <div class=\"check-row ok\"><span>Knoppen</span><strong>{ReadInt(root, "buttonCount")}</strong></div>");
            html.AppendLine($"            <div class=\"check-row ok\"><span>Inputs/selects</span><strong>{ReadInt(root, "inputCount")}</strong></div>");
            html.AppendLine($"            <div class=\"check-row ok\"><span>Tabellen</span><strong>{ReadInt(root, "tableCount")}</strong></div>");
        }
        catch
        {
            html.AppendLine("            <div class=\"check-row warn\"><span>Visual check JSON</span><strong>Kon niet gelezen worden</strong></div>");
        }
    }
    else if (testReportArtifact is not null)
    {
        html.AppendLine("            <div class=\"check-row warn\"><span>Visual check</span><strong>Nog geen visual-check.json; bekijk Kwaliteit-tab</strong></div>");
    }
    else
    {
        html.AppendLine("            <div class=\"check-row warn\"><span>Visual check</span><strong>Nog niet uitgevoerd</strong></div>");
    }
    html.AppendLine("          </div>");
    return html.ToString();
}

static string BuildScmExportHtml(WorkflowSnapshot workflow, ArtifactSnapshot? scmExportArtifact)
{
    if (scmExportArtifact is null || !File.Exists(scmExportArtifact.ArtifactPath))
    {
        return $"""
                  <div class="empty">Nog geen Git/SCM export. Deze verschijnt na de volgende codegeneratie.</div>
                  <form method="post" action="/workflow/{Html(workflow.WorkflowId)}/publish-github" class="review-actions">
                    <div class="review-buttons"><button class="approve" type="submit">Publiceer naar GitHub</button></div>
                  </form>
                """;
    }

    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(scmExportArtifact.ArtifactPath));
        var root = document.RootElement;
        var repository = ReadJsonString(root, "repository");
        var gitAvailable = ReadBool(root, "gitAvailable");
        var committed = ReadBool(root, "committed");
        var remoteConfigured = ReadBool(root, "remoteConfigured");
        var pushed = ReadBool(root, "pushed");
        var remoteUrl = ReadJsonString(root, "remoteUrl");
        var branch = ReadJsonString(root, "branch");
        var commitHash = ReadJsonString(root, "commitHash");
        var category = ReadJsonString(root, "category");
        var gitHubPath = ReadJsonString(root, "gitHubPath");
        var previewPath = ReadJsonString(root, "previewPath");
        var message = ReadJsonString(root, "message");
        var gitHubUrl = BuildGitHubTreeUrl(remoteUrl, branch, gitHubPath);
        var previewUrl = BuildGitHubBlobUrl(remoteUrl, branch, previewPath);
        var html = new StringBuilder();
        html.AppendLine("          <form method=\"post\" action=\"/workflow/" + Html(workflow.WorkflowId) + "/publish-github\" class=\"review-actions\">");
        html.AppendLine("            <strong>Publicatie</strong>");
        html.AppendLine("            <p class=\"muted\">Codegeneratie slaat lokaal op. Klik hier pas na review om deze versie naar GitHub te zetten.</p>");
        html.AppendLine("            <div class=\"review-buttons\"><button class=\"approve\" type=\"submit\">Publiceer naar GitHub</button></div>");
        html.AppendLine("          </form>");
        html.AppendLine("          <div class=\"quality-grid\">");
        html.AppendLine($"            <div class=\"quality-card\"><span>Lokale repo</span><strong>{Html(string.IsNullOrWhiteSpace(repository) ? "-" : repository)}</strong><p class=\"muted\">Relatief aan de projectmap.</p></div>");
        html.AppendLine($"            <div class=\"quality-card\"><span>Categorie</span><strong>{Html(string.IsNullOrWhiteSpace(category) ? "-" : category)}</strong><p class=\"muted\">Automatisch bepaald vanuit paginatype.</p></div>");
        html.AppendLine($"            <div class=\"quality-card\"><span>GitHub pad</span><strong>{Html(string.IsNullOrWhiteSpace(gitHubPath) ? "-" : gitHubPath)}</strong><p class=\"muted\">{(string.IsNullOrWhiteSpace(gitHubUrl) ? "Nog geen directe link." : $"<a href=\"{Html(gitHubUrl)}\" target=\"_blank\">Open map in GitHub</a>")}</p></div>");
        html.AppendLine($"            <div class=\"quality-card\"><span>Preview</span><strong>{Html(string.IsNullOrWhiteSpace(previewPath) ? "-" : previewPath)}</strong><p class=\"muted\">{(string.IsNullOrWhiteSpace(previewUrl) ? "Wordt aangemaakt bij publiceren." : $"<a href=\"{Html(previewUrl)}\" target=\"_blank\">Open preview.html</a>")}</p></div>");
        html.AppendLine($"            <div class=\"quality-card {(gitAvailable ? "ok" : "warn")}\"><span>Git beschikbaar</span><strong>{(gitAvailable ? "Ja" : "Nee")}</strong><p class=\"muted\">Zonder git blijven de bestanden wel opgeslagen.</p></div>");
        html.AppendLine($"            <div class=\"quality-card {(committed ? "ok" : "wait")}\"><span>Laatste export</span><strong>{(committed ? "Commit gemaakt" : "Geen commit")}</strong><p class=\"muted\">{Html(message)}</p></div>");
        html.AppendLine($"            <div class=\"quality-card\"><span>Commit</span><strong>{Html(string.IsNullOrWhiteSpace(commitHash) ? "-" : commitHash)}</strong><p class=\"muted\">Laatste lokale of GitHub commit hash.</p></div>");
        html.AppendLine($"            <div class=\"quality-card {(remoteConfigured ? "ok" : "wait")}\"><span>GitHub remote</span><strong>{(remoteConfigured ? "Ingesteld" : "Niet ingesteld")}</strong><p class=\"muted\">{Html(string.IsNullOrWhiteSpace(remoteUrl) ? "Gebruik VISMA_CIRCLE_GIT_REMOTE_URL." : remoteUrl)}</p></div>");
        html.AppendLine($"            <div class=\"quality-card {(pushed ? "ok" : remoteConfigured ? "warn" : "wait")}\"><span>Push</span><strong>{(pushed ? "Gepusht" : "Niet gepusht")}</strong><p class=\"muted\">Branch: {Html(string.IsNullOrWhiteSpace(branch) ? "-" : branch)}</p></div>");
        html.AppendLine("          </div>");
        html.AppendLine("          <div class=\"artifact\">");
        html.AppendLine("            <div class=\"artifact-head\"><h3>Wat staat in de repo?</h3></div>");
        html.AppendLine("            <div class=\"artifact-preview\"><ul>");
        html.AppendLine("              <li><code>preview.html</code> - direct te openen HTML-preview</li>");
        html.AppendLine("              <li><code>src/index.html</code> - gegenereerde pagina</li>");
        html.AppendLine("              <li><code>README.md</code> - korte projectuitleg</li>");
        html.AppendLine("              <li><code>tests/</code> - smoke/visual testbestanden</li>");
        html.AppendLine("              <li><code>meta/</code> - PageSpec, blueprint, contractcheck en workflowmetadata</li>");
        html.AppendLine("            </ul></div>");
        html.AppendLine("          </div>");
        html.AppendLine(BuildArtifactBlock(scmExportArtifact));
        return html.ToString();
    }
    catch
    {
        return "          <div class=\"empty\">SCM export artifact kon niet gelezen worden.</div>";
    }
}

static string BuildQualityOverviewHtml(
    WorkflowSnapshot workflow,
    ArtifactSnapshot? pageSpecArtifact,
    ArtifactSnapshot? contractCheckArtifact,
    ArtifactSnapshot? testReportArtifact,
    ArtifactSnapshot? visualCheckArtifact,
    ArtifactSnapshot? htmlArtifact)
{
    var spec = ReadPageSpecFacts(pageSpecArtifact);
    var contract = ReadContractCheckFacts(contractCheckArtifact);
    var validationErrors = ExtractValidationErrors(testReportArtifact, workflow.LastError);
    var contractErrors = contract.Errors;
    var visualFindings = ExtractVisualFindings(visualCheckArtifact);
    var allIssues = contractErrors
        .Concat(validationErrors)
        .Concat(visualFindings.Where(item => item.StartsWith("error:", StringComparison.OrdinalIgnoreCase) || item.StartsWith("warning:", StringComparison.OrdinalIgnoreCase)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(12)
        .ToArray();
    var testerResult = ReadTestResult(testReportArtifact);
    var contractLabel = contract.Passed is null ? "Nog niet uitgevoerd" : contract.Passed.Value ? "Geslaagd" : "Fout";
    var contractClass = contract.Passed is null ? "wait" : contract.Passed.Value ? "ok" : "warn";
    var testerClass = testerResult.Equals("PASSED", StringComparison.OrdinalIgnoreCase) ? "ok" : testerResult.Equals("FAILED", StringComparison.OrdinalIgnoreCase) ? "warn" : "wait";
    var visualClass = visualFindings.Count == 0 ? "ok" : visualFindings.Any(item => item.StartsWith("error:", StringComparison.OrdinalIgnoreCase)) ? "warn" : "wait";

    var html = new StringBuilder();
    html.AppendLine("          <div class=\"quality-grid\">");
    html.AppendLine($"            <div class=\"quality-card\"><span>Gekozen paginatype</span><strong>{Html(string.IsNullOrWhiteSpace(spec.PageType) ? contract.PageType : spec.PageType)}</strong><p class=\"muted\">Hoofdobject: {Html(string.IsNullOrWhiteSpace(spec.PrimaryEntity) ? contract.PrimaryEntity : spec.PrimaryEntity)}</p></div>");
    html.AppendLine($"            <div class=\"quality-card {contractClass}\"><span>Contract-check</span><strong>{Html(contractLabel)}</strong><p class=\"muted\">{Html(contract.Errors.Count == 0 ? "Geen contractfouten gevonden." : $"{contract.Errors.Count} fout(en) gevonden.")}</p></div>");
    html.AppendLine($"            <div class=\"quality-card {testerClass}\"><span>TesterAgent</span><strong>{Html(testerResult)}</strong><p class=\"muted\">{Html(validationErrors.Count == 0 ? "Geen validatiefouten uit test-report." : $"{validationErrors.Count} validatiefout(en).")}</p></div>");
    html.AppendLine($"            <div class=\"quality-card {visualClass}\"><span>Visual smoke</span><strong>{Html(visualFindings.Count == 0 ? "OK" : $"{visualFindings.Count} melding(en)")}</strong><p class=\"muted\">Desktop/mobiel en basis layout-signalen.</p></div>");
    html.AppendLine("          </div>");

    if (allIssues.Length > 0)
    {
        var feedback = BuildRepairFeedback(spec, contract, allIssues);
        html.AppendLine("          <div class=\"repair-box\">");
        html.AppendLine("            <h3>Wat mist of faalt er?</h3>");
        html.AppendLine("            <ul>");
        foreach (var issue in allIssues)
        {
            html.AppendLine($"              <li>{Html(issue)}</li>");
        }
        html.AppendLine("            </ul>");
        html.AppendLine($"            <form method=\"post\" action=\"/workflow/{Html(workflow.WorkflowId)}/regenerate\">");
        html.AppendLine($"              <input type=\"hidden\" name=\"feedback\" value=\"{Html(feedback)}\" />");
        if (htmlArtifact is not null)
        {
            html.AppendLine($"              <input type=\"hidden\" name=\"base_artifact_id\" value=\"{Html(htmlArtifact.ArtifactId)}\" />");
        }
        html.AppendLine("              <button class=\"regenerate\" type=\"submit\">Herstel automatisch met deze fouten</button>");
        html.AppendLine("            </form>");
        html.AppendLine("          </div>");
    }
    else
    {
        html.AppendLine("          <div class=\"repair-box\"><h3>Kwaliteit</h3><p class=\"muted\">Geen concrete kwaliteitsfouten gevonden in de beschikbare checks.</p></div>");
    }

    return html.ToString();
}

static PageSpecFacts ReadPageSpecFacts(ArtifactSnapshot? artifact)
{
    if (artifact is null || !File.Exists(artifact.ArtifactPath))
    {
        return new PageSpecFacts(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
    }

    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(artifact.ArtifactPath));
        var root = document.RootElement;
        return new PageSpecFacts(
            ReadJsonString(root, "pageType"),
            ReadJsonString(root, "title"),
            ReadJsonString(root, "domain"),
            ReadJsonString(root, "primaryEntity"),
            ReadJsonString(root, "audience"));
    }
    catch
    {
        return new PageSpecFacts(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
    }
}

static ContractCheckFacts ReadContractCheckFacts(ArtifactSnapshot? artifact)
{
    if (artifact is null || !File.Exists(artifact.ArtifactPath))
    {
        return new ContractCheckFacts(null, string.Empty, string.Empty, string.Empty, Array.Empty<string>());
    }

    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(artifact.ArtifactPath));
        var root = document.RootElement;
        return new ContractCheckFacts(
            ReadJsonNullableBool(root, "passed"),
            ReadJsonString(root, "pageType"),
            ReadJsonString(root, "primaryEntity"),
            ReadJsonString(root, "domain"),
            ReadJsonStringArray(root, "errors"));
    }
    catch
    {
        return new ContractCheckFacts(false, string.Empty, string.Empty, string.Empty, new[] { "page-contract-check.json kon niet gelezen worden" });
    }
}

static IReadOnlyList<string> ExtractContractErrors(ArtifactSnapshot? artifact) => ReadContractCheckFacts(artifact).Errors;

static IReadOnlyList<string> ExtractVisualFindings(ArtifactSnapshot? artifact)
{
    if (artifact is null || !File.Exists(artifact.ArtifactPath))
    {
        return Array.Empty<string>();
    }

    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(artifact.ArtifactPath));
        var root = document.RootElement;
        if (!root.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return findings.EnumerateArray()
            .Select(item =>
            {
                var severity = ReadJsonString(item, "severity");
                var message = ReadJsonString(item, "message");
                return string.IsNullOrWhiteSpace(message) ? string.Empty : $"{severity}: {message}";
            })
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Take(8)
            .ToArray();
    }
    catch
    {
        return new[] { "visual-check.json kon niet gelezen worden" };
    }
}

static string ReadTestResult(ArtifactSnapshot? artifact)
{
    if (artifact is null || !File.Exists(artifact.ArtifactPath))
    {
        return "Nog niet uitgevoerd";
    }

    var report = File.ReadAllText(artifact.ArtifactPath);
    if (report.Contains("Result: PASSED", StringComparison.OrdinalIgnoreCase))
    {
        return "PASSED";
    }

    if (report.Contains("Result: FAILED", StringComparison.OrdinalIgnoreCase))
    {
        return "FAILED";
    }

    return "Onbekend";
}

static string BuildRepairFeedback(PageSpecFacts spec, ContractCheckFacts contract, IReadOnlyList<string> issues)
{
    var pageType = string.IsNullOrWhiteSpace(spec.PageType) ? contract.PageType : spec.PageType;
    var primaryEntity = string.IsNullOrWhiteSpace(spec.PrimaryEntity) ? contract.PrimaryEntity : spec.PrimaryEntity;
    return $"""
        Herstel automatisch op basis van de kwaliteitscheck.
        Behoud exact het paginatype: {pageType}.
        Behoud hoofdobject: {primaryEntity}.
        Gebruik de gekozen basisversie als layoutbasis en pas alleen onderstaande punten aan:
        {string.Join(Environment.NewLine, issues.Select(issue => "- " + issue))}
        """;
}

static string BuildAgentDetailsHtml(IReadOnlyList<AuditLogSnapshot> audits, IReadOnlyList<ArtifactSnapshot> artifacts)
{
    var html = new StringBuilder();
    html.AppendLine("          <div class=\"agent-grid\">");
    foreach (var group in audits.GroupBy(audit => audit.ServiceName).OrderBy(group => group.Key))
    {
        var relatedArtifacts = artifacts.Where(artifact => IsArtifactRelatedToAgent(artifact, group.Key)).ToArray();
        html.AppendLine("            <article class=\"agent-card\">");
        html.AppendLine($"              <h3>{Html(group.Key)}<span class=\"muted\">{group.Count()} events</span></h3>");
        html.AppendLine("              <ul class=\"spec-list\">");
        foreach (var audit in group.TakeLast(8))
        {
            html.AppendLine($"                <li>{Html(audit.OccurredAtUtc.ToLocalTime().ToString("HH:mm:ss"))} - {Html(audit.Action)}</li>");
        }
        html.AppendLine("              </ul>");
        if (relatedArtifacts.Length > 0)
        {
            html.AppendLine($"              <p class=\"muted\">Artifacts: {Html(string.Join(", ", relatedArtifacts.Select(item => item.FileName).Take(6)))}</p>");
        }
        html.AppendLine("            </article>");
    }
    if (audits.Count == 0)
    {
        html.AppendLine("            <div class=\"empty\">Nog geen agent-events.</div>");
    }
    html.AppendLine("          </div>");
    return html.ToString();
}

static string BuildVersionComparisonHtml(IReadOnlyList<ArtifactSnapshot> versionArtifacts)
{
    if (versionArtifacts.Count == 0)
    {
        return string.Empty;
    }

    var latest = versionArtifacts.Last();
    var previous = versionArtifacts.Count > 1 ? versionArtifacts[^2] : null;
    var latestMetrics = ReadHtmlMetrics(latest);
    var previousMetrics = previous is null ? null : ReadHtmlMetrics(previous);
    var deltaText = previousMetrics is null
        ? "Eerste vastgelegde versie"
        : latestMetrics.QualityLabel == previousMetrics.QualityLabel ? "Vergelijkbaar met vorige versie" : $"Van {previousMetrics.QualityLabel} naar {latestMetrics.QualityLabel}";
    var differences = previousMetrics is null
        ? "<li>Dit is de eerste versie die als vergelijkingspunt beschikbaar is.</li>"
        : BuildMetricsDifferenceList(previousMetrics, latestMetrics);
    return $"""
          <div class="version-insights">
            <div><span>Laatste versie</span>{Html(latest.FileName)}</div>
            <div><span>Status</span>{Html(latestMetrics.QualityLabel)}</div>
            <div><span>Vergelijking</span>{Html(deltaText)}</div>
          </div>
          <div class="version-insights">
            <div><span>Interacties</span>{latestMetrics.ButtonCount} knoppen, {latestMetrics.InputCount} inputs</div>
            <div><span>Structuur</span>{latestMetrics.TableCount} tabellen, {latestMetrics.CardCount} kaarten</div>
            <div><span>Advies</span>{Html(latestMetrics.QualityLabel == "Bruikbaar" ? "Deze versie is waarschijnlijk bruikbaar voor demo/review." : "Laat nog een regenerate met concrete feedback draaien.")}</div>
          </div>
          <h3>Verschillen vorige vs laatste</h3>
          <ul class="diff-list">{differences}</ul>
        """;
}

static string BuildMetricsDifferenceList(HtmlMetrics previous, HtmlMetrics latest)
{
    var items = new List<string>
    {
        DifferenceLine("Knoppen", previous.ButtonCount, latest.ButtonCount),
        DifferenceLine("Inputs/selects", previous.InputCount, latest.InputCount),
        DifferenceLine("Tabellen", previous.TableCount, latest.TableCount),
        DifferenceLine("Kaarten", previous.CardCount, latest.CardCount)
    };

    return string.Join("", items.Select(item => $"<li>{Html(item)}</li>"));
}

static string DifferenceLine(string label, int previous, int latest)
{
    var delta = latest - previous;
    var sign = delta > 0 ? "+" : string.Empty;
    return $"{label}: {previous} -> {latest} ({sign}{delta})";
}

static HtmlMetrics ReadHtmlMetrics(ArtifactSnapshot artifact)
{
    if (!File.Exists(artifact.ArtifactPath))
    {
        return new HtmlMetrics("Check nodig", 0, 0, 0, 0);
    }

    var html = File.ReadAllText(artifact.ArtifactPath);
    var buttonCount = CountOccurrences(html, "<button");
    var inputCount = CountOccurrences(html, "<input") + CountOccurrences(html, "<select") + CountOccurrences(html, "<textarea");
    var tableCount = CountOccurrences(html, "<table");
    var cardCount = CountOccurrences(html, "class=\"card") + CountOccurrences(html, "class='card");
    var isUsable = buttonCount >= 2 && (tableCount >= 1 || inputCount >= 2 || cardCount >= 3);
    return new HtmlMetrics(isUsable ? "Bruikbaar" : "Check nodig", buttonCount, inputCount, tableCount, cardCount);
}

static int CountOccurrences(string value, string needle)
{
    var count = 0;
    var index = 0;
    while ((index = value.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
    {
        count++;
        index += needle.Length;
    }

    return count;
}

static void AppendCheck(StringBuilder html, string label, bool ok)
{
    html.AppendLine($"            <div class=\"check-row {(ok ? "ok" : "warn")}\"><span>{Html(label)}</span><strong>{(ok ? "OK" : "Check")}</strong></div>");
}

static bool ReadBool(JsonElement root, string propertyName)
{
    return TryGetJsonProperty(root, propertyName, out var value) && value.ValueKind == JsonValueKind.True;
}

static int ReadInt(JsonElement root, string propertyName)
{
    return root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
        ? number
        : 0;
}

static bool IsArtifactRelatedToAgent(ArtifactSnapshot artifact, string serviceName)
{
    return serviceName switch
    {
        ServiceNames.Design => artifact.ArtifactType.Contains("design", StringComparison.OrdinalIgnoreCase),
        ServiceNames.Planner => artifact.FileName.Contains("plan", StringComparison.OrdinalIgnoreCase),
        ServiceNames.Coder => artifact.ArtifactType.Contains("page", StringComparison.OrdinalIgnoreCase)
            || artifact.ArtifactType.Contains("web", StringComparison.OrdinalIgnoreCase)
            || artifact.ArtifactType.Contains("prompt", StringComparison.OrdinalIgnoreCase),
        ServiceNames.Tester => artifact.ArtifactType.Contains("test", StringComparison.OrdinalIgnoreCase)
            || artifact.ArtifactType.Contains("visual", StringComparison.OrdinalIgnoreCase),
        ServiceNames.Debug => artifact.ArtifactType.Contains("debug", StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}

static string BuildArtifactBlock(ArtifactSnapshot artifact)
{
    var content = File.Exists(artifact.ArtifactPath)
        ? File.ReadAllText(artifact.ArtifactPath)
        : "Bestand niet gevonden.";
    var extension = Path.GetExtension(artifact.FileName).ToLowerInvariant();
    var preview = extension switch
    {
        ".json" => $"<pre>{Html(PrettyJsonOrOriginal(content))}</pre>",
        ".md" => $"<div class=\"artifact-preview\">{RenderMarkdownPreview(content)}</div><details class=\"source\"><summary>Markdown bron</summary><pre>{Html(content)}</pre></details>",
        ".html" => $"<div class=\"artifact-preview\"><a class=\"open-link\" href=\"/artifact/{Html(artifact.ArtifactId)}/raw\" target=\"_blank\">Open HTML preview</a></div><details class=\"source\"><summary>HTML bron tonen</summary><pre>{Html(content)}</pre></details>",
        _ => $"<pre>{Html(content)}</pre>"
    };

    return $"""
        <div class="artifact">
          <div class="artifact-head">
            <div><h3>{Html(artifact.FileName)}</h3><div class="artifact-meta">{Html(artifact.ArtifactType)} | {Html(artifact.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))}</div></div>
            <a class="open-link" href="/artifact/{Html(artifact.ArtifactId)}/raw" target="_blank">Open raw</a>
          </div>
          {preview}
        </div>
        """;
}

static string PrettyJsonOrOriginal(string content)
{
    try
    {
        using var document = JsonDocument.Parse(content);
        return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
    }
    catch
    {
        return content;
    }
}

static string RenderMarkdownPreview(string content)
{
    var html = new StringBuilder();
    var inList = false;
    foreach (var rawLine in content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
    {
        var line = rawLine.TrimEnd();
        if (string.IsNullOrWhiteSpace(line))
        {
            if (inList)
            {
                html.AppendLine("</ul>");
                inList = false;
            }
            continue;
        }

        if (line.StartsWith("# ", StringComparison.Ordinal))
        {
            if (inList)
            {
                html.AppendLine("</ul>");
                inList = false;
            }
            html.AppendLine($"<h1>{Html(line[2..])}</h1>");
        }
        else if (line.StartsWith("## ", StringComparison.Ordinal))
        {
            if (inList)
            {
                html.AppendLine("</ul>");
                inList = false;
            }
            html.AppendLine($"<h2>{Html(line[3..])}</h2>");
        }
        else if (line.StartsWith("- ", StringComparison.Ordinal))
        {
            if (!inList)
            {
                html.AppendLine("<ul>");
                inList = true;
            }
            html.AppendLine($"<li>{Html(line[2..])}</li>");
        }
        else
        {
            if (inList)
            {
                html.AppendLine("</ul>");
                inList = false;
            }
            html.AppendLine($"<p>{Html(line)}</p>");
        }
    }

    if (inList)
    {
        html.AppendLine("</ul>");
    }

    return html.ToString();
}

static string BuildPageSpecSummary(ArtifactSnapshot? pageSpecArtifact)
{
    if (pageSpecArtifact is null || !File.Exists(pageSpecArtifact.ArtifactPath))
    {
        return string.Empty;
    }

    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(pageSpecArtifact.ArtifactPath));
        var root = document.RootElement;
        var html = new StringBuilder();
        html.AppendLine("        <div class=\"spec-summary\">");
        html.AppendLine("          <h3>PageSpec</h3>");
        var pageType = ReadJsonString(root, "pageType");
        html.AppendLine("          <p class=\"muted\">Dit is de compacte opdracht die de CoderAgent als basis gebruikt.</p>");
        html.AppendLine($"          <div class=\"lock-banner\">Type-lock: {Html(string.IsNullOrWhiteSpace(pageType) ? "onbekend" : pageType)}</div>");
        html.AppendLine("          <div class=\"spec-grid\">");
        html.AppendLine(BuildSpecItem("Paginatype", pageType));
        html.AppendLine(BuildSpecItem("Titel", ReadJsonString(root, "title")));
        html.AppendLine(BuildSpecItem("Domein", ReadJsonString(root, "domain")));
        html.AppendLine(BuildSpecItem("Hoofdobject", ReadJsonString(root, "primaryEntity")));
        html.AppendLine(BuildSpecItem("Doelgroep", ReadJsonString(root, "audience")));
        html.AppendLine(BuildSpecItem("Kleur", ReadJsonString(root, "primaryColor")));
        html.AppendLine("          </div>");
        AppendSpecList(html, "Eisen", root, "requirements");
        AppendSpecList(html, "Niet doen", root, "forbidden");
        html.AppendLine("        </div>");
        return html.ToString();
    }
    catch
    {
        return "        <div class=\"spec-summary\"><h3>PageSpec</h3><p class=\"muted\">PageSpec kon niet netjes gelezen worden. Open page-spec.json voor de ruwe inhoud.</p></div>";
    }
}

static string BuildSpecItem(string label, string value)
{
    return $"            <div class=\"spec-item\"><span>{Html(label)}</span>{Html(string.IsNullOrWhiteSpace(value) ? "-" : value)}</div>";
}

static string ReadJsonString(JsonElement root, string propertyName)
{
    if (TryGetJsonProperty(root, propertyName, out var value) && value.ValueKind == JsonValueKind.String)
    {
        return value.GetString() ?? string.Empty;
    }

    return string.Empty;
}

static string BuildGitHubTreeUrl(string remoteUrl, string branch, string path)
{
    var baseUrl = BuildGitHubRepositoryUrl(remoteUrl);
    return string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(path)
        ? string.Empty
        : $"{baseUrl}/tree/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(branch) ? "main" : branch)}/{Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)}";
}

static string BuildGitHubBlobUrl(string remoteUrl, string branch, string path)
{
    var baseUrl = BuildGitHubRepositoryUrl(remoteUrl);
    return string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(path)
        ? string.Empty
        : $"{baseUrl}/blob/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(branch) ? "main" : branch)}/{Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)}";
}

static string BuildGitHubRepositoryUrl(string remoteUrl)
{
    if (string.IsNullOrWhiteSpace(remoteUrl))
    {
        return string.Empty;
    }

    var trimmed = remoteUrl.Trim();
    if (trimmed.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
    {
        var repo = TrimGitSuffix(trimmed["git@github.com:".Length..].TrimEnd('/'));
        return $"https://github.com/{repo}";
    }

    if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
    {
        return string.Empty;
    }

    var path = TrimGitSuffix(uri.AbsolutePath.Trim('/'));
    return string.IsNullOrWhiteSpace(path) ? string.Empty : $"https://github.com/{path}";
}

static string TrimGitSuffix(string value)
{
    return value.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
        ? value[..^4]
        : value;
}

static bool? ReadJsonNullableBool(JsonElement root, string propertyName)
{
    if (!TryGetJsonProperty(root, propertyName, out var value))
    {
        return null;
    }

    return value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}

static IReadOnlyList<string> ReadJsonStringArray(JsonElement root, string propertyName)
{
    if (!TryGetJsonProperty(root, propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
    {
        return Array.Empty<string>();
    }

    return value.EnumerateArray()
        .Where(item => item.ValueKind == JsonValueKind.String)
        .Select(item => item.GetString() ?? string.Empty)
        .Where(item => !string.IsNullOrWhiteSpace(item))
        .ToArray();
}

static bool TryGetJsonProperty(JsonElement root, string propertyName, out JsonElement value)
{
    if (root.TryGetProperty(propertyName, out value))
    {
        return true;
    }

    foreach (var property in root.EnumerateObject())
    {
        if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
        {
            value = property.Value;
            return true;
        }
    }

    value = default;
    return false;
}

static void AppendSpecList(StringBuilder html, string title, JsonElement root, string propertyName)
{
    if (!TryGetJsonProperty(root, propertyName, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
    {
        return;
    }

    html.AppendLine($"          <h3 style=\"margin-top:12px\">{Html(title)}</h3>");
    html.AppendLine("          <ul class=\"spec-list\">");
    foreach (var item in value.EnumerateArray())
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            html.AppendLine($"            <li>{Html(item.GetString())}</li>");
        }
    }
    html.AppendLine("          </ul>");
}

static IReadOnlyList<string> ExtractValidationErrors(ArtifactSnapshot? testReportArtifact, string? lastError)
{
    var errors = new List<string>();
    if (testReportArtifact is not null && File.Exists(testReportArtifact.ArtifactPath))
    {
        var lines = File.ReadAllLines(testReportArtifact.ArtifactPath);
        var inValidationBlock = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Contains("Validation errors", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Validatiefouten", StringComparison.OrdinalIgnoreCase))
            {
                inValidationBlock = true;
                continue;
            }

            if (inValidationBlock && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                errors.Add(trimmed[2..]);
            }
            else if (inValidationBlock && trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                inValidationBlock = false;
            }
        }
    }

    if (!string.IsNullOrWhiteSpace(lastError) && lastError.Contains("validation", StringComparison.OrdinalIgnoreCase))
    {
        errors.Add(lastError);
    }

    return errors
        .Where(error => !string.IsNullOrWhiteSpace(error))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(8)
        .ToArray();
}

static string Html(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

static string ShortId(string value) => value.Length <= 8 ? value : value[..8];

static string ShortMunicipality(string value)
{
    const string prefix = "gemeente-";
    return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        ? value[prefix.Length..]
        : value;
}

static void SetReviewState(SqliteDatabase db, string workflowId, string status, string currentStep, string? lastError)
{
    db.UpdateWorkflow(workflowId, command =>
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
        command.Parameters.AddWithValue("$updated_at", db.NowIso());
    });
}

public sealed record ProviderHealthRequest(string Provider, string Model);

public sealed record ProviderHealthResponse(bool Ok, string Provider, string Model, int ElapsedMs, string Message);

public sealed record ProviderBenchmarkRequest(string Provider, string Model, string Models);

public sealed record HtmlMetrics(string QualityLabel, int ButtonCount, int InputCount, int TableCount, int CardCount);

public sealed record PageSpecFacts(string PageType, string Title, string Domain, string PrimaryEntity, string Audience);

public sealed record ContractCheckFacts(bool? Passed, string PageType, string PrimaryEntity, string Domain, IReadOnlyList<string> Errors);
