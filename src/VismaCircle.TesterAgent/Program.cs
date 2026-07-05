using Microsoft.Extensions.Hosting;
using System.Text.Json;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddSingleton(sp => new FileOutputStore(sp.GetRequiredService<SqliteDatabase>()));
builder.Services.AddHostedService<TesterWorker>();

var host = builder.Build();
host.Run();

sealed class TesterWorker : PollingEventWorker
{
    private static readonly string[] EventSet = [EventTypes.TestExecutionRequested];
    private readonly FileOutputStore _outputStore;

    public TesterWorker(SqliteDatabase database, FileOutputStore outputStore) : base(database)
    {
        _outputStore = outputStore;
    }

    protected override string ServiceName => ServiceNames.Tester;
    protected override IReadOnlyCollection<string> SubscribedEventTypes => EventSet;

    protected override Task HandleEventAsync(EventEnvelope eventEnvelope, CancellationToken cancellationToken)
    {
        var workflow = Database.GetWorkflow(eventEnvelope.WorkflowId)
            ?? throw new InvalidOperationException($"Workflow {eventEnvelope.WorkflowId} not found.");

        var artifacts = Database.ListArtifacts(workflow.WorkflowId);
        var codeArtifact = artifacts.LastOrDefault(item => item.ArtifactType == "web-page")
            ?? artifacts.LastOrDefault(item => item.ArtifactType == "code");
        var testArtifact = artifacts.LastOrDefault(item => item.ArtifactType == "test");
        var pageSpecArtifact = artifacts.LastOrDefault(item => item.ArtifactType == "page-spec");
        if (codeArtifact is null || testArtifact is null)
        {
            PublishFailure(eventEnvelope, workflow, "Missing generated web page or test artifact", recoverable: true);
            return Task.CompletedTask;
        }

        var codeContent = File.ReadAllText(codeArtifact.ArtifactPath);
        var pageSpecJson = pageSpecArtifact is not null && File.Exists(pageSpecArtifact.ArtifactPath)
            ? File.ReadAllText(pageSpecArtifact.ArtifactPath)
            : string.Empty;
        var validationErrors = ValidateGeneratedPage(codeContent, pageSpecJson);
        var visualFindings = ValidateVisualSmoke(codeContent);
        validationErrors.AddRange(visualFindings.Where(finding => finding.Severity == "error").Select(finding => $"visual: {finding.Message}"));
        var quality = ScoreGeneratedPage(codeContent, pageSpecJson, validationErrors);
        var visualCheck = JsonSerializer.Serialize(new
        {
            workflow.WorkflowId,
            checkedAtUtc = DateTimeOffset.UtcNow,
            bodyTextLength = StripTags(codeContent).Trim().Length,
            hasInlineCss = codeContent.Contains("<style", StringComparison.OrdinalIgnoreCase),
            hasResponsiveViewport = codeContent.Contains("name=\"viewport\"", StringComparison.OrdinalIgnoreCase),
            hasHorizontalScrollRisk = codeContent.Contains("width: 100vw", StringComparison.OrdinalIgnoreCase)
                || codeContent.Contains("min-width: 1200", StringComparison.OrdinalIgnoreCase)
                || codeContent.Contains("min-width:1200", StringComparison.OrdinalIgnoreCase)
                || codeContent.Contains("overflow-x: scroll", StringComparison.OrdinalIgnoreCase),
            hasAbsolutePositioning = codeContent.Contains("position:absolute", StringComparison.OrdinalIgnoreCase)
                || codeContent.Contains("position: absolute", StringComparison.OrdinalIgnoreCase),
            buttonCount = CountOccurrences(codeContent, "<button", StringComparison.OrdinalIgnoreCase),
            inputCount = CountOccurrences(codeContent, "<input", StringComparison.OrdinalIgnoreCase)
                + CountOccurrences(codeContent, "<select", StringComparison.OrdinalIgnoreCase)
                + CountOccurrences(codeContent, "<textarea", StringComparison.OrdinalIgnoreCase),
            tableCount = CountOccurrences(codeContent, "<table", StringComparison.OrdinalIgnoreCase),
            findings = visualFindings
        }, new JsonSerializerOptions { WriteIndented = true });
        _outputStore.SaveText(workflow.WorkflowId, "visual-check.json", visualCheck, "visual-check", new { });
        if (quality.TotalScore < 82)
        {
            validationErrors.Add($"quality gate below completed threshold ({quality.TotalScore}/100)");
        }

        var passed = validationErrors.Count == 0;

        var reportLines = new List<string>
        {
            $"Workflow: {workflow.WorkflowId}",
            $"Generated page: {codeArtifact.ArtifactPath}",
            $"Test file: {testArtifact.ArtifactPath}",
            $"Page spec: {(pageSpecArtifact?.ArtifactPath ?? "not found")}",
            $"Result: {(passed ? "PASSED" : "FAILED")}",
            string.Empty,
            "Quality checks:",
            $"- Layout: {QualityLabel(quality.Layout)}",
            $"- Domain fit: {QualityLabel(quality.DomainFit)}",
            $"- Page type match: {QualityLabel(quality.PageTypeMatch)}",
            $"- Professional feel: {QualityLabel(quality.ProfessionalFeel)}",
            $"- Completeness: {QualityLabel(quality.Completeness)}",
            quality.TotalScore < 82 ? "- Quality gate: retry" : visualFindings.Any(finding => finding.Severity == "warning") ? "- Quality gate: review" : "- Quality gate: ok",
            string.Empty,
            visualFindings.Count == 0 ? "Visual smoke: ok" : "Visual smoke findings:"
        };
        reportLines.AddRange(visualFindings.Select(finding => $"- {finding.Severity}: {finding.Message}"));
        reportLines.AddRange(new[]
        {
            string.Empty,
            validationErrors.Count == 0 ? "Validation: ok" : "Validation errors:"
        });
        reportLines.AddRange(validationErrors.Select(error => $"- {error}"));
        var report = string.Join(Environment.NewLine, reportLines);
        _outputStore.SaveText(workflow.WorkflowId, "test-report.md", report, "test-report", new { });

        if (passed)
        {
            Database.UpdateWorkflow(workflow.WorkflowId, command =>
            {
                command.CommandText = """
                    UPDATE workflows
                    SET status = $status,
                        current_step = $current_step,
                        last_error = NULL,
                        updated_at = $updated_at
                    WHERE workflow_id = $workflow_id
                    """;
                command.Parameters.AddWithValue("$status", WorkflowStatuses.Tested);
                command.Parameters.AddWithValue("$current_step", "validated");
                command.Parameters.AddWithValue("$updated_at", Database.NowIso());
            });

            var payload = JsonSerializer.SerializeToElement(new
            {
                workflowId = workflow.WorkflowId,
                report
            });

            var outEvent = new EventEnvelope(
                Guid.NewGuid().ToString("N"),
                EventTypes.TestExecutionPassed,
                eventEnvelope.CorrelationId,
                eventEnvelope.EventId,
                workflow.TenantId,
                workflow.MunicipalityId,
                workflow.ModelDefinitionId,
                workflow.WorkflowId,
                ServiceNames.Tester,
                ServiceNames.Orchestrator,
                DateTimeOffset.UtcNow,
                payload);

            Database.InsertEvent(outEvent);
            Database.InsertAudit(ServiceNames.Tester, "tests_passed", workflow.WorkflowId, eventEnvelope.EventId, new { report });
            Database.InsertAudit(ServiceNames.Tester, "event_published", workflow.WorkflowId, outEvent.EventId, new { outEvent.EventType });
            return Task.CompletedTask;
        }

        PublishFailure(eventEnvelope, workflow, $"Generated web page did not satisfy validation: {string.Join("; ", validationErrors)}", recoverable: true);
        return Task.CompletedTask;
    }

    private static QualityScore ScoreGeneratedPage(string content, string pageSpecJson, IReadOnlyList<string> validationErrors)
    {
        var spec = ReadSpec(pageSpecJson);
        var layout = 100;
        if (!content.Contains("<style", StringComparison.OrdinalIgnoreCase)) layout -= 30;
        if (!HasUiStructure(content)) layout -= 25;
        if (content.Contains("position:absolute", StringComparison.OrdinalIgnoreCase)) layout -= 15;
        if (content.Contains("<ul>", StringComparison.OrdinalIgnoreCase) && content.Length < 4500) layout -= 30;
        if (content.Contains("<li><a href", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("display:grid", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("display: grid", StringComparison.OrdinalIgnoreCase))
        {
            layout -= 30;
        }

        var pageTypeMatch = 100;
        if (spec.PageType.Contains("login", StringComparison.OrdinalIgnoreCase) && content.Contains("<table", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 45;
        if (spec.PageType.Contains("login", StringComparison.OrdinalIgnoreCase) && !content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 45;
        if (spec.PageType.Contains("dashboard", StringComparison.OrdinalIgnoreCase) && content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 55;
        if (spec.PageType.Contains("dashboard", StringComparison.OrdinalIgnoreCase) && !content.Contains("<table", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 30;
        if (spec.PageType.Contains("form", StringComparison.OrdinalIgnoreCase) && !content.Contains("<form", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 40;
        if (spec.PageType.Contains("form", StringComparison.OrdinalIgnoreCase) && content.Contains("<table", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 45;
        if (spec.PageType.Contains("form", StringComparison.OrdinalIgnoreCase) && !content.Contains("<textarea", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 25;
        if (spec.PageType.Contains("overview", StringComparison.OrdinalIgnoreCase) && !content.Contains("<table", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 45;
        if (spec.PageType.Contains("overview", StringComparison.OrdinalIgnoreCase) && content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 45;
        if (spec.PageType.Contains("detail", StringComparison.OrdinalIgnoreCase) && !content.Contains("Status", StringComparison.OrdinalIgnoreCase)) pageTypeMatch -= 35;

        var completeness = 100;
        foreach (var error in validationErrors)
        {
            completeness -= error.Contains("missing", StringComparison.OrdinalIgnoreCase) ? 12 : 8;
        }

        var professional = 100;
        if (content.Contains("Jan Doe", StringComparison.OrdinalIgnoreCase)) professional -= 20;
        if (content.Contains("Lorem", StringComparison.OrdinalIgnoreCase)) professional -= 20;
        if (content.Contains("Implementation Plan", StringComparison.OrdinalIgnoreCase)) professional -= 50;
        if (ContainsFeedbackLeak(content)) professional -= 45;
        if (content.Length < 4500) professional -= 15;

        var domainFit = 85;
        if (!string.IsNullOrWhiteSpace(spec.Title) && content.Contains(spec.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "", StringComparison.OrdinalIgnoreCase))
        {
            domainFit += 10;
        }
        if (!string.IsNullOrWhiteSpace(spec.PrimaryEntity)
            && !IsGenericEntity(spec.PrimaryEntity)
            && !content.Contains(spec.PrimaryEntity, StringComparison.OrdinalIgnoreCase))
        {
            domainFit -= 25;
        }
        if (content.Contains("Vergunning", StringComparison.OrdinalIgnoreCase) && pageSpecJson.Contains("vergunning", StringComparison.OrdinalIgnoreCase)) domainFit += 5;
        if (content.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase) && pageSpecJson.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase)) domainFit += 5;

        layout = ClampScore(layout);
        domainFit = ClampScore(domainFit);
        pageTypeMatch = ClampScore(pageTypeMatch);
        professional = ClampScore(professional);
        completeness = ClampScore(completeness);
        var total = (layout + domainFit + pageTypeMatch + professional + completeness) / 5;
        return new QualityScore(total, layout, domainFit, pageTypeMatch, professional, completeness);
    }

    private static int ClampScore(int value) => Math.Max(0, Math.Min(100, value));

    private static string QualityLabel(int value)
    {
        return value >= 82 ? "ok" : value >= 70 ? "review" : "check nodig";
    }

    private static IReadOnlyList<VisualFinding> ValidateVisualSmoke(string content)
    {
        var findings = new List<VisualFinding>();
        var bodyText = StripTags(content).Trim();
        if (bodyText.Length < 280)
        {
            findings.Add(new VisualFinding("error", "pagina lijkt leeg of bijna leeg"));
        }

        if (!content.Contains("<style", StringComparison.OrdinalIgnoreCase)
            || !content.Contains("display:", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new VisualFinding("error", "pagina lijkt default browserstijl te gebruiken"));
        }

        if (!content.Contains("<h1", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("<h2", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new VisualFinding("error", "pagina mist een duidelijke hoofdheading"));
        }

        if (content.Contains("width: 100vw", StringComparison.OrdinalIgnoreCase)
            || content.Contains("min-width: 1200", StringComparison.OrdinalIgnoreCase)
            || content.Contains("min-width:1200", StringComparison.OrdinalIgnoreCase)
            || content.Contains("overflow-x: scroll", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new VisualFinding("warning", "mogelijke horizontale scroll door vaste breedtes"));
        }

        if (content.Contains("position:absolute", StringComparison.OrdinalIgnoreCase)
            || content.Contains("position: absolute", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new VisualFinding("warning", "absolute positioning kan overlap veroorzaken"));
        }

        if (content.Contains("<li><a href", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("display:grid", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("display: grid", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new VisualFinding("error", "pagina lijkt een kale navigatielijst zonder layout"));
        }

        var cardCount = CountOccurrences(content, "class=\"card", StringComparison.OrdinalIgnoreCase);
        if (cardCount >= 3 && bodyText.Length < 900)
        {
            findings.Add(new VisualFinding("warning", "veel kaarten met weinig inhoud, mogelijk te veel witruimte"));
        }

        if (CountOccurrences(content, "<br", StringComparison.OrdinalIgnoreCase) > 12)
        {
            findings.Add(new VisualFinding("warning", "veel line breaks, layout kan rommelig zijn"));
        }

        return findings;
    }

    private static string StripTags(string html)
    {
        var builder = new System.Text.StringBuilder();
        var inTag = false;
        foreach (var character in html)
        {
            if (character == '<')
            {
                inTag = true;
                builder.Append(' ');
                continue;
            }

            if (character == '>')
            {
                inTag = false;
                continue;
            }

            if (!inTag)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static int CountOccurrences(string content, string value, StringComparison comparison)
    {
        var count = 0;
        var index = 0;
        while ((index = content.IndexOf(value, index, comparison)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static List<string> ValidateGeneratedPage(string content, string pageSpecJson)
    {
        var errors = new List<string>();
        if (!content.Contains("<html", StringComparison.OrdinalIgnoreCase)) errors.Add("missing html tag");
        if (!content.Contains("<body", StringComparison.OrdinalIgnoreCase)) errors.Add("missing body tag");
        if (!content.Contains("</html>", StringComparison.OrdinalIgnoreCase)) errors.Add("missing closing html tag");
        if (!content.Contains("<style", StringComparison.OrdinalIgnoreCase)) errors.Add("missing inline CSS");
        if (!content.Contains("name=\"viewport\"", StringComparison.OrdinalIgnoreCase)) errors.Add("missing responsive viewport meta tag");
        if (content.Length < 2500) errors.Add("generated page is too small");
        if (!HasUiStructure(content)) errors.Add("missing recognizable UI structure");
        errors.AddRange(ValidateHtmlCssSanity(content));
        if (content.Contains("Implementation Plan", StringComparison.OrdinalIgnoreCase)
            || content.Contains("implementatieplan", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("contains plan text instead of UI");
        }
        if (ContainsFeedbackLeak(content))
        {
            errors.Add("feedback or repair instruction is visible in the generated page");
        }
        if (content.Contains("<ul>", StringComparison.OrdinalIgnoreCase) && content.Length < 4500)
        {
            errors.Add("looks like a simple navigation list instead of a page");
        }

        var spec = ReadSpec(pageSpecJson);
        var pageType = spec.PageType.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(spec.PrimaryEntity)
            && !IsGenericEntity(spec.PrimaryEntity)
            && !content.Contains(spec.PrimaryEntity, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"page does not visibly use primary entity '{spec.PrimaryEntity}'");
        }

        if (pageType.Contains("login"))
        {
            Require(content, errors, "<form", "login page missing form");
            Require(content, errors, "type=\"password\"", "login page missing password field");
            Require(content, errors, "Inloggen", "login page missing login action");
            Require(content, errors, "Wachtwoord", "login page missing password label");
            if (content.Contains("<table", StringComparison.OrdinalIgnoreCase)
                || content.Contains("KPI", StringComparison.OrdinalIgnoreCase)
                || content.Contains("class=\"dashboard", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("login page contains dashboard/table elements");
            }
            if (pageSpecJson.Contains("Geen foutmelding", StringComparison.OrdinalIgnoreCase)
                && content.Contains("foutmelding", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("login page shows error message while spec says not to");
            }
        }
        else if (pageType.Contains("dashboard"))
        {
            Require(content, errors, "<table", "dashboard missing table");
            Require(content, errors, "<button", "dashboard missing actions");
            Require(content, errors, "Status", "dashboard missing status");
            Require(content, errors, "<nav", "dashboard missing navigation");
            if (content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)
                || content.Contains("Wachtwoord", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("dashboard contains login fields");
            }
        }
        else if (pageType.Contains("overview"))
        {
            Require(content, errors, "<table", "overview missing data table");
            Require(content, errors, "<select", "overview missing filters");
            Require(content, errors, "<button", "overview missing row/actions");
            if (content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("overview contains login fields");
            }
        }
        else if (pageType.Contains("form"))
        {
            Require(content, errors, "<form", "form page missing form");
            Require(content, errors, "<input", "form page missing inputs");
            Require(content, errors, "<textarea", "form page missing textarea");
            Require(content, errors, "<button", "form page missing submit/action button");
            Require(content, errors, "Verzenden", "form page missing send action");
            if (content.Contains("<table", StringComparison.OrdinalIgnoreCase)
                || content.Contains("KPI", StringComparison.OrdinalIgnoreCase)
                || content.Contains("class=\"dashboard", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("form page contains dashboard/table elements");
            }
        }
        else if (pageType.Contains("detail"))
        {
            Require(content, errors, "<section", "detail page missing sections");
            Require(content, errors, "<button", "detail page missing actions");
            Require(content, errors, "Status", "detail page missing status context");
            if (content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("detail page contains login fields");
            }
        }

        return errors;
    }

    private static IReadOnlyList<string> ValidateHtmlCssSanity(string content)
    {
        var errors = new List<string>();
        foreach (var tag in new[] { "html", "head", "body", "main", "section", "form", "table" })
        {
            var opens = CountOccurrences(content, $"<{tag}", StringComparison.OrdinalIgnoreCase);
            var closes = CountOccurrences(content, $"</{tag}>", StringComparison.OrdinalIgnoreCase);
            if (closes > opens)
            {
                errors.Add($"too many closing {tag} tags");
            }
            else if (opens > 0 && tag is "html" or "head" or "body" && closes == 0)
            {
                errors.Add($"missing closing {tag} tag");
            }
        }

        var inputCount = CountOccurrences(content, "<input", StringComparison.OrdinalIgnoreCase);
        var labelCount = CountOccurrences(content, "<label", StringComparison.OrdinalIgnoreCase);
        if (inputCount > 0 && labelCount < Math.Min(inputCount, 3))
        {
            errors.Add("not enough labels for form inputs");
        }

        var styleStart = content.IndexOf("<style", StringComparison.OrdinalIgnoreCase);
        var styleEnd = content.IndexOf("</style>", StringComparison.OrdinalIgnoreCase);
        if (styleStart >= 0 && styleEnd > styleStart)
        {
            var css = content[styleStart..styleEnd];
            if (CountOccurrences(css, "{", StringComparison.Ordinal) != CountOccurrences(css, "}", StringComparison.Ordinal))
            {
                errors.Add("CSS brace count is unbalanced");
            }
        }

        return errors;
    }

    private static void Require(string content, List<string> errors, string marker, string message)
    {
        if (!content.Contains(marker, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(message);
        }
    }

    private static PageSpecSummary ReadSpec(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new PageSpecSummary("unknown", string.Empty, string.Empty);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var pageType = root.TryGetProperty("PageType", out var pageTypePascal)
                ? pageTypePascal.GetString()
                : root.TryGetProperty("pageType", out var pageTypeCamel)
                    ? pageTypeCamel.GetString()
                    : "unknown";
            var title = root.TryGetProperty("Title", out var titlePascal)
                ? titlePascal.GetString()
                : root.TryGetProperty("title", out var titleCamel)
                    ? titleCamel.GetString()
                    : string.Empty;
            var primaryEntity = root.TryGetProperty("PrimaryEntity", out var primaryEntityPascal)
                ? primaryEntityPascal.GetString()
                : root.TryGetProperty("primaryEntity", out var primaryEntityCamel)
                    ? primaryEntityCamel.GetString()
                    : string.Empty;
            return new PageSpecSummary(pageType ?? "unknown", title ?? string.Empty, primaryEntity ?? string.Empty);
        }
        catch
        {
            return new PageSpecSummary("unknown", string.Empty, string.Empty);
        }
    }

    private static bool HasUiStructure(string content)
    {
        string[] markers =
        [
            "<main",
            "<section",
            "<form",
            "<button",
            "<table",
            "<nav",
            "<header",
            "<style",
            "<article",
            "<a ",
            "class=\"card",
            "class='card",
            "class=\"container",
            "class='container",
            "class=\"dashboard",
            "class='dashboard"
        ];
        return markers.Any(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasDashboardQuality(string content)
    {
        if (!content.Contains("dashboard", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] requiredMarkers =
        [
            "<table",
            "<button",
            "Status",
            "Behandelaar",
            "Archivaris"
        ];

        return requiredMarkers.Count(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase)) >= 4
            && !content.Contains("Implementation Plan", StringComparison.OrdinalIgnoreCase)
            && !content.Contains("implementatieplan", StringComparison.OrdinalIgnoreCase)
            && !(content.Contains("<ul>", StringComparison.OrdinalIgnoreCase) && content.Length < 4500);
    }

    private void PublishFailure(EventEnvelope sourceEvent, WorkflowSnapshot workflow, string reason, bool recoverable)
    {
        Database.UpdateWorkflow(workflow.WorkflowId, command =>
        {
            command.CommandText = """
                UPDATE workflows
                SET status = $status,
                    current_step = $current_step,
                    last_error = $last_error,
                    updated_at = $updated_at
                WHERE workflow_id = $workflow_id
                """;
            command.Parameters.AddWithValue("$status", WorkflowStatuses.Failed);
            command.Parameters.AddWithValue("$current_step", "testing_failed");
            command.Parameters.AddWithValue("$last_error", reason);
            command.Parameters.AddWithValue("$updated_at", Database.NowIso());
        });

        var payload = JsonSerializer.SerializeToElement(new
        {
            workflowId = workflow.WorkflowId,
            reason,
            recoverable
        });

        var outEvent = new EventEnvelope(
            Guid.NewGuid().ToString("N"),
            EventTypes.TestExecutionFailed,
            sourceEvent.CorrelationId,
            sourceEvent.EventId,
            workflow.TenantId,
            workflow.MunicipalityId,
            workflow.ModelDefinitionId,
            workflow.WorkflowId,
            ServiceNames.Tester,
            ServiceNames.Orchestrator,
            DateTimeOffset.UtcNow,
            payload);

        Database.InsertEvent(outEvent);
        Database.InsertAudit(ServiceNames.Tester, "tests_failed", workflow.WorkflowId, sourceEvent.EventId, new { reason, recoverable });
        Database.InsertAudit(ServiceNames.Tester, "event_published", workflow.WorkflowId, outEvent.EventId, new { outEvent.EventType });
    }

    private static bool ContainsFeedbackLeak(string content)
    {
        var bodyText = StripTags(content).ToLowerInvariant();
        string[] leakMarkers =
        [
            "herstel automatisch op basis van de kwaliteitscheck",
            "behoud exact het paginatype",
            "los validatiefouten op",
            "quality gate",
            "nieuwste feedback",
            "regenerate",
            "maak de pagina opnieuw",
            "deze feedback is leidend"
        ];

        return leakMarkers.Any(marker => bodyText.Contains(marker, StringComparison.Ordinal));
    }

    private static bool IsGenericEntity(string value)
    {
        return value.Equals("Zaak", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Aanvraag", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Pagina", StringComparison.OrdinalIgnoreCase)
            || value.Equals("MedewerkerLogin", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Werkvoorraad", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record PageSpecSummary(string PageType, string Title, string PrimaryEntity);

    private sealed record QualityScore(int TotalScore, int Layout, int DomainFit, int PageTypeMatch, int ProfessionalFeel, int Completeness);

    private sealed record VisualFinding(string Severity, string Message);
}
