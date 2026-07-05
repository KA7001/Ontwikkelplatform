using Microsoft.Extensions.Hosting;
using System.Text.Json;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddSingleton(sp => new FileOutputStore(sp.GetRequiredService<SqliteDatabase>()));
builder.Services.AddSingleton<LocalGitStore>();
builder.Services.AddSingleton<ProviderAdapterFactory>();
builder.Services.AddHostedService<CoderWorker>();

var host = builder.Build();
host.Run();

sealed class CoderWorker : PollingEventWorker
{
    private static readonly string[] EventSet = [EventTypes.CodeGenerationRequested];
    private readonly FileOutputStore _outputStore;
    private readonly LocalGitStore _localGitStore;
    private readonly ProviderAdapterFactory _providerFactory;

    public CoderWorker(SqliteDatabase database, FileOutputStore outputStore, LocalGitStore localGitStore, ProviderAdapterFactory providerFactory) : base(database)
    {
        _outputStore = outputStore;
        _localGitStore = localGitStore;
        _providerFactory = providerFactory;
    }

    protected override string ServiceName => ServiceNames.Coder;
    protected override IReadOnlyCollection<string> SubscribedEventTypes => EventSet;

    protected override async Task HandleEventAsync(EventEnvelope eventEnvelope, CancellationToken cancellationToken)
    {
        var workflow = Database.GetWorkflow(eventEnvelope.WorkflowId)
            ?? throw new InvalidOperationException($"Workflow {eventEnvelope.WorkflowId} not found.");
        var modelDefinition = Database.GetModelDefinition(workflow.ModelDefinitionId);

        var provider = _providerFactory.Get(workflow.Provider);
        var planText = eventEnvelope.Payload.GetProperty("planText").GetString() ?? string.Empty;
        var feedback = TryGetPayloadString(eventEnvelope.Payload, "feedback");
        var pageSpecPatch = TryGetPayloadString(eventEnvelope.Payload, "pageSpecPatch");
        var modelJson = modelDefinition?.ModelJson ?? string.Empty;
        var configJson = modelDefinition?.ConfigJson ?? string.Empty;
        var generationContext = BuildGenerationContext(modelJson, configJson, planText, feedback, pageSpecPatch);
        var pageContract = InferPageSpec(workflow.ModelName, generationContext);
        var specPrompt = JsonSerializer.Serialize(new
        {
            workflow.WorkflowId,
            workflow.ModelName,
            lockedPageType = pageContract.PageType,
            lockedPrimaryEntity = pageContract.PrimaryEntity,
            lockedDomain = pageContract.Domain,
            originalModelJson = modelJson,
            originalConfigJson = configJson,
            generationContext,
            feedback,
            pageSpecPatch,
            planText,
            expectedOutput = "PageSpec JSON only",
            instruction = "Create a structured PageSpec for the requested page. The lockedPageType is a hard contract: do not change it. Feedback may change copy, fields, color, density and emphasis, but not the page type. Never copy user feedback literally into the title; title must be a short page name like Aanvraagformulier, Zaakoverzicht or Vernietigingstaken Dashboard.",
            schema = new
            {
                pageType = "dashboard | login | form | overview | detail",
                title = "short Dutch page title, not feedback text",
                domain = "business domain",
                primaryEntity = "main object",
                audience = "target user",
                primaryColor = "#123b66",
                requirements = new[] { "concrete UI requirement" },
                forbidden = new[] { "thing the renderer must not create" }
            }
        });
        _outputStore.SaveText(workflow.WorkflowId, "coder-page-spec-prompt.json", specPrompt, "prompt", new
        {
            provider = workflow.Provider,
            prompt = "page-spec"
        });

        var pageSpec = pageContract;
        try
        {
            var response = await provider.GenerateAsync(new ProviderRequest(
                specPrompt,
                "You convert product wishes into strict JSON PageSpec objects for Dutch government internal tools. Return JSON only. Do not return HTML, markdown, prose, or code fences. The locked page type is binding and may not be changed by feedback.",
                null,
                0.1,
                new Dictionary<string, string>
                {
                    ["workflowId"] = workflow.WorkflowId,
                    ["modelName"] = workflow.ModelName
                }), cancellationToken).ConfigureAwait(false);

            pageSpec = MergePageSpec(pageContract, TryParsePageSpec(response.Content));
        }
        catch
        {
            Database.InsertAudit(ServiceNames.Coder, "page_spec_provider_failed", workflow.WorkflowId, eventEnvelope.EventId, new { workflow.WorkflowId });
        }
        pageSpec = EnforcePageContract(pageContract, EnforceNewestIntent(pageSpec, generationContext), generationContext);

        var pageSpecJson = JsonSerializer.Serialize(pageSpec, new JsonSerializerOptions { WriteIndented = true });
        var pageBlueprint = BuildPageBlueprint(pageSpec);
        var pageBlueprintJson = JsonSerializer.Serialize(pageBlueprint, new JsonSerializerOptions { WriteIndented = true });
        var version = Database.ListArtifacts(workflow.WorkflowId).Count(artifact => artifact.ArtifactType == "web-page") + 1;
        var specArtifact = _outputStore.SaveText(workflow.WorkflowId, "page-spec.json", pageSpecJson, "page-spec", new { provider = provider.ProviderName });
        _outputStore.SaveText(workflow.WorkflowId, "page-blueprint.json", pageBlueprintJson, "page-blueprint", new { provider = provider.ProviderName, version });
        var codeContent = RenderPage(pageSpec, workflow.ModelName, generationContext);
        var contractErrors = ValidatePageContract(pageSpec, codeContent).ToList();
        if (!LooksLikeHtmlPage(codeContent) || IsWeakGeneratedPage(codeContent, generationContext) || contractErrors.Count > 0)
        {
            Database.InsertAudit(ServiceNames.Coder, "page_contract_rerender", workflow.WorkflowId, eventEnvelope.EventId, new
            {
                pageSpec.PageType,
                Errors = contractErrors
            });
            codeContent = GenerateStrictFallbackPage(pageSpec, workflow.ModelName, generationContext);
            contractErrors = ValidatePageContract(pageSpec, codeContent).ToList();
        }
        var contractCheckJson = JsonSerializer.Serialize(new
        {
            workflow.WorkflowId,
            pageSpec.PageType,
            pageSpec.PrimaryEntity,
            pageSpec.Domain,
            passed = contractErrors.Count == 0,
            errors = contractErrors
        }, new JsonSerializerOptions { WriteIndented = true });
        _outputStore.SaveText(workflow.WorkflowId, "page-contract-check.json", contractCheckJson, "page-contract-check", new { version });

        var testContent = string.Join(Environment.NewLine, new[]
        {
            "using System.IO;",
            "using Xunit;",
            string.Empty,
            "public sealed class ProgramSmokeTests",
            "{",
            "    [Fact]",
            "    public void GeneratedPageLooksLikeAWebPage()",
            "    {",
            "        var html = File.ReadAllText(\"index.html\");",
            "        Assert.Contains(\"<html\", html);",
            "        Assert.Contains(\"<body\", html);",
            "        Assert.Contains(\"</html>\", html);",
            "    }",
            "}"
        });

        var codeArtifact = _outputStore.SaveText(workflow.WorkflowId, "index.html", codeContent, "web-page", new { provider = provider.ProviderName });
        _outputStore.SaveText(workflow.WorkflowId, $"versions/v{version}/index.html", codeContent, "web-page-version", new { provider = provider.ProviderName, version });
        _outputStore.SaveText(workflow.WorkflowId, $"versions/v{version}/page-spec.json", pageSpecJson, "page-spec-version", new { provider = provider.ProviderName, version });
        _outputStore.SaveText(workflow.WorkflowId, "project/src/index.html", codeContent, "project-file", new { version });
        var projectReadme = BuildProjectReadme(workflow.ModelName, pageSpec);
        var visualSpec = BuildPlaywrightVisualSpec();
        _outputStore.SaveText(workflow.WorkflowId, "project/README.md", projectReadme, "project-file", new { version });
        _outputStore.SaveText(workflow.WorkflowId, "project/tests/visual.spec.js", visualSpec, "project-file", new { version, optional = true });
        var testArtifact = _outputStore.SaveText(workflow.WorkflowId, "GeneratedPageSmokeTests.cs", testContent, "test", new { provider = provider.ProviderName });
        var scmResult = _localGitStore.ExportWorkflowVersion(
            workflow.WorkflowId,
            version,
            pageSpec.PageType,
            new Dictionary<string, string>
            {
                ["src/index.html"] = codeContent,
                ["preview.html"] = codeContent,
                ["README.md"] = projectReadme,
                ["tests/visual.spec.js"] = visualSpec,
                ["tests/GeneratedPageSmokeTests.cs"] = testContent,
                ["meta/page-spec.json"] = pageSpecJson,
                ["meta/page-blueprint.json"] = pageBlueprintJson,
                ["meta/page-contract-check.json"] = contractCheckJson,
                ["meta/workflow.json"] = JsonSerializer.Serialize(new
                {
                    workflow.WorkflowId,
                    workflow.ModelName,
                    workflow.TenantId,
                    workflow.MunicipalityId,
                    provider = provider.ProviderName,
                    version,
                    generatedAtUtc = DateTimeOffset.UtcNow
                }, new JsonSerializerOptions { WriteIndented = true })
            },
            new
            {
                workflow.WorkflowId,
                workflow.ModelName,
                pageSpec.PageType,
                pageSpec.Domain,
                pageSpec.PrimaryEntity,
                provider = provider.ProviderName,
                version
            });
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
            scmResult.Message
        }, new JsonSerializerOptions { WriteIndented = true });
        _outputStore.SaveText(workflow.WorkflowId, "scm-export.json", scmExportJson, "scm-export", new { version, scmResult.GitAvailable, scmResult.Committed, scmResult.CommitHash, scmResult.RemoteConfigured, scmResult.Pushed, scmResult.Branch, scmResult.Category, scmResult.GitHubPath, scmResult.PreviewPath });
        Database.InsertAudit(ServiceNames.Coder, "code_generated", workflow.WorkflowId, eventEnvelope.EventId, new { specArtifactPath = specArtifact.ArtifactPath, codeArtifactPath = codeArtifact.ArtifactPath, testArtifactPath = testArtifact.ArtifactPath });
        Database.InsertAudit(ServiceNames.Coder, "scm_exported", workflow.WorkflowId, eventEnvelope.EventId, new { version, scmRelativePath, scmResult.GitAvailable, scmResult.Committed, scmResult.CommitHash, scmResult.RemoteConfigured, scmResult.Pushed, scmResult.Branch, scmResult.Category, scmResult.GitHubPath, scmResult.PreviewPath });

        var payload = JsonSerializer.SerializeToElement(new
        {
            workflowId = workflow.WorkflowId,
            artifactPath = codeArtifact.ArtifactPath,
            testArtifactPath = testArtifact.ArtifactPath,
            provider = provider.ProviderName
        });

        var outEvent = new EventEnvelope(
            Guid.NewGuid().ToString("N"),
            EventTypes.CodeGenerationCompleted,
            eventEnvelope.CorrelationId,
            eventEnvelope.EventId,
            workflow.TenantId,
            workflow.MunicipalityId,
            workflow.ModelDefinitionId,
            workflow.WorkflowId,
            ServiceNames.Coder,
            ServiceNames.Orchestrator,
            DateTimeOffset.UtcNow,
            payload);

        Database.InsertEvent(outEvent);
        Database.InsertAudit(ServiceNames.Coder, "event_published", workflow.WorkflowId, outEvent.EventId, new { outEvent.EventType });
    }

    private static bool LooksLikeHtmlPage(string content)
    {
        return content.Contains("<html", StringComparison.OrdinalIgnoreCase)
            && content.Contains("<body", StringComparison.OrdinalIgnoreCase)
            && content.Contains("</html>", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildProjectReadme(string modelName, PageSpec spec)
    {
        return $"""
            # {modelName}

            Gegenereerde projectexport uit Visma Circle AI Ontwikkelplatform PoC.

            ## Pagina

            - Type: {spec.PageType}
            - Domein: {spec.Domain}
            - Hoofdobject: {spec.PrimaryEntity}
            - Doelgroep: {spec.Audience}

            ## Bestanden

            - `src/index.html`: complete gegenereerde HTML/CSS pagina
            - `tests/visual.spec.js`: optionele Playwright screenshot/sanity test
            - `page-spec.json`: contract waarmee de pagina gemaakt is
            - `test-report.md`: kwaliteitscontrole van TesterAgent

            Open `src/index.html` in een browser om de pagina los te bekijken.
            """;
    }

    private static string BuildPlaywrightVisualSpec()
    {
        return """
            import { test, expect } from '@playwright/test';

            test('generated page is visually usable', async ({ page }) => {
              await page.goto('../src/index.html');
              await expect(page.locator('body')).toBeVisible();
              await expect(page.locator('body')).not.toHaveText(/Implementation Plan|implementatieplan/i);
              const horizontalOverflow = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth + 4);
              expect(horizontalOverflow).toBeFalsy();
              await page.screenshot({ path: 'generated-page.png', fullPage: true });
            });
            """;
    }

    private static string RenderKpiCard(string label, string value, string note = "")
    {
        var noteMarkup = string.IsNullOrWhiteSpace(note) ? string.Empty : $"<div class=\"kpi-note\">{EscapeHtml(note)}</div>";
        return $"<article class=\"card\"><div class=\"kpi-label\">{EscapeHtml(label)}</div><div class=\"kpi-value\">{EscapeHtml(value)}</div>{noteMarkup}</article>";
    }

    private static string RenderActionButton(string label, string cssClass = "")
    {
        var classAttribute = string.IsNullOrWhiteSpace(cssClass) ? string.Empty : $" class=\"{EscapeHtml(cssClass)}\"";
        return $"<button{classAttribute} type=\"button\">{EscapeHtml(label)}</button>";
    }

    private static string RenderStatusBadge(string label, string cssClass)
    {
        return $"<span class=\"badge {EscapeHtml(cssClass)}\">{EscapeHtml(label)}</span>";
    }

    private static string RenderDetailRow(string label, string value)
    {
        return $"<div class=\"detail-row\"><span>{EscapeHtml(label)}</span><span>{EscapeHtml(value)}</span></div>";
    }

    private static void ApplySampleNames(string content, ref string firstName, ref string secondName, ref string thirdName, ref string fourthName)
    {
        var names = ExtractSampleNames(content);
        if (names.Count > 0)
        {
            firstName = names[0];
        }
        if (names.Count > 1)
        {
            secondName = names[1];
        }
        if (names.Count > 2)
        {
            thirdName = names[2];
        }
        if (names.Count > 3)
        {
            fourthName = names[3];
        }
    }

    private static IReadOnlyList<string> ExtractSampleNames(string content)
    {
        var marker = content.IndexOf("\"sampleData\"", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return [];
        }

        var start = content.IndexOf('[', marker);
        var end = start < 0 ? -1 : content.IndexOf(']', start);
        if (start < 0 || end <= start)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(content[start..(end + 1)]);
            return document.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .Select(item => item.Split('|')[0].Trim())
                .Where(item => item.Length >= 3 && !item.StartsWith("Gebruik ", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string EscapeHtml(string value)
    {
        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
    }

    private static string TryGetPayloadString(JsonElement payload, string propertyName)
    {
        return payload.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;
    }

    private static PageSpec InferPageSpec(string modelName, string context)
    {
        var lower = context.ToLowerInvariant();
        var explicitPageType = ExtractExplicitPageType(lower);
        var hasExplicitPageType = !string.IsNullOrWhiteSpace(explicitPageType);
        var pageType = hasExplicitPageType ? explicitPageType : "dashboard";
        if (!hasExplicitPageType && WantsLogin(context))
        {
            pageType = "login";
        }
        else if (!hasExplicitPageType && lower.Contains("formulier"))
        {
            pageType = "form";
        }
        else if (!hasExplicitPageType
            && (lower.Contains("zaakdetail")
            || lower.Contains("detailpagina"))
            )
        {
            pageType = "detail";
        }
        else if (!hasExplicitPageType
            && (lower.Contains("overzicht")
            || lower.Contains("case list")
            || lower.Contains("\"pagetype\":\"case list\"")
            || lower.Contains("\"pagetype\": \"case list\"")))
        {
            pageType = "overview";
        }

        var primaryEntity = "Zaak";
        var domain = "gemeentelijke dienstverlening";
        var title = modelName;

        if (lower.Contains("vernietigingstaak"))
        {
            primaryEntity = "Vernietigingstaak";
            domain = "archiefbeheer";
        }
        else if (lower.Contains("vergunninghouder"))
        {
            primaryEntity = "Vergunninghouder";
            domain = "vergunningverlening";
        }
        else if (lower.Contains("vergunning"))
        {
            primaryEntity = "Vergunningaanvraag";
            domain = "vergunningverlening";
        }

        if (pageType == "login")
        {
            primaryEntity = "MedewerkerLogin";
            domain = "toegangsbeheer";
            title = modelName.Contains("login", StringComparison.OrdinalIgnoreCase) ? modelName : "Medewerker Login";
        }
        else
        {
            title = DefaultTitleFor(pageType, primaryEntity);
        }

        var requirements = new List<string>
        {
            "Gebruik een professionele, rustige gemeentelijke interface.",
            "Gebruik realistische Nederlandse voorbeelddata.",
            "Voorkom lege panelen, overlap en horizontale paginascroll."
        };
        var forbidden = WantsDashboard(context) ? new List<string> { "Geen loginpagina" } : new List<string>();
        AddPageTypeRules(pageType, ref title, ref primaryEntity, requirements, forbidden);

        return new PageSpec(
            pageType,
            title,
            domain,
            primaryEntity,
            lower.Contains("inwoner") ? "inwoner" : "gemeente medewerker",
            GetPrimaryColor(context),
            requirements.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            forbidden.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static PageSpec? TryParsePageSpec(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var json = StripMarkdownFence(content).Trim();
        var objectStart = json.IndexOf('{');
        var objectEnd = json.LastIndexOf('}');
        if (objectStart >= 0 && objectEnd > objectStart)
        {
            json = json[objectStart..(objectEnd + 1)];
        }

        try
        {
            return JsonSerializer.Deserialize<PageSpec>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return null;
        }
    }

    private static PageSpec MergePageSpec(PageSpec fallback, PageSpec? generated)
    {
        if (generated is null)
        {
            return fallback;
        }

        var pageType = NormalizePageType(string.IsNullOrWhiteSpace(fallback.PageType) ? generated.PageType : fallback.PageType);
        var domain = string.IsNullOrWhiteSpace(generated.Domain) ? fallback.Domain : generated.Domain;
        var primaryEntity = string.IsNullOrWhiteSpace(generated.PrimaryEntity) ? fallback.PrimaryEntity : generated.PrimaryEntity;
        var title = CleanPageTitle(generated.Title, pageType, primaryEntity, fallback.Title);
        var audience = string.IsNullOrWhiteSpace(generated.Audience) ? fallback.Audience : generated.Audience;
        var primaryColor = string.IsNullOrWhiteSpace(generated.PrimaryColor) ? fallback.PrimaryColor : generated.PrimaryColor;

        var requirements = generated.Requirements ?? [];
        var forbidden = generated.Forbidden ?? [];

        return new PageSpec(
            pageType,
            title,
            domain,
            primaryEntity,
            audience,
            primaryColor,
            requirements.Count > 0 ? requirements : fallback.Requirements,
            forbidden.Count > 0 ? forbidden : fallback.Forbidden);
    }

    private static string NormalizePageType(string pageType)
    {
        if (string.IsNullOrWhiteSpace(pageType))
        {
            return "dashboard";
        }

        if (pageType.Equals("case list", StringComparison.OrdinalIgnoreCase)
            || pageType.Equals("list", StringComparison.OrdinalIgnoreCase)
            || pageType.Equals("zaakoverzicht", StringComparison.OrdinalIgnoreCase))
        {
            return "overview";
        }

        if (pageType.Equals("formulier", StringComparison.OrdinalIgnoreCase))
        {
            return "form";
        }

        if (pageType.Equals("inlogpagina", StringComparison.OrdinalIgnoreCase))
        {
            return "login";
        }

        return pageType;
    }

    private static PageSpec EnforceNewestIntent(PageSpec spec, string context)
    {
        var lower = context.ToLowerInvariant();
        var newest = ExtractNewestInstruction(context);
        var intentLower = string.IsNullOrWhiteSpace(newest) ? lower : newest.ToLowerInvariant();
        var pageType = NormalizePageType(spec.PageType);
        var primaryEntity = spec.PrimaryEntity;
        var domain = spec.Domain;
        var title = spec.Title;
        var forbidden = spec.Forbidden?.ToList() ?? [];
        var requirements = spec.Requirements?.ToList() ?? [];
        var lockedPageType = ExtractExplicitPageType(lower);

        var saysNoLogin = intentLower.Contains("geen login") || intentLower.Contains("geen inlog") || intentLower.Contains("niet login") || intentLower.Contains("niet inlog");
        if (!string.IsNullOrWhiteSpace(lockedPageType))
        {
            pageType = lockedPageType;
            if (!pageType.Equals("login", StringComparison.OrdinalIgnoreCase))
            {
                forbidden.Add("Geen loginpagina of wachtwoordformulier maken.");
            }
        }
        else if (saysNoLogin && pageType.Equals("login", StringComparison.OrdinalIgnoreCase))
        {
            pageType = intentLower.Contains("dashboard") ? "dashboard" : "overview";
            forbidden.Add("Geen loginpagina of wachtwoordformulier maken.");
        }
        else if ((WantsLogin(newest) || HasExplicitPageType(lower, "login")) && !saysNoLogin)
        {
            pageType = "login";
            primaryEntity = primaryEntity.Contains("Login", StringComparison.OrdinalIgnoreCase) ? primaryEntity : "MedewerkerLogin";
            domain = string.IsNullOrWhiteSpace(domain) ? "toegangsbeheer" : domain;
        }
        else if (WantsForm(context))
        {
            pageType = "form";
            title = title.Contains("Formulier", StringComparison.OrdinalIgnoreCase) ? title : "Aanvraagformulier";
            primaryEntity = primaryEntity.Equals("Zaak", StringComparison.OrdinalIgnoreCase) ? "Aanvraag" : primaryEntity;
            requirements.Add("Maak een geleid formulier met invoervelden, bijlagen, controle en verzendactie.");
            requirements.Add("Gebruik een formulier als hoofdscherm, geen dashboard.");
            forbidden.Add("Geen dashboard maken.");
            forbidden.Add("Geen KPI-kaarten maken.");
            forbidden.Add("Geen datatabel als hoofdscherm maken.");
        }
        else if (HasExplicitPageType(lower, "detail")
            || intentLower.Contains("zaakdetail")
            || intentLower.Contains("detailpagina"))
        {
            pageType = "detail";
            title = title.Contains("Detail", StringComparison.OrdinalIgnoreCase) ? title : "Zaakdetail";
            primaryEntity = primaryEntity.Equals("Zaak", StringComparison.OrdinalIgnoreCase) ? primaryEntity : "Zaak";
            requirements.Add("Maak een detailpagina met zaakheader, samenvatting, documenten, tijdlijn en acties.");
            forbidden.Add("Geen overzichtstabel als hoofdscherm maken.");
        }
        else if (HasExplicitPageType(lower, "overview")
            || intentLower.Contains("case list")
            || intentLower.Contains("overzicht")
            || intentLower.Contains("zaakoverzicht"))
        {
            pageType = "overview";
            title = title.Contains("Overzicht", StringComparison.OrdinalIgnoreCase) ? title : "Zaakoverzicht";
            primaryEntity = primaryEntity.Equals("Zaak", StringComparison.OrdinalIgnoreCase) ? primaryEntity : "Zaak";
            requirements.Add("Maak een overzichtspagina met filters en een brede zaken-tabel als hoofdelement.");
            forbidden.Add("Geen detailpagina als hoofdscherm maken.");
        }
        else if (intentLower.Contains("dashboard") || intentLower.Contains("kpi"))
        {
            pageType = "dashboard";
            requirements.Add("Maak een dashboard met KPI's, filters, tabel/detail en actieknoppen.");
        }

        if (intentLower.Contains("vergunninghouder") || lower.Contains("vergunninghouder"))
        {
            primaryEntity = "Vergunninghouder";
            domain = "vergunningverlening";
            title = title.Contains("Vergunninghouder", StringComparison.OrdinalIgnoreCase) ? title : "Vergunninghouders Dashboard";
        }
        else if (intentLower.Contains("vergunningaanvraag") || intentLower.Contains("vergunning") || lower.Contains("vergunningaanvraag"))
        {
            primaryEntity = "Vergunningaanvraag";
            domain = "vergunningverlening";
        }

        title = CleanPageTitle(title, pageType, primaryEntity, spec.Title);

        return new PageSpec(
            pageType,
            title,
            domain,
            primaryEntity,
            spec.Audience,
            spec.PrimaryColor,
            requirements.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            forbidden.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static PageSpec EnforcePageContract(PageSpec contract, PageSpec candidate, string context)
    {
        var lockedPageType = ExtractExplicitPageType(context.ToLowerInvariant());
        var pageType = NormalizePageType(string.IsNullOrWhiteSpace(lockedPageType) ? contract.PageType : lockedPageType);
        var primaryEntity = string.IsNullOrWhiteSpace(contract.PrimaryEntity) || contract.PrimaryEntity.Equals("Pagina", StringComparison.OrdinalIgnoreCase)
            ? candidate.PrimaryEntity
            : contract.PrimaryEntity;
        var domain = string.IsNullOrWhiteSpace(contract.Domain) ? candidate.Domain : contract.Domain;
        var audience = string.IsNullOrWhiteSpace(candidate.Audience) ? contract.Audience : candidate.Audience;
        var primaryColor = string.IsNullOrWhiteSpace(candidate.PrimaryColor) ? contract.PrimaryColor : candidate.PrimaryColor;
        var title = candidate.Title;
        var requirements = (candidate.Requirements ?? []).Concat(contract.Requirements ?? []).ToList();
        var forbidden = (candidate.Forbidden ?? []).Concat(contract.Forbidden ?? []).ToList();

        AddPageTypeRules(pageType, ref title, ref primaryEntity, requirements, forbidden);
        if (TitleConflictsWithPageType(title, pageType))
        {
            title = DefaultTitleFor(pageType, primaryEntity);
        }

        return new PageSpec(
            pageType,
            CleanPageTitle(title, pageType, primaryEntity, DefaultTitleFor(pageType, primaryEntity)),
            domain,
            primaryEntity,
            audience,
            primaryColor,
            requirements.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            forbidden.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static void AddPageTypeRules(string pageType, ref string title, ref string primaryEntity, List<string> requirements, List<string> forbidden)
    {
        switch (NormalizePageType(pageType).ToLowerInvariant())
        {
            case "login":
                primaryEntity = primaryEntity.Contains("Login", StringComparison.OrdinalIgnoreCase) ? primaryEntity : "MedewerkerLogin";
                requirements.Add("Maak een volledige loginpagina met e-mailadres, wachtwoord, primaire loginactie en herstel/helplinks.");
                requirements.Add("Gebruik een veilige portaalindeling, geen operationeel dashboard.");
                forbidden.Add("Geen dashboard maken.");
                forbidden.Add("Geen KPI-kaarten maken.");
                forbidden.Add("Geen datatabel als hoofdscherm maken.");
                break;
            case "form":
                if (primaryEntity.Equals("Zaak", StringComparison.OrdinalIgnoreCase) || primaryEntity.Equals("Pagina", StringComparison.OrdinalIgnoreCase))
                {
                    primaryEntity = "Aanvraag";
                }
                requirements.Add("Maak een geleid formulier met secties, invoervelden, validatie, bijlagen en verzendactie.");
                requirements.Add("Gebruik een formulier als hoofdscherm, geen dashboard of overzichtstabel.");
                forbidden.Add("Geen dashboard maken.");
                forbidden.Add("Geen KPI-kaarten maken.");
                forbidden.Add("Geen datatabel als hoofdscherm maken.");
                break;
            case "detail":
                if (primaryEntity.Equals("Pagina", StringComparison.OrdinalIgnoreCase))
                {
                    primaryEntity = "Zaak";
                }
                requirements.Add("Maak een detailpagina met header, metadata, gerelateerde items, tijdlijn en duidelijke acties.");
                forbidden.Add("Geen dashboard als hoofdscherm maken.");
                forbidden.Add("Geen loginformulier maken.");
                break;
            case "overview":
                if (primaryEntity.Equals("Pagina", StringComparison.OrdinalIgnoreCase))
                {
                    primaryEntity = "Zaak";
                }
                requirements.Add("Maak een overzichtspagina met filters, statustabs, brede datatabel, rij-acties en paginering.");
                forbidden.Add("Geen dashboard met KPI-strip als hoofdscherm maken.");
                forbidden.Add("Geen loginformulier maken.");
                break;
            default:
                requirements.Add("Maak een dashboard met KPI's, filters, tabel/detail en actieknoppen.");
                forbidden.Add("Geen loginpagina of wachtwoordformulier maken.");
                break;
        }

        if (TitleConflictsWithPageType(title, pageType))
        {
            title = DefaultTitleFor(pageType, primaryEntity);
        }
    }

    private static bool TitleConflictsWithPageType(string? title, string pageType)
    {
        if (string.IsNullOrWhiteSpace(title) || IsBadPageTitle(title))
        {
            return true;
        }

        var lower = title.ToLowerInvariant();
        return NormalizePageType(pageType).ToLowerInvariant() switch
        {
            "login" => lower.Contains("dashboard") || lower.Contains("formulier") || lower.Contains("overzicht") || lower.Contains("detail"),
            "form" => lower.Contains("dashboard") || lower.Contains("login") || lower.Contains("inlog") || lower.Contains("overzicht"),
            "detail" => lower.Contains("dashboard") || lower.Contains("login") || lower.Contains("formulier") || lower.Contains("overzicht"),
            "overview" => lower.Contains("dashboard") || lower.Contains("login") || lower.Contains("formulier") || lower.Contains("detail"),
            _ => lower.Contains("login") || lower.Contains("inlog") || lower.Contains("formulier")
        };
    }

    private static string ExtractNewestInstruction(string context)
    {
        const string startMarker = "Nieuwste feedback/opdracht:";
        const string endMarker = "PageSpec-aanpassingen:";
        var start = context.IndexOf(startMarker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return string.Empty;
        }

        start += startMarker.Length;
        var end = context.IndexOf(endMarker, start, StringComparison.OrdinalIgnoreCase);
        return end > start ? context[start..end].Trim() : context[start..].Trim();
    }

    private static string CleanPageTitle(string? candidate, string pageType, string primaryEntity, string fallbackTitle)
    {
        var fallback = IsBadPageTitle(fallbackTitle)
            ? DefaultTitleFor(pageType, primaryEntity)
            : fallbackTitle.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return fallback;
        }

        var title = candidate.Trim().Trim('"', '\'', '.', ':', ';');
        return IsBadPageTitle(title) ? fallback : title;
    }

    private static bool IsBadPageTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        if (trimmed.Length > 48 || trimmed.Contains('\n') || trimmed.Contains('\r'))
        {
            return true;
        }

        var lower = trimmed.ToLowerInvariant();
        string[] feedbackMarkers =
        [
            "maak ",
            "verbeter",
            "gebruik ",
            "zorg ",
            "voeg ",
            "laat ",
            "geen ",
            "niet ",
            "feedback",
            "opnieuw",
            "regenerate",
            "layout",
            "professioneler",
            "compacter",
            "verkeerd paginatype",
            "mist ",
            "ik wil",
            "ik liet"
        ];

        return feedbackMarkers.Any(marker => lower.Contains(marker, StringComparison.Ordinal));
    }

    private static string DefaultTitleFor(string pageType, string primaryEntity)
    {
        var normalized = NormalizePageType(pageType).ToLowerInvariant();
        if (primaryEntity.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase))
        {
            return normalized switch
            {
                "form" => "Vernietigingstaak formulier",
                "detail" => "Vernietigingstaak detail",
                "overview" => "Vernietigingstaken overzicht",
                "login" => "Medewerkerslogin",
                _ => "Vernietigingstaken Dashboard"
            };
        }

        if (primaryEntity.Contains("Vergunninghouder", StringComparison.OrdinalIgnoreCase))
        {
            return normalized switch
            {
                "form" => "Vergunninghouder formulier",
                "detail" => "Vergunninghouder detail",
                "overview" => "Vergunninghouders overzicht",
                "login" => "Medewerkerslogin",
                _ => "Vergunninghouders Dashboard"
            };
        }

        if (primaryEntity.Contains("Vergunningaanvraag", StringComparison.OrdinalIgnoreCase))
        {
            return normalized switch
            {
                "form" => "Vergunningaanvraagformulier",
                "detail" => "Vergunningaanvraag detail",
                "overview" => "Vergunningaanvragen overzicht",
                "login" => "Medewerkerslogin",
                _ => "Vergunningaanvragen Dashboard"
            };
        }

        return normalized switch
        {
            "login" => "Medewerkerslogin",
            "form" => "Aanvraagformulier",
            "detail" => "Zaakdetail",
            "overview" => "Zaakoverzicht",
            _ => "Dashboard"
        };
    }

    private static string RenderPage(PageSpec spec, string modelName, string context)
    {
        var renderContext = $"""
            {context}

            PageSpec:
            {JsonSerializer.Serialize(spec)}
            """;
        var pageType = NormalizePageType(spec.PageType);

        if (pageType.Equals("login", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateLoginPage(spec, string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        if (pageType.Equals("form", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateFormPage(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        if (pageType.Equals("detail", StringComparison.OrdinalIgnoreCase)
            || spec.PrimaryEntity.Contains("Zaakdetail", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateZaakDetailPage(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        if (pageType.Equals("overview", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateOverviewPage(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        if (spec.PrimaryEntity.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateVernietigingstakenDashboard(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title);
        }

        if (spec.PrimaryEntity.Contains("Rapportage", StringComparison.OrdinalIgnoreCase)
            || spec.Domain.Contains("rapportage", StringComparison.OrdinalIgnoreCase)
            || renderContext.Contains("rapportage", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateRapportagePage(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        if (spec.PrimaryEntity.Contains("Vergunninghouder", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateVergunninghoudersDashboard(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        if (spec.PrimaryEntity.Contains("Vergunningaanvraag", StringComparison.OrdinalIgnoreCase)
            || spec.Domain.Contains("vergunning", StringComparison.OrdinalIgnoreCase))
        {
            return GenerateVergunningaanvragenDashboard(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
        }

        return GenerateGenericDashboard(string.IsNullOrWhiteSpace(spec.Title) ? modelName : spec.Title, renderContext);
    }

    private static PageBlueprint BuildPageBlueprint(PageSpec spec)
    {
        var pageType = NormalizePageType(spec.PageType).ToLowerInvariant();
        var layout = pageType switch
        {
            "login" => "split-login",
            "form" => "guided-form",
            "detail" => "zaak-detail",
            "overview" => "data-overview",
            _ => "sidebar-dashboard"
        };
        IReadOnlyList<string> navigation = pageType switch
        {
            "login" => ["Help", "Privacy", "Toegankelijkheid"],
            "form" => ["Aanvraag", "Gegevens", "Bijlagen", "Controle"],
            "detail" => ["Samenvatting", "Documenten", "Tijdlijn", "Acties"],
            "overview" => ["Overzicht", "Filters", "Zaken", "Rapportage"],
            _ => ["Dashboard", "Overzicht", "Rapportages", "Instellingen"]
        };
        IReadOnlyList<string> sections = pageType switch
        {
            "login" => ["hero", "login-form", "trust-signals", "footer-links"],
            "form" => ["header", "form-fields", "validation-summary", "submit-actions"],
            "detail" => ["case-summary", "metadata-grid", "documents", "timeline", "action-panel"],
            "overview" => ["toolbar", "filters", "data-table", "bulk-actions"],
            _ => ["topbar", "kpi-strip", "filters", "data-table", "detail-panel", "actions"]
        };
        IReadOnlyList<string> components = pageType switch
        {
            "login" => ["form", "input-email", "input-password", "primary-button", "secondary-button", "support-links"],
            "form" => ["form", "field-grid", "textarea", "select", "validation-state", "submit-button"],
            "detail" => ["status-badge", "detail-row", "document-list", "timeline", "action-buttons"],
            "overview" => ["filter-bar", "table", "status-badge", "row-actions", "pagination-placeholder"],
            _ => ["kpi-card", "filter-bar", "table", "status-badge", "detail-panel", "action-buttons"]
        };
        return new PageBlueprint(
            pageType,
            spec.Title,
            spec.Domain,
            spec.PrimaryEntity,
            layout,
            navigation,
            sections,
            components,
            spec.Requirements ?? [],
            spec.Forbidden ?? []);
    }

    private static string BuildGenerationContext(string modelJson, string configJson, string planText, string feedback, string pageSpecPatch)
    {
        var context = $"""
            Originele modelJson:
            {modelJson}

            Originele configJson:
            {configJson}

            Plan/context:
            {planText}

            Nieuwste feedback/opdracht:
            {feedback}

            PageSpec-aanpassingen:
            {pageSpecPatch}
            """;

        var lockedPageType = ExtractExplicitPageType(context.ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(lockedPageType))
        {
            context += $$"""

                HARD PAGINATYPE-CONTRACT:
                - pageType blijft "{{lockedPageType}}".
                - Feedback mag inhoud, stijl, velden en voorbeelddata aanpassen.
                - Feedback mag niet naar een ander paginatype sturen.
                """;
        }

        if (string.IsNullOrWhiteSpace(feedback) || !string.IsNullOrWhiteSpace(lockedPageType))
        {
            return context;
        }

        var lowerFeedback = feedback.ToLowerInvariant();
        var asksForDashboard = lowerFeedback.Contains("dashboard")
            || lowerFeedback.Contains("overzicht")
            || lowerFeedback.Contains("kpi")
            || lowerFeedback.Contains("rapportage");
        var asksForLogin = lowerFeedback.Contains("login")
            || lowerFeedback.Contains("inlog")
            || lowerFeedback.Contains("aanmeld");
        var saysNoLogin = lowerFeedback.Contains("geen login")
            || lowerFeedback.Contains("niet login")
            || lowerFeedback.Contains("geen inlog")
            || lowerFeedback.Contains("niet inlog");

        if (asksForDashboard && (!asksForLogin || saysNoLogin))
        {
            context += """

                AFGELEIDE NIEUWE BOUWOPDRACHT:
                {
                  "pageType": "dashboard",
                  "domain": "vergunningverlening",
                  "audience": "gemeente medewerker",
                  "primaryEntity": "Vergunninghouder",
                  "goal": "Geef medewerkers overzicht op vergunninghouders, vergunningen, statussen, deadlines en risico's.",
                  "uiRequirements": [
                    "Maak nadrukkelijk GEEN loginformulier.",
                    "Maak een professioneel operationeel dashboard.",
                    "Gebruik KPI-kaarten voor actieve vergunningen, verlopen binnen 30 dagen, controles gepland en risicodossiers.",
                    "Voeg filters toe voor status, vergunningstype, wijk en risiconiveau.",
                    "Maak een gevulde tabel met vergunninghouders en vergunninggegevens.",
                    "Voeg een detailpaneel toe voor de geselecteerde vergunninghouder.",
                    "Gebruik Nederlandse voorbeelddata en duidelijke actieknoppen."
                  ]
                }
                """;
        }
        else if (asksForLogin)
        {
            context += """

                AFGELEIDE NIEUWE BOUWOPDRACHT:
                {
                  "pageType": "login",
                  "primaryEntity": "MedewerkerLogin",
                  "uiRequirements": [
                    "Maak nadrukkelijk een loginpagina.",
                    "Gebruik e-mailadres, wachtwoord, organisatieaccount, wachtwoord vergeten en foutstatussen.",
                    "Maak geen dashboard, KPI's of tabel."
                  ]
                }
                """;
        }

        return context;
    }

    private static bool IsWeakGeneratedPage(string content, string modelJson)
    {
        if (content.Length < 2500
            || !content.Contains("<style", StringComparison.OrdinalIgnoreCase)
            || !content.Contains("display:", StringComparison.OrdinalIgnoreCase)
            || content.Contains("<ul>", StringComparison.OrdinalIgnoreCase) && content.Contains("</ul>", StringComparison.OrdinalIgnoreCase) && content.Length < 4500)
        {
            return true;
        }

        if (WantsLogin(modelJson))
        {
            string[] loginMarkers =
            [
                "<form",
                "type=\"password\"",
                "Inloggen",
                "Wachtwoord",
                "E-mailadres"
            ];

            return loginMarkers.Count(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase)) < 4
                || content.Contains("KPI", StringComparison.OrdinalIgnoreCase)
                || content.Contains("<table", StringComparison.OrdinalIgnoreCase);
        }

        if (WantsForm(modelJson))
        {
            string[] formMarkers =
            [
                "<form",
                "<input",
                "<textarea",
                "<select",
                "Verzenden",
                "Aanvraag"
            ];

            return formMarkers.Count(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase)) < 4
                || content.Contains("KPI", StringComparison.OrdinalIgnoreCase)
                || content.Contains("<table", StringComparison.OrdinalIgnoreCase)
                || content.Contains("dashboard", StringComparison.OrdinalIgnoreCase);
        }

        if (!modelJson.Contains("dashboard", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (modelJson.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase))
        {
            string[] domainMarkers =
            [
                "Nieuwe taak",
                "Review taak",
                "Markeer als afgerond",
                "Bron:",
                "Geselecteerde vernietigingstaak",
                "Wacht op akkoord",
                "Aantal bronnen",
                "Proceseigenaar",
                "Archivaris"
            ];

            return domainMarkers.Count(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase)) < 6
                || content.Contains("Jan Doe", StringComparison.OrdinalIgnoreCase)
                || content.Contains("<li><a href", StringComparison.OrdinalIgnoreCase);
        }

        string[] requiredMarkers =
        [
            "<table",
            "<button",
            "Status",
            "<nav",
            "filter"
        ];

        return requiredMarkers.Count(marker => content.Contains(marker, StringComparison.OrdinalIgnoreCase)) < 4
            || content.Contains("Implementation Plan", StringComparison.OrdinalIgnoreCase)
            || content.Contains("implementatieplan", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ValidatePageContract(PageSpec spec, string content)
    {
        var errors = new List<string>();
        if (!LooksLikeHtmlPage(content))
        {
            errors.Add("output is geen complete HTML-pagina");
        }

        if (!content.Contains("<style", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("inline CSS ontbreekt");
        }

        if (!content.Contains("name=\"viewport\"", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("responsive viewport ontbreekt");
        }

        if (content.Contains("Implementation Plan", StringComparison.OrdinalIgnoreCase)
            || content.Contains("implementatieplan", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("output bevat plantekst in plaats van UI");
        }

        var pageType = NormalizePageType(spec.PageType).ToLowerInvariant();
        switch (pageType)
        {
            case "login":
                RequireMarker(content, errors, "<form", "login mist formulier");
                RequireMarker(content, errors, "type=\"password\"", "login mist wachtwoordveld");
                RequireMarker(content, errors, "Inloggen", "login mist loginactie");
                if (content.Contains("<table", StringComparison.OrdinalIgnoreCase)
                    || content.Contains("KPI", StringComparison.OrdinalIgnoreCase)
                    || content.Contains("class=\"dashboard", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("login bevat dashboard- of tabelstructuur");
                }
                break;
            case "form":
                RequireMarker(content, errors, "<form", "formulier mist form-element");
                RequireMarker(content, errors, "<input", "formulier mist invoervelden");
                RequireMarker(content, errors, "<textarea", "formulier mist tekstveld");
                RequireMarker(content, errors, "Verzenden", "formulier mist verzendactie");
                if (content.Contains("<table", StringComparison.OrdinalIgnoreCase)
                    || content.Contains("KPI", StringComparison.OrdinalIgnoreCase)
                    || content.Contains("class=\"dashboard", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("formulier bevat dashboard- of tabelstructuur als hoofdscherm");
                }
                break;
            case "overview":
                RequireMarker(content, errors, "<table", "overzicht mist datatabel");
                RequireMarker(content, errors, "<select", "overzicht mist filters");
                RequireMarker(content, errors, "<button", "overzicht mist rij-acties");
                if (content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("overzicht bevat loginvelden");
                }
                break;
            case "detail":
                RequireMarker(content, errors, "<section", "detailpagina mist secties");
                RequireMarker(content, errors, "<button", "detailpagina mist acties");
                RequireMarker(content, errors, "Status", "detailpagina mist statuscontext");
                if (content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("detailpagina bevat loginvelden");
                }
                break;
            default:
                RequireMarker(content, errors, "<table", "dashboard mist datatabel");
                RequireMarker(content, errors, "<button", "dashboard mist acties");
                RequireMarker(content, errors, "Status", "dashboard mist statusinformatie");
                RequireMarker(content, errors, "<nav", "dashboard mist navigatie");
                if (content.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("dashboard bevat loginvelden");
                }
                break;
        }

        return errors;
    }

    private static void RequireMarker(string content, List<string> errors, string marker, string message)
    {
        if (!content.Contains(marker, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(message);
        }
    }

    private static string StripMarkdownFence(string content)
    {
        var trimmed = content.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstLineEnd = trimmed.IndexOf('\n');
        var lastFenceStart = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (firstLineEnd < 0 || lastFenceStart <= firstLineEnd)
        {
            return trimmed;
        }

        return trimmed[(firstLineEnd + 1)..lastFenceStart].Trim();
    }

    private static string GenerateFallbackPage(string modelName, string modelJson = "")
    {
        var spec = InferPageSpec(modelName, modelJson);
        return GenerateStrictFallbackPage(spec, modelName, modelJson);
    }

    private static string GenerateStrictFallbackPage(PageSpec spec, string modelName, string modelJson)
    {
        return RenderPage(EnforcePageContract(spec, spec, modelJson), modelName, modelJson);
    }

    private static bool WantsDashboard(string context)
    {
        var lower = context.ToLowerInvariant();
        var newest = ExtractNewestInstruction(context);
        var explicitPageType = ExtractExplicitPageType(lower);
        if (!string.IsNullOrWhiteSpace(explicitPageType))
        {
            return explicitPageType.Equals("dashboard", StringComparison.OrdinalIgnoreCase);
        }

        if (WantsForm(context))
        {
            return false;
        }

        if (HasExplicitPageType(lower, "login") && !HasNegatedLogin(lower))
        {
            return false;
        }

        return HasExplicitPageType(lower, "dashboard")
            || lower.Contains("maak een professioneel operationeel dashboard")
            || lower.Contains("maak nadrukkelijk geen loginformulier")
            || newest.Contains("dashboard", StringComparison.OrdinalIgnoreCase)
            || newest.Contains("vergunning", StringComparison.OrdinalIgnoreCase);
    }

    private static bool WantsLogin(string context)
    {
        var lower = context.ToLowerInvariant();
        var explicitPageType = ExtractExplicitPageType(lower);
        if (!string.IsNullOrWhiteSpace(explicitPageType))
        {
            return explicitPageType.Equals("login", StringComparison.OrdinalIgnoreCase) && !HasNegatedLogin(lower);
        }

        if (lower.Contains("vernietigingstaak", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (HasNegatedLogin(lower))
        {
            return false;
        }

        if (HasExplicitPageType(lower, "login"))
        {
            return true;
        }

        if (WantsDashboard(context)
            || lower.Contains("geen login")
            || lower.Contains("geen inlog")
            || lower.Contains("niet login")
            || lower.Contains("niet inlog"))
        {
            return false;
        }

        return lower.Contains("\"pagetype\": \"login\"")
            || lower.Contains("\"pagetype\":\"login\"")
            || lower.Contains("login")
            || lower.Contains("inlog");
    }

    private static bool WantsForm(string context)
    {
        var lower = context.ToLowerInvariant();
        var explicitPageType = ExtractExplicitPageType(lower);
        if (!string.IsNullOrWhiteSpace(explicitPageType))
        {
            return explicitPageType.Equals("form", StringComparison.OrdinalIgnoreCase);
        }

        return HasExplicitPageType(lower, "form")
            || lower.Contains("\"pagetype\":\"formulier\"", StringComparison.Ordinal)
            || lower.Contains("\"pagetype\": \"formulier\"", StringComparison.Ordinal)
            || lower.Contains("aanvraagformulier")
            || lower.Contains("formulier")
            || lower.Contains("guided form")
            || lower.Contains("geleid formulier");
    }

    private static bool HasExplicitPageType(string lowerContext, string pageType)
    {
        return lowerContext.Contains($"\"pagetype\": \"{pageType}\"", StringComparison.Ordinal)
            || lowerContext.Contains($"\"pagetype\":\"{pageType}\"", StringComparison.Ordinal);
    }

    private static string ExtractExplicitPageType(string lowerContext)
    {
        var locked = ExtractPageTypeProperty(lowerContext, "lockedpagetype");
        if (!string.IsNullOrWhiteSpace(locked))
        {
            return locked;
        }

        var patchStart = lowerContext.LastIndexOf("pagespec-aanpassingen:", StringComparison.Ordinal);
        if (patchStart >= 0)
        {
            var patchEnd = lowerContext.IndexOf("basisversie voor regenerate:", patchStart, StringComparison.Ordinal);
            var patchSection = patchEnd > patchStart
                ? lowerContext[patchStart..patchEnd]
                : lowerContext[patchStart..];
            var patchPageType = ExtractPageTypeProperty(patchSection, "pagetype");
            if (!string.IsNullOrWhiteSpace(patchPageType))
            {
                return patchPageType;
            }
        }

        var directPageType = ExtractPageTypeProperty(lowerContext, "pagetype");
        if (!string.IsNullOrWhiteSpace(directPageType))
        {
            return directPageType;
        }

        if (lowerContext.Contains("\"pagetype\": \"formulier\"", StringComparison.Ordinal)
            || lowerContext.Contains("\"pagetype\":\"formulier\"", StringComparison.Ordinal))
        {
            return "form";
        }

        if (lowerContext.Contains("\"pagetype\": \"case list\"", StringComparison.Ordinal)
            || lowerContext.Contains("\"pagetype\":\"case list\"", StringComparison.Ordinal))
        {
            return "overview";
        }

        return string.Empty;
    }

    private static string ExtractPageTypeProperty(string lowerContext, string propertyName)
    {
        foreach (var pageType in new[] { "login", "form", "detail", "overview", "dashboard" })
        {
            if (lowerContext.Contains($"\"{propertyName}\": \"{pageType}\"", StringComparison.Ordinal)
                || lowerContext.Contains($"\"{propertyName}\":\"{pageType}\"", StringComparison.Ordinal))
            {
                return pageType;
            }
        }

        if (lowerContext.Contains($"\"{propertyName}\": \"formulier\"", StringComparison.Ordinal)
            || lowerContext.Contains($"\"{propertyName}\":\"formulier\"", StringComparison.Ordinal))
        {
            return "form";
        }

        if (lowerContext.Contains($"\"{propertyName}\": \"case list\"", StringComparison.Ordinal)
            || lowerContext.Contains($"\"{propertyName}\":\"case list\"", StringComparison.Ordinal))
        {
            return "overview";
        }

        return string.Empty;
    }

    private static string ExtractLegacyExplicitPageType(string lowerContext)
    {
        if (HasExplicitPageType(lowerContext, "dashboard"))
        {
            return "dashboard";
        }

        if (HasExplicitPageType(lowerContext, "login"))
        {
            return "login";
        }

        if (HasExplicitPageType(lowerContext, "form")
            || lowerContext.Contains("\"pagetype\": \"formulier\"", StringComparison.Ordinal)
            || lowerContext.Contains("\"pagetype\":\"formulier\"", StringComparison.Ordinal))
        {
            return "form";
        }

        if (HasExplicitPageType(lowerContext, "detail"))
        {
            return "detail";
        }

        if (HasExplicitPageType(lowerContext, "overview")
            || lowerContext.Contains("\"pagetype\": \"case list\"", StringComparison.Ordinal)
            || lowerContext.Contains("\"pagetype\":\"case list\"", StringComparison.Ordinal))
        {
            return "overview";
        }

        return string.Empty;
    }

    private static bool HasNegatedLogin(string lowerContext)
    {
        return lowerContext.Contains("geen login")
            || lowerContext.Contains("geen inlog")
            || lowerContext.Contains("niet login")
            || lowerContext.Contains("niet inlog")
            || lowerContext.Contains("geen loginpagina");
    }

    private static string GetPrimaryColor(string modelJson)
    {
        if (modelJson.Contains("minder rood", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("geen rood", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("rustiger", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("rustige", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("neutraal", StringComparison.OrdinalIgnoreCase))
        {
            return "#123b66";
        }

        if (modelJson.Contains("#b4232a", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("rood", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("red", StringComparison.OrdinalIgnoreCase))
        {
            return "#b4232a";
        }

        if (modelJson.Contains("groen", StringComparison.OrdinalIgnoreCase)
            || modelJson.Contains("green", StringComparison.OrdinalIgnoreCase))
        {
            return "#146c43";
        }

        return "#123b66";
    }

    private static DomainProfile BuildDomainProfile(string modelName, string content)
    {
        var text = $"{modelName} {content}";
        var firstName = "Verhuizing doorgeven";
        var secondName = "Subsidieaanvraag wijkinitiatief";
        var thirdName = "Evenementenvergunning pleinfeest";
        var fourthName = "Uittreksel BRP";
        var profile = new DomainProfile(
            "Gemeente Portaal",
            "Zaak",
            "Zaken",
            "Zaaknummer",
            "Type zaak",
            "Behandelaar",
            "ZK",
            "Publieksdienst",
            "Subsidie",
            "Vergunning",
            "Document",
            "Nieuwe zaak",
            "Zaak openen",
            "Controleer gegevens en wijs toe");

        if (text.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase))
        {
            firstName = "Dossier APV-2021-044";
            secondName = "Subsidiedossier 2019-12";
            thirdName = "E-mailarchief wijkproject";
            fourthName = "Zaakdossier 2021-0042";
            profile = profile with
            {
                WorkspaceTitle = "Archiefbeheer",
                Entity = "Vernietigingstaak",
                EntityPlural = "Vernietigingstaken",
                NumberLabel = "Taaknummer",
                TypeLabel = "Bron",
                OwnerLabel = "Archivaris",
                CasePrefix = "VT",
                FirstType = "Zaakdossier",
                SecondType = "Subsidiedossier",
                ThirdType = "E-mailarchief",
                FourthType = "Besluitvorming",
                PrimaryAction = "Nieuwe taak",
                RowAction = "Review taak",
                DetailHint = "Controleer bronnen, rollen en akkoord voordat de taak wordt afgerond."
            };
        }
        else if (text.Contains("Vergunninghouder", StringComparison.OrdinalIgnoreCase))
        {
            firstName = "Bouwbedrijf Janssen";
            secondName = "Restaurant De Markt";
            thirdName = "Evenementenbureau Parkzicht";
            fourthName = "Sportclub Noord";
            profile = profile with
            {
                WorkspaceTitle = "Vergunningverlening",
                Entity = "Vergunninghouder",
                EntityPlural = "Vergunninghouders",
                NumberLabel = "Relatienummer",
                TypeLabel = "Vergunningstype",
                OwnerLabel = "Accountbeheerder",
                CasePrefix = "VH",
                FirstType = "Omgeving",
                SecondType = "Exploitatie",
                ThirdType = "Evenement",
                FourthType = "Sport",
                PrimaryAction = "Nieuwe controle",
                RowAction = "Open dossier",
                DetailHint = "Bekijk risico, lopende vergunningen en geplande controles."
            };
        }
        else if (text.Contains("Vergunning", StringComparison.OrdinalIgnoreCase))
        {
            firstName = "Dakkapel plaatsen";
            secondName = "Terrasvergunning Marktplein";
            thirdName = "Pleinfeest Lombok";
            fourthName = "Kapvergunning Esdoornlaan";
            profile = profile with
            {
                WorkspaceTitle = "Vergunningverlening",
                Entity = "Vergunningaanvraag",
                EntityPlural = "Vergunningaanvragen",
                NumberLabel = "Zaaknummer",
                TypeLabel = "Aanvraagtype",
                OwnerLabel = "Behandelaar",
                CasePrefix = "V",
                FirstType = "Omgeving",
                SecondType = "Exploitatie",
                ThirdType = "Evenement",
                FourthType = "Kap",
                PrimaryAction = "Nieuwe aanvraag",
                RowAction = "Behandel",
                DetailHint = "Controleer termijn, volledigheid en benodigd advies."
            };
        }
        else if (text.Contains("Document", StringComparison.OrdinalIgnoreCase))
        {
            firstName = "B&W besluit 2026-14";
            secondName = "Aanvraagformulier APV";
            thirdName = "Conceptbesluit vergunning";
            fourthName = "Advies veiligheid";
            profile = profile with
            {
                WorkspaceTitle = "Documentbeheer",
                Entity = "Document",
                EntityPlural = "Documenten",
                NumberLabel = "Documentnummer",
                TypeLabel = "Documenttype",
                OwnerLabel = "Eigenaar",
                CasePrefix = "DOC",
                FirstType = "Besluit",
                SecondType = "Formulier",
                ThirdType = "Concept",
                FourthType = "Advies",
                PrimaryAction = "Nieuw document",
                RowAction = "Open document",
                DetailHint = "Controleer metadata, versie en bewaartermijn."
            };
        }

        ApplySampleNames(content, ref firstName, ref secondName, ref thirdName, ref fourthName);
        return profile with
        {
            FirstName = firstName,
            SecondName = secondName,
            ThirdName = thirdName,
            FourthName = fourthName
        };
    }

    private static string GenerateLoginPage(PageSpec spec, string modelName, string modelJson)
    {
        var lower = modelJson.ToLowerInvariant();
        var primary = string.IsNullOrWhiteSpace(spec.PrimaryColor) ? GetPrimaryColor(modelJson) : spec.PrimaryColor;
        if (!primary.StartsWith("#", StringComparison.Ordinal) || primary.Length is < 4 or > 9)
        {
            primary = GetPrimaryColor(modelJson);
        }

        var audience = spec.Audience.Contains("inwoner", StringComparison.OrdinalIgnoreCase) ? "inwoners" : "medewerkers";
        var portalName = audience == "inwoners" ? "Inwonersportaal" : "Medewerkersportaal";
        if (lower.Contains("vergunning"))
        {
            portalName = audience == "inwoners" ? "Vergunningenportaal" : "Vergunningen Portaal";
        }

        var intro = audience == "inwoners"
            ? "Veilige toegang tot aanvragen, berichten en persoonlijke gegevens."
            : "Veilige toegang tot gemeentelijke werkprocessen, dashboards en dossiers.";
        var emailPlaceholder = audience == "inwoners" ? "naam@example.nl" : "naam@gemeente.nl";
        var accountButton = audience == "inwoners" ? "Inloggen met DigiD" : "Inloggen met organisatieaccount";
        var cardSubtitle = audience == "inwoners" ? "Log in om je aanvragen en berichten te bekijken." : "Log in met je medewerkersaccount.";
        var showError = lower.Contains("foutmelding")
            && !lower.Contains("geen foutmelding")
            && !lower.Contains("verberg foutmelding")
            && !lower.Contains("zonder foutmelding");
        var compact = lower.Contains("compact") || lower.Contains("kleiner") || lower.Contains("minder groot");
        var calm = lower.Contains("rustig") || lower.Contains("minder rood") || lower.Contains("subtiel");
        var leftBackground = calm
            ? "linear-gradient(160deg, var(--primary), var(--primary-dark))"
            : "var(--primary)";
        var panelWidth = compact ? "390px" : "430px";
        var brandPadding = compact ? "34px" : "48px";
        var cardPadding = compact ? "24px" : "28px";
        var brandMaxWidth = compact ? "460px" : "560px";
        var errorBlock = showError
            ? "<div class=\"notice\" role=\"alert\">Controleer e-mailadres, wachtwoord of accountkeuze.</div>"
            : "<div class=\"notice quiet\">Je verbinding is beveiligd. Controleer altijd of je op het juiste portaal zit.</div>";

        return $$"""
            <!doctype html>
            <html lang="nl">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{modelName}}</title>
              <style>
                :root { --primary: {{primary}}; --primary-dark: #7f1d1d; --bg: #f4f6f8; --panel: #ffffff; --ink: #172033; --muted: #617083; --line: #d9e1ea; }
                * { box-sizing: border-box; }
                body { margin: 0; min-height: 100vh; font-family: Arial, sans-serif; background: var(--bg); color: var(--ink); }
                .login-page { min-height: 100vh; display: grid; grid-template-columns: minmax(360px, .78fr) minmax(440px, 1.22fr); }
                .brand { background: {{leftBackground}}; color: white; padding: {{brandPadding}}; display: flex; flex-direction: column; justify-content: space-between; }
                .brand h1 { margin: 0; font-size: 2rem; line-height: 1.15; letter-spacing: 0; }
                .brand p { max-width: {{brandMaxWidth}}; line-height: 1.55; color: rgba(255,255,255,.9); }
                .brand .trust { display: grid; gap: 10px; margin-top: 26px; }
                .trust span { display: inline-flex; width: fit-content; border: 1px solid rgba(255,255,255,.25); border-radius: 999px; padding: 8px 12px; font-weight: 700; }
                main { display: flex; align-items: center; justify-content: center; padding: 32px; }
                .card { width: min(100%, {{panelWidth}}); background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: {{cardPadding}}; box-shadow: 0 18px 42px rgba(23,32,51,.12); }
                .card h2 { margin: 0; font-size: 1.5rem; }
                .card .sub { margin: 8px 0 22px; color: var(--muted); }
                label { display: block; margin-bottom: 6px; color: #34465c; font-weight: 700; font-size: .9rem; }
                input { width: 100%; border: 1px solid #bdcad8; border-radius: 6px; padding: 12px; font: inherit; margin-bottom: 14px; background: #fbfdff; }
                input:focus { outline: 3px solid rgba(180,35,42,.18); border-color: var(--primary); background: white; }
                .row { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin: 4px 0 18px; font-size: .9rem; }
                .row label { display: inline-flex; align-items: center; gap: 8px; margin: 0; font-weight: 400; color: var(--muted); }
                .row input { width: auto; margin: 0; }
                button { width: 100%; border: 0; border-radius: 6px; padding: 12px 14px; font-weight: 800; cursor: pointer; font: inherit; }
                .primary { background: var(--primary); color: white; }
                .secondary { margin-top: 10px; background: #f1f4f8; color: #26384c; border: 1px solid var(--line); }
                .links { display: flex; justify-content: center; gap: 14px; flex-wrap: wrap; margin-top: 20px; font-size: .88rem; }
                a { color: var(--primary); font-weight: 700; text-decoration: none; }
                .notice { margin-top: 18px; border-left: 4px solid var(--primary); background: #fff7f7; padding: 11px 12px; color: #5f2930; font-size: .9rem; }
                .notice.quiet { background: #f7fafc; color: #415166; border-left-color: #9fb1c5; }
                @media (max-width: 840px) { .login-page { grid-template-columns: 1fr; } .brand { padding: 28px; } main { padding: 20px; } }
              </style>
            </head>
            <body>
              <div class="login-page">
                <section class="brand">
                  <div>
                    <h1>{{portalName}}</h1>
                    <p>{{intro}}</p>
                    <div class="trust">
                      <span>Beveiligde omgeving</span>
                      <span>{{accountButton}} ondersteund</span>
                      <span>Toegankelijk en Nederlandstalig</span>
                    </div>
                  </div>
                  <p>Gebruik alleen je eigen account. Activiteit kan worden vastgelegd voor beveiliging en audit.</p>
                </section>
                <main>
                  <form class="card">
                    <h2>Inloggen</h2>
                    <p class="sub">{{cardSubtitle}}</p>
                    <label for="email">E-mailadres</label>
                    <input id="email" type="email" placeholder="{{emailPlaceholder}}" autocomplete="username" />
                    <label for="password">Wachtwoord</label>
                    <input id="password" type="password" placeholder="Voer je wachtwoord in" autocomplete="current-password" />
                    <div class="row">
                      <label><input type="checkbox" /> Ingelogd blijven</label>
                      <a href="#">Wachtwoord vergeten</a>
                    </div>
                    <button class="primary" type="button">Inloggen</button>
                    <button class="secondary" type="button">{{accountButton}}</button>
                    {{errorBlock}}
                    <div class="links"><a href="#">Privacy</a><a href="#">Toegankelijkheid</a><a href="#">Help</a></div>
                  </form>
                </main>
              </div>
            </body>
            </html>
            """;
    }

    private static string GenerateGenericDashboard(string modelName, string modelJson)
    {
        var title = modelJson.Contains("Vergunninghouder", StringComparison.OrdinalIgnoreCase)
            ? "Vergunninghouders"
            : modelName.Contains("Vergunning", StringComparison.OrdinalIgnoreCase) || modelJson.Contains("Vergunningaanvraag", StringComparison.OrdinalIgnoreCase)
                ? "Vergunningaanvragen"
                : modelName;
        var primaryColumn = title.Contains("Vergunninghouders", StringComparison.OrdinalIgnoreCase) ? "Vergunninghouder" : "Aanvrager";
        var firstName = title.Contains("Vergunninghouders", StringComparison.OrdinalIgnoreCase) ? "Bouwbedrijf Janssen" : "Stichting De Linde";
        var secondName = title.Contains("Vergunninghouders", StringComparison.OrdinalIgnoreCase) ? "Restaurant De Markt" : "Bakkerij Zuid";
        var thirdName = title.Contains("Vergunninghouders", StringComparison.OrdinalIgnoreCase) ? "Evenementenbureau Parkzicht" : "Wijkraad Centrum";
        var fourthName = title.Contains("Vergunninghouders", StringComparison.OrdinalIgnoreCase) ? "Sportclub Noord" : "Sportclub Noord";
        ApplySampleNames(modelJson, ref firstName, ref secondName, ref thirdName, ref fourthName);
        return $$"""
            <!doctype html>
            <html lang="nl">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{modelName}}</title>
              <style>
                :root { --bg: #eef2f6; --panel: #fff; --ink: #172033; --muted: #647386; --line: #d8e1eb; --primary: #123b66; --accent: #0e5a8a; --ok: #146c3e; --warn: #8a5a00; --bad: #a83232; }
                * { box-sizing: border-box; }
                body { margin: 0; font-family: Arial, sans-serif; background: var(--bg); color: var(--ink); }
                .app { min-height: 100vh; display: grid; grid-template-columns: 240px minmax(0, 1fr); }
                aside { background: var(--primary); color: white; padding: 22px 18px; }
                aside h1 { margin: 0 0 22px; font-size: 1.08rem; }
                nav a { display: block; color: white; text-decoration: none; padding: 10px 12px; border-radius: 6px; margin-bottom: 6px; }
                nav a.active, nav a:hover { background: rgba(255,255,255,.14); }
                main { padding: 24px; overflow: hidden; }
                .topbar { display: flex; justify-content: space-between; gap: 16px; align-items: center; margin-bottom: 18px; }
                h2 { margin: 0; font-size: 1.55rem; }
                .sub { color: var(--muted); margin: 6px 0 0; }
                button { border: 0; border-radius: 6px; padding: 10px 13px; font-weight: 700; background: var(--primary); color: white; cursor: pointer; }
                button.secondary { background: #e8eef5; color: #26384c; }
                .actions { display: flex; gap: 10px; flex-wrap: wrap; }
                .kpis { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 14px; margin-bottom: 16px; }
                .card { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 16px; box-shadow: 0 8px 20px rgba(20,32,48,.06); }
                .kpi-label { color: var(--muted); font-weight: 700; font-size: .82rem; }
                .kpi-value { font-size: 1.9rem; font-weight: 800; margin-top: 8px; }
                .work { display: grid; grid-template-columns: minmax(0, 1fr) 340px; gap: 16px; align-items: start; }
                .filters { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; margin-bottom: 14px; }
                label { display: block; color: var(--muted); font-size: .78rem; font-weight: 700; margin-bottom: 5px; }
                select, input { width: 100%; border: 1px solid #bfccd9; border-radius: 6px; padding: 9px; font: inherit; background: #fbfdff; }
                .table-wrap { overflow-x: auto; border: 1px solid var(--line); border-radius: 8px; }
                table { width: 100%; min-width: 760px; border-collapse: collapse; background: white; }
                th, td { padding: 11px 12px; border-bottom: 1px solid #e7edf4; text-align: left; font-size: .9rem; }
                th { background: #f7f9fc; color: #46586b; font-size: .76rem; text-transform: uppercase; }
                .badge { border-radius: 999px; padding: 4px 9px; font-weight: 700; font-size: .78rem; display: inline-block; }
                .open { background: #fff4d8; color: var(--warn); } .review { background: #eaf1ff; color: #275399; } .done { background: #e6f6ed; color: var(--ok); } .late { background: #fdecec; color: var(--bad); }
                .detail-row { display: grid; grid-template-columns: 125px 1fr; gap: 10px; padding: 8px 0; border-bottom: 1px solid #edf2f7; }
                .detail-row span:first-child { color: var(--muted); font-weight: 700; }
                @media (max-width: 1050px) { .app { grid-template-columns: 1fr; } nav { display: flex; overflow-x: auto; gap: 6px; } .work, .kpis { grid-template-columns: 1fr; } .filters { grid-template-columns: 1fr 1fr; } }
                @media (max-width: 620px) { main { padding: 16px; } .topbar { flex-direction: column; align-items: flex-start; } .filters { grid-template-columns: 1fr; } }
              </style>
            </head>
            <body>
              <div class="app">
                <aside>
                  <h1>Gemeente Portaal</h1>
                  <nav><a class="active" href="#">Dashboard</a><a href="#">{{title}} overzicht</a><a href="#">Rapportages</a><a href="#">Instellingen</a></nav>
                </aside>
                <main>
                  <section class="topbar"><div><h2>{{title}} dashboard</h2><p class="sub">Werkvoorraad, prioriteiten en acties in een professioneel overzicht.</p></div><div class="actions"><button>Nieuwe aanvraag</button><button class="secondary">Exporteer</button></div></section>
                  <section class="kpis"><article class="card"><div class="kpi-label">Actieve vergunningen</div><div class="kpi-value">28</div></article><article class="card"><div class="kpi-label">Hoog risico</div><div class="kpi-value">6</div></article><article class="card"><div class="kpi-label">Verloopt binnen 30 dagen</div><div class="kpi-value">3</div></article><article class="card"><div class="kpi-label">Afgerond</div><div class="kpi-value">124</div></article></section>
                  <section class="work">
                    <div class="card"><div class="filters"><div><label>Status</label><select><option>Alle statussen</option><option>Open</option><option>In behandeling</option></select></div><div><label>Vergunningstype</label><select><option>Alle typen</option><option>Omgeving</option><option>Evenement</option></select></div><div><label>Deadline</label><input type="date" value="2026-06-23" /></div><div><label>Zoeken</label><input placeholder="Zaaknummer of vergunninghouder" /></div></div><div class="table-wrap"><table><thead><tr><th>Zaaknummer</th><th>{{primaryColumn}}</th><th>Status</th><th>Behandelaar</th><th>Verloopdatum</th><th>Actie</th></tr></thead><tbody><tr><td>V-2026-1842</td><td>{{firstName}}</td><td><span class="badge review">In behandeling</span></td><td>S. Jansen</td><td>21-07-2026</td><td><button>Open</button></td></tr><tr><td>V-2026-1835</td><td>{{secondName}}</td><td><span class="badge open">Open</span></td><td>M. de Vries</td><td>24-07-2026</td><td><button>Toewijzen</button></td></tr><tr><td>V-2026-1801</td><td>{{thirdName}}</td><td><span class="badge late">Hoog risico</span></td><td>R. Ahmed</td><td>Vandaag</td><td><button>Escaleren</button></td></tr><tr><td>V-2026-1777</td><td>{{fourthName}}</td><td><span class="badge done">Afgerond</span></td><td>N. Smit</td><td>12-08-2026</td><td><button class="secondary">Bekijk</button></td></tr></tbody></table></div></div>
                    <aside class="card"><h3>Geselecteerde aanvraag</h3><div class="detail-row"><span>Status</span><span>In behandeling</span></div><div class="detail-row"><span>Behandelaar</span><span>S. Jansen</span></div><div class="detail-row"><span>Deadline</span><span>21-06-2026</span></div><div class="detail-row"><span>Risico</span><span>Advies ontbreekt</span></div><div class="actions" style="margin-top:14px"><button>Review aanvraag</button><button class="secondary">Vraag informatie</button></div></aside>
                  </section>
                </main>
              </div>
            </body>
            </html>
            """;
    }

    private static string GenerateVergunninghoudersDashboard(string modelName, string modelJson)
    {
        return GeneratePermitDashboard(
            modelName,
            "Vergunninghouders dashboard",
            "Grip op vergunninghouders, risico's, controles en lopende vergunningen.",
            "Vergunninghouder",
            "Bouwbedrijf Janssen",
            "Restaurant De Markt",
            "Evenementenbureau Parkzicht",
            "Sportclub Noord",
            modelJson);
    }

    private static string GenerateVergunningaanvragenDashboard(string modelName, string modelJson)
    {
        return GeneratePermitDashboard(
            modelName,
            "Vergunningaanvragen dashboard",
            "Stuur op aanvragen, termijnen, behandelaars en urgente dossiers.",
            "Aanvrager",
            "Stichting De Linde",
            "Bakkerij Zuid",
            "Wijkraad Centrum",
            "Ondernemersvereniging Haven",
            modelJson);
    }

    private static string GeneratePermitDashboard(string modelName, string title, string subtitle, string primaryColumn, string firstName, string secondName, string thirdName, string fourthName, string modelJson)
    {
        var primary = GetPrimaryColor(modelJson);
        ApplySampleNames(modelJson, ref firstName, ref secondName, ref thirdName, ref fourthName);
        return $$"""
            <!doctype html>
            <html lang="nl">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{modelName}}</title>
              <style>
                :root { --bg: #eef2f6; --panel: #fff; --ink: #172033; --muted: #647386; --line: #d8e1eb; --primary: {{primary}}; --accent: #0e5a8a; --ok: #146c3e; --warn: #8a5a00; --bad: #a83232; --soft: #f7f9fc; }
                * { box-sizing: border-box; }
                body { margin: 0; font-family: Arial, sans-serif; background: var(--bg); color: var(--ink); }
                .app { min-height: 100vh; display: grid; grid-template-columns: 232px minmax(0, 1fr); }
                aside.nav { background: var(--primary); color: white; padding: 22px 18px; }
                aside.nav h1 { margin: 0 0 22px; font-size: 1.05rem; line-height: 1.25; }
                nav a { display: block; color: white; text-decoration: none; padding: 10px 12px; border-radius: 6px; margin-bottom: 6px; font-weight: 700; }
                nav a.active, nav a:hover { background: rgba(255,255,255,.14); }
                main { padding: 24px; min-width: 0; }
                .topbar { display: flex; justify-content: space-between; gap: 16px; align-items: center; margin-bottom: 18px; }
                h2, h3 { margin: 0; letter-spacing: 0; }
                h2 { font-size: 1.55rem; } h3 { font-size: 1rem; }
                .sub { color: var(--muted); margin: 6px 0 0; }
                .actions { display: flex; gap: 10px; flex-wrap: wrap; }
                button { border: 0; border-radius: 6px; padding: 10px 13px; font-weight: 800; background: var(--primary); color: white; cursor: pointer; }
                button.secondary { background: #e8eef5; color: #26384c; border: 1px solid var(--line); }
                .kpis { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 14px; margin-bottom: 16px; }
                .card { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 16px; box-shadow: 0 8px 20px rgba(20,32,48,.06); }
                .kpi-label { color: var(--muted); font-weight: 700; font-size: .82rem; }
                .kpi-value { font-size: 1.9rem; font-weight: 800; margin-top: 8px; }
                .kpi-note { color: var(--muted); font-size: .82rem; margin-top: 4px; }
                .work { display: grid; grid-template-columns: minmax(0, 1fr) 340px; gap: 16px; align-items: start; }
                .filters { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; margin-bottom: 14px; }
                label { display: block; color: var(--muted); font-size: .78rem; font-weight: 800; margin-bottom: 5px; }
                select, input { width: 100%; border: 1px solid #bfccd9; border-radius: 6px; padding: 9px; font: inherit; background: #fbfdff; }
                .table-wrap { overflow-x: auto; border: 1px solid var(--line); border-radius: 8px; }
                table { width: 100%; min-width: 820px; border-collapse: collapse; background: white; }
                th, td { padding: 11px 12px; border-bottom: 1px solid #e7edf4; text-align: left; font-size: .9rem; }
                th { background: var(--soft); color: #46586b; font-size: .76rem; text-transform: uppercase; }
                .badge { border-radius: 999px; padding: 4px 9px; font-weight: 800; font-size: .78rem; display: inline-block; }
                .open { background: #fff4d8; color: var(--warn); } .review { background: #eaf1ff; color: #275399; } .done { background: #e6f6ed; color: var(--ok); } .late { background: #fdecec; color: var(--bad); }
                .detail-row { display: grid; grid-template-columns: 128px 1fr; gap: 10px; padding: 9px 0; border-bottom: 1px solid #edf2f7; }
                .detail-row span:first-child { color: var(--muted); font-weight: 800; }
                .timeline { display: grid; gap: 9px; margin-top: 14px; }
                .timeline div { border-left: 3px solid var(--accent); padding: 7px 0 7px 10px; color: #34465c; }
                @media (max-width: 1050px) { .app { grid-template-columns: 1fr; } aside.nav { position: static; } nav { display: flex; gap: 6px; overflow-x: auto; } .work, .kpis { grid-template-columns: 1fr; } .filters { grid-template-columns: 1fr 1fr; } }
                @media (max-width: 640px) { main { padding: 16px; } .topbar { align-items: flex-start; flex-direction: column; } .filters { grid-template-columns: 1fr; } }
              </style>
            </head>
            <body>
              <div class="app">
                <aside class="nav">
                  <h1>Vergunningverlening</h1>
                  <nav><a class="active" href="#">Dashboard</a><a href="#">Aanvragen</a><a href="#">Vergunninghouders</a><a href="#">Controles</a><a href="#">Rapportages</a></nav>
                </aside>
                <main>
                  <section class="topbar"><div><h2>{{title}}</h2><p class="sub">{{subtitle}}</p></div><div class="actions"><button>Nieuwe aanvraag</button><button class="secondary">Exporteer selectie</button></div></section>
                  <section class="kpis"><article class="card"><div class="kpi-label">Open dossiers</div><div class="kpi-value">42</div><div class="kpi-note">12 urgent</div></article><article class="card"><div class="kpi-label">In behandeling</div><div class="kpi-value">28</div><div class="kpi-note">gem. 6 dagen</div></article><article class="card"><div class="kpi-label">Deadline binnen 7 dagen</div><div class="kpi-value">5</div><div class="kpi-note">actie vereist</div></article><article class="card"><div class="kpi-label">Afgerond deze maand</div><div class="kpi-value">31</div><div class="kpi-note">+8 t.o.v. vorige maand</div></article></section>
                  <section class="work">
                    <div class="card"><div class="filters"><div><label>Status</label><select><option>Alle statussen</option><option>Open</option><option>In behandeling</option><option>Hoog risico</option></select></div><div><label>Vergunningstype</label><select><option>Alle typen</option><option>Omgevingsvergunning</option><option>Evenementenvergunning</option><option>Exploitatievergunning</option></select></div><div><label>Wijk</label><select><option>Alle wijken</option><option>Centrum</option><option>Leidsche Rijn</option><option>Noordwest</option></select></div><div><label>Zoeken</label><input placeholder="Zaaknummer of naam" /></div></div><div class="table-wrap"><table><thead><tr><th>Zaaknummer</th><th>{{primaryColumn}}</th><th>Status</th><th>Type</th><th>Behandelaar</th><th>Deadline</th><th>Actie</th></tr></thead><tbody><tr><td>V-2026-1842</td><td>{{firstName}}</td><td><span class="badge review">In behandeling</span></td><td>Omgeving</td><td>S. Jansen</td><td>01-07-2026</td><td><button>Open</button></td></tr><tr><td>V-2026-1835</td><td>{{secondName}}</td><td><span class="badge open">Open</span></td><td>Exploitatie</td><td>M. de Vries</td><td>04-07-2026</td><td><button>Toewijzen</button></td></tr><tr><td>V-2026-1801</td><td>{{thirdName}}</td><td><span class="badge late">Hoog risico</span></td><td>Evenement</td><td>R. Ahmed</td><td>Vandaag</td><td><button>Escaleren</button></td></tr><tr><td>V-2026-1777</td><td>{{fourthName}}</td><td><span class="badge done">Afgerond</span></td><td>Sport</td><td>N. Smit</td><td>12-08-2026</td><td><button class="secondary">Bekijk</button></td></tr></tbody></table></div></div>
                    <aside class="card"><h3>Geselecteerd dossier</h3><div class="detail-row"><span>Status</span><span>In behandeling</span></div><div class="detail-row"><span>Behandelaar</span><span>S. Jansen</span></div><div class="detail-row"><span>Deadline</span><span>01-07-2026</span></div><div class="detail-row"><span>Risico</span><span>Advies veiligheid ontbreekt</span></div><div class="actions" style="margin-top:14px"><button>Review dossier</button><button class="secondary">Vraag informatie</button></div><div class="timeline"><div>Intake compleet gemaakt</div><div>Advies aangevraagd bij veiligheid</div><div>Besluitvorming gepland</div></div></aside>
                  </section>
                </main>
              </div>
            </body>
            </html>
            """;
    }

    private static string GenerateRapportagePage(string modelName, string modelJson)
    {
        var primary = GetPrimaryColor(modelJson);
        return $$$"""
            <!doctype html>
            <html lang="nl">
            <head><meta charset="utf-8" /><meta name="viewport" content="width=device-width, initial-scale=1" /><title>{{{modelName}}}</title>
            <style>
              :root { --bg:#eef2f6; --panel:#fff; --ink:#172033; --muted:#647386; --line:#d8e1eb; --primary:{{{primary}}}; --ok:#146c3e; --warn:#8a5a00; --bad:#a83232; }
              * { box-sizing:border-box; } body { margin:0; font-family:Arial,sans-serif; background:var(--bg); color:var(--ink); }
              .app { min-height:100vh; display:grid; grid-template-columns:230px minmax(0,1fr); } aside { background:var(--primary); color:white; padding:22px 18px; } aside h1 { margin:0 0 22px; font-size:1.05rem; }
              nav a { display:block; color:white; text-decoration:none; padding:10px 12px; border-radius:6px; margin-bottom:6px; font-weight:700; } nav a.active, nav a:hover { background:rgba(255,255,255,.14); }
              main { padding:24px; } .topbar { display:flex; justify-content:space-between; align-items:center; gap:16px; margin-bottom:18px; } h2,h3 { margin:0; } .sub { color:var(--muted); margin:6px 0 0; }
              button { border:0; border-radius:6px; padding:10px 13px; font-weight:800; background:var(--primary); color:white; cursor:pointer; } .secondary { background:#e8eef5; color:#26384c; border:1px solid var(--line); }
              .actions { display:flex; gap:10px; flex-wrap:wrap; } .cards { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:14px; margin-bottom:16px; }
              .card { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:16px; box-shadow:0 8px 20px rgba(20,32,48,.06); } .label { color:var(--muted); font-size:.82rem; font-weight:800; } .value { font-size:1.8rem; font-weight:800; margin-top:8px; }
              .layout { display:grid; grid-template-columns:minmax(0,1fr) 360px; gap:16px; align-items:start; } .filters { display:grid; grid-template-columns:repeat(3,minmax(0,1fr)); gap:10px; margin-bottom:14px; }
              label { display:block; color:var(--muted); font-size:.78rem; font-weight:800; margin-bottom:5px; } select,input { width:100%; border:1px solid #bfccd9; border-radius:6px; padding:9px; font:inherit; background:#fbfdff; }
              table { width:100%; border-collapse:collapse; background:white; } th,td { padding:11px 12px; border-bottom:1px solid #e7edf4; text-align:left; font-size:.9rem; } th { background:#f7f9fc; color:#46586b; text-transform:uppercase; font-size:.76rem; }
              .status { border-radius:999px; padding:4px 9px; font-weight:800; font-size:.78rem; display:inline-block; } .ok{background:#e6f6ed;color:var(--ok)} .warn{background:#fff4d8;color:var(--warn)} .bad{background:#fdecec;color:var(--bad)}
              .bar { height:12px; border-radius:999px; background:#e8eef5; overflow:hidden; margin-top:8px; } .bar span { display:block; height:100%; background:var(--primary); } .insight { border-left:4px solid var(--primary); padding:10px 12px; background:#f8fbfe; margin-top:10px; }
              @media(max-width:1050px){.app{grid-template-columns:1fr}.cards,.layout{grid-template-columns:1fr}.filters{grid-template-columns:1fr 1fr}nav{display:flex;gap:6px;overflow:auto}} @media(max-width:640px){main{padding:16px}.filters{grid-template-columns:1fr}.topbar{align-items:flex-start;flex-direction:column}}
            </style></head>
            <body><div class="app"><aside><h1>Managementrapportage</h1><nav><a class="active" href="#">Dashboard</a><a href="#">Doorlooptijden</a><a href="#">Status per team</a><a href="#">Exports</a></nav></aside><main><section class="topbar"><div><h2>{{{modelName}}}</h2><p class="sub">Stuurinformatie voor werkvoorraad, kwaliteit, termijnen en risico's.</p></div><div class="actions"><button>Download rapport</button><button class="secondary">Plan verzending</button></div></section><section class="cards"><article class="card"><div class="label">Open zaken</div><div class="value">184</div><div class="bar"><span style="width:68%"></span></div></article><article class="card"><div class="label">Binnen termijn</div><div class="value">91%</div><div class="bar"><span style="width:91%"></span></div></article><article class="card"><div class="label">Escalaties</div><div class="value">7</div><div class="bar"><span style="width:24%"></span></div></article><article class="card"><div class="label">Afgerond</div><div class="value">56</div><div class="bar"><span style="width:56%"></span></div></article></section><section class="layout"><div class="card"><div class="filters"><div><label>Periode</label><select><option>Deze maand</option><option>Dit kwartaal</option></select></div><div><label>Team</label><select><option>Alle teams</option><option>Vergunningen</option><option>Archiefbeheer</option></select></div><div><label>Status</label><select><option>Alle statussen</option><option>Op schema</option><option>Let op</option></select></div></div><table><thead><tr><th>Onderdeel</th><th>Status</th><th>Werkvoorraad</th><th>Doorlooptijd</th><th>Eigenaar</th></tr></thead><tbody><tr><td>Vergunningverlening</td><td><span class="status warn">Let op</span></td><td>86</td><td>12 dagen</td><td>M. de Vries</td></tr><tr><td>Archiefbeheer</td><td><span class="status ok">Op schema</span></td><td>42</td><td>5 dagen</td><td>S. Jansen</td></tr><tr><td>Burgerzaken</td><td><span class="status ok">Op schema</span></td><td>38</td><td>3 dagen</td><td>R. Ahmed</td></tr><tr><td>Openbare ruimte</td><td><span class="status bad">Escalatie</span></td><td>18</td><td>17 dagen</td><td>N. Smit</td></tr></tbody></table></div><aside class="card"><h3>Belangrijkste inzichten</h3><div class="insight">Vergunningverlening vraagt aandacht door oplopende doorlooptijd.</div><div class="insight">Archiefbeheer verwerkt 94% binnen de afgesproken termijn.</div><div class="insight">Openbare ruimte heeft extra capaciteit nodig op urgente meldingen.</div><div class="actions" style="margin-top:14px"><button>Maak actiepunt</button><button class="secondary">Deel inzicht</button></div></aside></section></main></div></body></html>
            """;
    }

    private static string GenerateZaakDetailPage(string modelName, string modelJson)
    {
        var primary = GetPrimaryColor(modelJson);
        var profile = BuildDomainProfile(modelName, modelJson);
        return $$"""
            <!doctype html>
            <html lang="nl">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{modelName}}</title>
              <style>
                :root { --bg:#eef2f6; --panel:#fff; --ink:#172033; --muted:#647386; --line:#d8e1eb; --primary:{{primary}}; --ok:#146c3e; --warn:#8a5a00; --bad:#a83232; --soft:#f7f9fc; }
                * { box-sizing:border-box; }
                body { margin:0; font-family:Arial,sans-serif; background:var(--bg); color:var(--ink); }
                header { background:var(--primary); color:white; padding:24px 32px; }
                header h1 { margin:0; font-size:1.55rem; letter-spacing:0; }
                header p { margin:7px 0 0; color:rgba(255,255,255,.88); }
                .shell { max-width:1180px; margin:22px auto; padding:0 20px; display:grid; grid-template-columns:minmax(0,1fr) 350px; gap:16px; align-items:start; }
                .panel { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:16px; box-shadow:0 8px 20px rgba(20,32,48,.06); }
                .toolbar { display:flex; justify-content:space-between; align-items:center; gap:12px; margin-bottom:16px; }
                .actions { display:flex; gap:10px; flex-wrap:wrap; }
                button { border:0; border-radius:6px; padding:10px 13px; font-weight:800; background:var(--primary); color:white; cursor:pointer; font:inherit; }
                button.secondary { background:#e8eef5; color:#26384c; border:1px solid var(--line); }
                h2,h3 { margin:0; letter-spacing:0; }
                .muted { color:var(--muted); margin:6px 0 0; line-height:1.45; }
                .fields { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:12px; }
                .field { border:1px solid var(--line); border-radius:8px; padding:12px; background:#fbfdff; min-height:72px; }
                .field span { display:block; color:var(--muted); font-size:.78rem; font-weight:800; margin-bottom:5px; text-transform:uppercase; }
                .badge { display:inline-block; border-radius:999px; padding:4px 9px; font-size:.78rem; font-weight:800; }
                .review { background:#eaf1ff; color:#275399; }
                .warn { background:#fff4d8; color:var(--warn); }
                section.timeline { display:grid; gap:10px; margin-top:16px; }
                .event { border-left:4px solid var(--primary); padding:10px 12px; background:#f8fbfe; border-radius:0 8px 8px 0; }
                .event strong { display:block; margin-bottom:4px; }
                .docs { display:grid; gap:9px; margin-top:12px; }
                .doc { display:flex; justify-content:space-between; align-items:center; gap:10px; padding:10px; border:1px solid var(--line); border-radius:8px; background:#fbfdff; }
                .note { border-left:4px solid var(--warn); background:#fffaf0; padding:11px 12px; margin-top:12px; border-radius:0 8px 8px 0; }
                .decision { display:grid; gap:9px; margin-top:14px; }
                .decision div { background:var(--soft); border:1px solid var(--line); border-radius:8px; padding:10px; }
                @media(max-width:900px){ .shell{grid-template-columns:1fr}.fields{grid-template-columns:1fr}.toolbar{align-items:flex-start;flex-direction:column} }
                @media(max-width:620px){ header{padding:20px}.shell{padding:0 14px} }
              </style>
            </head>
            <body>
              <header>
                <h1>{{modelName}}</h1>
                <p>{{profile.DetailHint}}</p>
              </header>
              <main class="shell">
                <section class="panel">
                  <div class="toolbar">
                    <div>
                      <h2>{{profile.Entity}} {{profile.CasePrefix}}-2026-1842</h2>
                      <p class="muted">{{profile.FirstName}} staat klaar voor inhoudelijke beoordeling.</p>
                    </div>
                    <div class="actions">
                      <button>Besluit voorbereiden</button>
                      <button class="secondary">Terug naar overzicht</button>
                    </div>
                  </div>
                  <div class="fields">
                    <div class="field"><span>Status</span><strong><span class="badge review">In behandeling</span></strong></div>
                    <div class="field"><span>Deadline</span><strong>01-07-2026</strong></div>
                    <div class="field"><span>{{profile.OwnerLabel}}</span><strong>S. Jansen</strong></div>
                    <div class="field"><span>Proceseigenaar</span><strong>M. de Vries</strong></div>
                    <div class="field"><span>{{profile.TypeLabel}}</span><strong>{{profile.FirstType}}</strong></div>
                    <div class="field"><span>Aandachtspunt</span><strong><span class="badge warn">Controle nodig</span></strong></div>
                  </div>
                  <section class="timeline" aria-label="Tijdlijn">
                    <div class="event"><strong>Vandaag</strong>Nieuwe informatie toegevoegd en taak uitgezet bij de verantwoordelijke afdeling.</div>
                    <div class="event"><strong>21-06-2026</strong>Inhoudelijke controle afgerond, vervolgactie staat open.</div>
                    <div class="event"><strong>18-06-2026</strong>{{profile.Entity}} aangemaakt en basisgegevens gecontroleerd.</div>
                  </section>
                </section>
                <aside class="panel">
                  <h3>Acties en documenten</h3>
                  <p class="muted">Ondersteunende stukken en beslismomenten voor deze {{profile.Entity.ToLowerInvariant()}}.</p>
                  <div class="docs">
                    <div class="doc"><span>Aanvraagformulier.pdf</span><button class="secondary">Open</button></div>
                    <div class="doc"><span>Controleverslag.docx</span><button class="secondary">Open</button></div>
                    <div class="doc"><span>Conceptbesluit.docx</span><button class="secondary">Bewerk</button></div>
                  </div>
                  <div class="note">Status kan pas naar akkoord zodra alle verplichte controles zijn afgerond.</div>
                  <div class="decision">
                    <div><strong>Volgende stap</strong><br />{{profile.DetailHint}}</div>
                    <div><strong>Betrokkenen</strong><br />{{profile.OwnerLabel}}, proceseigenaar en kwaliteitscontrole.</div>
                  </div>
                  <div class="actions" style="margin-top:14px">
                    <button>Vraag informatie</button>
                    <button class="secondary">Zet taak uit</button>
                  </div>
                </aside>
              </main>
            </body>
            </html>
            """;
    }

    private static string GenerateOverviewPage(string modelName, string modelJson)
    {
        var primary = GetPrimaryColor(modelJson);
        var profile = BuildDomainProfile(modelName, modelJson);

        return $$"""
            <!doctype html>
            <html lang="nl">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{modelName}}</title>
              <style>
                :root { --bg:#eef2f6; --panel:#fff; --ink:#172033; --muted:#647386; --line:#d8e1eb; --primary:{{primary}}; --ok:#146c3e; --warn:#8a5a00; --bad:#a83232; }
                * { box-sizing:border-box; } body { margin:0; font-family:Arial,sans-serif; background:var(--bg); color:var(--ink); }
                .app { min-height:100vh; display:grid; grid-template-columns:230px minmax(0,1fr); }
                aside.nav { background:var(--primary); color:white; padding:22px 18px; }
                aside.nav h1 { margin:0 0 22px; font-size:1.05rem; line-height:1.25; }
                nav a { display:block; color:white; text-decoration:none; padding:10px 12px; border-radius:6px; margin-bottom:6px; font-weight:700; }
                nav a.active, nav a:hover { background:rgba(255,255,255,.14); }
                main { padding:24px; overflow:hidden; }
                .topbar { display:flex; justify-content:space-between; align-items:center; gap:16px; margin-bottom:16px; }
                h2,h3 { margin:0; } .sub { color:var(--muted); margin:6px 0 0; }
                .actions { display:flex; gap:10px; flex-wrap:wrap; }
                button { border:0; border-radius:6px; padding:10px 13px; font-weight:800; background:var(--primary); color:white; cursor:pointer; }
                button.secondary { background:#e8eef5; color:#26384c; border:1px solid var(--line); }
                .status-row { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:10px; margin-bottom:14px; }
                .status-card { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:13px 14px; box-shadow:0 8px 20px rgba(20,32,48,.05); }
                .status-card span { color:var(--muted); display:block; font-size:.78rem; font-weight:800; margin-bottom:6px; text-transform:uppercase; }
                .status-card strong { font-size:1.35rem; }
                .toolbar { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:14px; box-shadow:0 8px 20px rgba(20,32,48,.06); margin-bottom:14px; }
                .filters { display:grid; grid-template-columns:repeat(5,minmax(0,1fr)); gap:10px; }
                label { display:block; color:var(--muted); font-size:.78rem; font-weight:800; margin-bottom:5px; }
                select,input { width:100%; border:1px solid #bfccd9; border-radius:6px; padding:9px; font:inherit; background:#fbfdff; }
                .content { display:grid; grid-template-columns:minmax(0,1fr) 310px; gap:14px; align-items:start; }
                .card { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:16px; box-shadow:0 8px 20px rgba(20,32,48,.06); }
                .table-wrap { overflow-x:auto; border:1px solid var(--line); border-radius:8px; }
                table { width:100%; min-width:820px; border-collapse:collapse; background:white; }
                th,td { padding:11px 12px; border-bottom:1px solid #e7edf4; text-align:left; font-size:.9rem; }
                th { background:#f7f9fc; color:#46586b; text-transform:uppercase; font-size:.76rem; }
                tr:hover td { background:#f8fbfe; }
                .badge { display:inline-block; border-radius:999px; padding:4px 9px; font-size:.78rem; font-weight:800; }
                .open { background:#fff4d8; color:var(--warn); } .review { background:#eaf1ff; color:#275399; } .done { background:#e6f6ed; color:var(--ok); } .late { background:#fdecec; color:var(--bad); }
                .summary { display:grid; gap:10px; } .summary-row { border:1px solid var(--line); border-radius:8px; padding:10px; background:#fbfdff; }
                .summary-row span { display:block; color:var(--muted); font-size:.76rem; font-weight:800; margin-bottom:4px; text-transform:uppercase; }
                @media(max-width:1050px){.app{grid-template-columns:1fr}.content{grid-template-columns:1fr}.filters,.status-row{grid-template-columns:1fr 1fr}nav{display:flex;gap:6px;overflow:auto} } @media(max-width:640px){main{padding:16px}.filters,.status-row{grid-template-columns:1fr}.topbar{align-items:flex-start;flex-direction:column} }
              </style>
            </head>
            <body>
              <div class="app">
                <aside class="nav">
                  <h1>{{profile.WorkspaceTitle}}</h1>
                  <nav><a class="active" href="#">Overzicht</a><a href="#">Nieuw</a><a href="#">In behandeling</a><a href="#">Archief</a></nav>
                </aside>
                <main>
                  <section class="topbar">
                    <div>
                      <h2>{{modelName}}</h2>
                      <p class="sub">Werkvoorraad voor {{profile.EntityPlural.ToLowerInvariant()}} met filters, status en directe acties.</p>
                    </div>
                    <div class="actions"><button>{{profile.PrimaryAction}}</button><button class="secondary">Exporteer selectie</button></div>
                  </section>
                  <section class="status-row">
                    <article class="status-card"><span>Open</span><strong>18</strong></article>
                    <article class="status-card"><span>In behandeling</span><strong>7</strong></article>
                    <article class="status-card"><span>Wacht op akkoord</span><strong>5</strong></article>
                    <article class="status-card"><span>Afgerond</span><strong>42</strong></article>
                  </section>
                  <section class="toolbar">
                    <div class="filters">
                      <div><label>Status</label><select><option>Alle statussen</option><option>Open</option><option>In behandeling</option><option>Afgerond</option></select></div>
                      <div><label>{{profile.TypeLabel}}</label><select><option>Alle typen</option><option>{{profile.FirstType}}</option><option>{{profile.SecondType}}</option><option>{{profile.ThirdType}}</option></select></div>
                      <div><label>Prioriteit</label><select><option>Alle prioriteiten</option><option>Normaal</option><option>Hoog</option></select></div>
                      <div><label>Deadline</label><input type="date" value="2026-06-30" /></div>
                      <div><label>Zoeken</label><input placeholder="{{profile.NumberLabel}}, naam of trefwoord" /></div>
                    </div>
                  </section>
                  <section class="content">
                    <div class="card">
                      <div class="table-wrap">
                        <table>
                          <thead><tr><th>{{profile.NumberLabel}}</th><th>{{profile.Entity}}</th><th>{{profile.TypeLabel}}</th><th>Status</th><th>Deadline</th><th>{{profile.OwnerLabel}}</th><th>Actie</th></tr></thead>
                          <tbody>
                            <tr><td>{{profile.CasePrefix}}-2026-2110</td><td>{{profile.FirstName}}</td><td>{{profile.FirstType}}</td><td><span class="badge open">Open</span></td><td>26-06-2026</td><td>Noa Bakker</td><td><button>{{profile.RowAction}}</button></td></tr>
                            <tr><td>{{profile.CasePrefix}}-2026-2094</td><td>{{profile.SecondName}}</td><td>{{profile.SecondType}}</td><td><span class="badge review">Wacht op akkoord</span></td><td>01-07-2026</td><td>Sem Jansen</td><td><button class="secondary">Bekijk</button></td></tr>
                            <tr><td>{{profile.CasePrefix}}-2026-2088</td><td>{{profile.ThirdName}}</td><td>{{profile.ThirdType}}</td><td><span class="badge late">Urgent</span></td><td>Vandaag</td><td>Fatima El Amrani</td><td><button>Escaleer</button></td></tr>
                            <tr><td>{{profile.CasePrefix}}-2026-2041</td><td>{{profile.FourthName}}</td><td>{{profile.FourthType}}</td><td><span class="badge done">Afgerond</span></td><td>18-06-2026</td><td>Lars de Vries</td><td><button class="secondary">Details</button></td></tr>
                          </tbody>
                        </table>
                      </div>
                    </div>
                    <aside class="card">
                      <h3>Selectie</h3>
                      <p class="sub">Snelle context voor het geselecteerde item.</p>
                      <div class="summary">
                        <div class="summary-row"><span>Status</span>Open</div>
                        <div class="summary-row"><span>Laatste wijziging</span>24-06-2026</div>
                        <div class="summary-row"><span>Volgende actie</span>{{profile.DetailHint}}</div>
                        <div class="summary-row"><span>Risico</span>Deadline nadert</div>
                      </div>
                      <div class="actions" style="margin-top:14px"><button>Toewijzen</button><button class="secondary">Notitie</button></div>
                    </aside>
                  </section>
                </main>
              </div>
            </body>
            </html>
            """;
    }

    private static string GenerateFormPage(string modelName, string modelJson)
    {
        var primary = GetPrimaryColor(modelJson);
        var profile = BuildDomainProfile(modelName, modelJson);
        var requesterLabel = profile.Entity.Contains("Vernietigingstaak", StringComparison.OrdinalIgnoreCase)
            ? "Behandelaar"
            : profile.Entity.Contains("Document", StringComparison.OrdinalIgnoreCase)
                ? "Eigenaar"
                : "Aanvrager";

        return $$"""
            <!doctype html>
            <html lang="nl">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{modelName}}</title>
              <style>
                :root { --primary:{{primary}}; --bg:#eef2f6; --panel:#fff; --ink:#172033; --muted:#617083; --line:#d9e1ea; --soft:#f7f9fc; --warn:#8a5a00; }
                * { box-sizing:border-box; }
                body { margin:0; font-family:Arial,sans-serif; background:var(--bg); color:var(--ink); }
                header { background:var(--primary); color:white; padding:26px 36px; }
                header h1 { margin:0; font-size:1.65rem; letter-spacing:0; }
                header p { margin:8px 0 0; color:rgba(255,255,255,.88); line-height:1.45; }
                .shell { max-width:1120px; margin:24px auto; padding:0 20px; }
                .progress { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:10px; margin-bottom:16px; }
                .step { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:12px; box-shadow:0 8px 20px rgba(20,32,48,.05); }
                .step span { display:inline-flex; align-items:center; justify-content:center; width:24px; height:24px; border-radius:999px; background:var(--primary); color:white; font-size:.82rem; font-weight:800; margin-right:8px; }
                .layout { display:grid; grid-template-columns:minmax(0,1fr) 320px; gap:18px; align-items:start; }
                .panel { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:18px; box-shadow:0 10px 24px rgba(20,32,48,.07); }
                .section-title { margin:0 0 12px; font-size:1.05rem; }
                .form-grid { display:grid; grid-template-columns:1fr 1fr; gap:14px; margin-bottom:20px; }
                .wide { grid-column:1 / -1; }
                label { display:block; font-weight:800; color:#34465c; margin-bottom:6px; font-size:.9rem; }
                input, select, textarea { width:100%; border:1px solid #bdcad8; border-radius:6px; padding:11px; font:inherit; background:#fbfdff; color:var(--ink); }
                input:focus, select:focus, textarea:focus { outline:3px solid rgba(18,59,102,.16); border-color:var(--primary); background:white; }
                textarea { min-height:122px; resize:vertical; }
                .hint { color:var(--muted); font-size:.86rem; margin-top:6px; line-height:1.4; }
                .check { display:flex; gap:10px; align-items:flex-start; background:var(--soft); border:1px solid var(--line); border-radius:8px; padding:11px; margin-top:12px; }
                .check input { width:auto; margin-top:2px; }
                .actions { display:flex; justify-content:flex-end; gap:10px; margin-top:18px; flex-wrap:wrap; }
                button { border:0; border-radius:6px; padding:11px 14px; font-weight:800; background:var(--primary); color:white; cursor:pointer; font:inherit; }
                button.secondary { background:#e8eef5; color:#26384c; border:1px solid var(--line); }
                .side-list { display:grid; gap:10px; margin-top:12px; }
                .side-item { border:1px solid var(--line); border-radius:8px; padding:10px; background:#fbfdff; }
                .side-item strong { display:block; margin-bottom:3px; }
                .notice { border-left:4px solid var(--warn); background:#fffaf0; padding:11px 12px; margin-top:14px; border-radius:0 8px 8px 0; }
                @media(max-width:900px){ .layout{grid-template-columns:1fr}.progress{grid-template-columns:1fr 1fr}.form-grid{grid-template-columns:1fr}.wide{grid-column:auto} }
                @media(max-width:620px){ header{padding:22px 20px}.shell{padding:0 14px}.progress{grid-template-columns:1fr}.actions{justify-content:stretch}.actions button{width:100%} }
              </style>
            </head>
            <body>
              <header>
                <h1>{{modelName}}</h1>
                <p>{{profile.PrimaryAction}} voor {{profile.WorkspaceTitle.ToLowerInvariant()}}. De gegevens worden als concept vastgelegd voordat je verzendt.</p>
              </header>
              <main class="shell">
                <section class="progress" aria-label="Processtappen">
                  <div class="step"><span>1</span>Gegevens</div>
                  <div class="step"><span>2</span>Aanvraag</div>
                  <div class="step"><span>3</span>Bijlagen</div>
                  <div class="step"><span>4</span>Controle</div>
                </section>
                <div class="layout">
                  <form class="panel">
                    <h2 class="section-title">{{requesterLabel}}</h2>
                    <div class="form-grid">
                      <div><label for="naam">Naam</label><input id="naam" placeholder="Volledige naam" autocomplete="name" /></div>
                      <div><label for="email">E-mailadres</label><input id="email" type="email" placeholder="naam@gemeente.nl" autocomplete="email" /></div>
                      <div><label for="afdeling">Afdeling</label><select id="afdeling"><option>Vergunningen</option><option>Burgerzaken</option><option>Archiefbeheer</option><option>Openbare ruimte</option></select></div>
                      <div><label for="telefoon">Telefoonnummer</label><input id="telefoon" placeholder="06 12345678" inputmode="tel" /></div>
                    </div>

                    <h2 class="section-title">{{profile.Entity}}</h2>
                    <div class="form-grid">
                      <div><label for="titel">Onderwerp</label><input id="titel" placeholder="{{profile.FirstName}}" /></div>
                      <div><label for="type">{{profile.TypeLabel}}</label><select id="type"><option>{{profile.FirstType}}</option><option>{{profile.SecondType}}</option><option>{{profile.ThirdType}}</option><option>{{profile.FourthType}}</option></select></div>
                      <div><label for="datum">Gewenste datum</label><input id="datum" type="date" value="2026-06-24" /></div>
                      <div><label for="prioriteit">Prioriteit</label><select id="prioriteit"><option>Normaal</option><option>Hoog</option><option>Spoed</option></select></div>
                      <div class="wide"><label for="omschrijving">Omschrijving</label><textarea id="omschrijving" placeholder="Beschrijf de aanleiding, context en gewenste uitkomst."></textarea><p class="hint">Gebruik concrete zaakgegevens zodat de beoordeling direct kan starten.</p></div>
                      <div class="wide"><label for="bijlage">Bijlage</label><input id="bijlage" type="file" /><p class="hint">Voeg relevante documenten of bewijsstukken toe.</p></div>
                    </div>

                    <div class="check">
                      <input id="akkoord" type="checkbox" />
                      <label for="akkoord">Ik bevestig dat de ingevulde gegevens compleet en controleerbaar zijn.</label>
                    </div>
                    <div class="actions">
                      <button class="secondary" type="button">Concept opslaan</button>
                      <button type="button">Verzenden</button>
                    </div>
                  </form>
                  <aside class="panel">
                    <h2 class="section-title">Controle</h2>
                    <p class="hint">Deze aanvraag wordt voorbereid als {{profile.Entity.ToLowerInvariant()}} binnen {{profile.WorkspaceTitle.ToLowerInvariant()}}.</p>
                    <div class="side-list">
                      <div class="side-item"><strong>{{profile.NumberLabel}}</strong>{{profile.CasePrefix}}-2026-nieuw</div>
                      <div class="side-item"><strong>Vereist</strong>Naam, contactgegevens, onderwerp en omschrijving.</div>
                      <div class="side-item"><strong>Na verzenden</strong>{{profile.DetailHint}}</div>
                    </div>
                    <div class="notice">Controleer bij spoed of de juiste afdeling en prioriteit zijn gekozen.</div>
                  </aside>
                </div>
              </main>
            </body>
            </html>
            """;
    }

    private static string GenerateVernietigingstakenDashboard(string modelName)
    {
        return string.Join(Environment.NewLine, new[]
        {
            "<!doctype html>",
            "<html lang=\"nl\">",
            "<head>",
            "  <meta charset=\"utf-8\" />",
            "  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />",
            $"  <title>{modelName}</title>",
            "  <style>",
            "    :root { --bg: #eef2f6; --panel: #fff; --ink: #172033; --muted: #647386; --line: #d8e1eb; --primary: #123b66; --accent: #0e5a8a; --ok: #146c3e; --warn: #8a5a00; --bad: #a83232; }",
            "    * { box-sizing: border-box; }",
            "    body { margin: 0; font-family: Arial, sans-serif; background: var(--bg); color: var(--ink); }",
            "    .app { min-height: 100vh; display: grid; grid-template-columns: 240px minmax(0, 1fr); }",
            "    aside.nav { background: var(--primary); color: white; padding: 22px 18px; }",
            "    aside.nav h1 { font-size: 1.05rem; margin: 0 0 24px; line-height: 1.25; }",
            "    nav a { display: block; color: white; text-decoration: none; padding: 10px 12px; border-radius: 6px; margin-bottom: 6px; }",
            "    nav a.active, nav a:hover { background: rgba(255,255,255,.14); }",
            "    main { padding: 24px; overflow: hidden; }",
            "    .topbar { display: flex; justify-content: space-between; align-items: center; gap: 16px; margin-bottom: 18px; }",
            "    h2 { margin: 0; font-size: 1.55rem; }",
            "    .sub { color: var(--muted); margin: 6px 0 0; }",
            "    .actions { display: flex; gap: 10px; flex-wrap: wrap; }",
            "    button { border: 0; border-radius: 6px; padding: 10px 13px; font-weight: 700; background: var(--primary); color: white; cursor: pointer; }",
            "    button.secondary { background: #e8eef5; color: #26384c; }",
            "    .kpis { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 14px; margin-bottom: 16px; }",
            "    .card { background: var(--panel); border: 1px solid var(--line); border-radius: 8px; padding: 16px; box-shadow: 0 8px 20px rgba(20,32,48,.06); }",
            "    .kpi-label { color: var(--muted); font-size: .82rem; font-weight: 700; }",
            "    .kpi-value { font-size: 2rem; margin-top: 8px; font-weight: 800; }",
            "    .work { display: grid; grid-template-columns: minmax(0, 1fr) 340px; gap: 16px; align-items: start; }",
            "    .filters { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; margin-bottom: 14px; }",
            "    label { display: block; color: var(--muted); font-size: .78rem; font-weight: 700; margin-bottom: 5px; }",
            "    select, input { width: 100%; border: 1px solid #bfccd9; border-radius: 6px; padding: 9px; font: inherit; background: #fbfdff; }",
            "    .table-wrap { overflow-x: auto; border: 1px solid var(--line); border-radius: 8px; }",
            "    table { width: 100%; min-width: 820px; border-collapse: collapse; background: white; }",
            "    th, td { padding: 11px 12px; border-bottom: 1px solid #e7edf4; text-align: left; font-size: .9rem; }",
            "    th { background: #f7f9fc; color: #46586b; font-size: .76rem; text-transform: uppercase; }",
            "    .badge { display: inline-block; border-radius: 999px; padding: 4px 9px; font-weight: 700; font-size: .78rem; }",
            "    .open { background: #fff4d8; color: var(--warn); }",
            "    .review { background: #eaf1ff; color: #275399; }",
            "    .done { background: #e6f6ed; color: var(--ok); }",
            "    .late { background: #fdecec; color: var(--bad); }",
            "    .detail h3 { margin: 0 0 10px; }",
            "    .detail-row { display: grid; grid-template-columns: 120px 1fr; gap: 10px; padding: 8px 0; border-bottom: 1px solid #edf2f7; }",
            "    .detail-row span:first-child { color: var(--muted); font-weight: 700; }",
            "    .source { margin-top: 10px; border: 1px solid var(--line); border-radius: 8px; padding: 10px; background: #fbfdff; }",
            "    .source strong { display: block; margin-bottom: 4px; }",
            "    @media (max-width: 1050px) { .app { grid-template-columns: 1fr; } aside.nav { position: static; } nav { display: flex; gap: 6px; overflow-x: auto; } .work, .kpis { grid-template-columns: 1fr; } .filters { grid-template-columns: 1fr 1fr; } }",
            "    @media (max-width: 620px) { main { padding: 16px; } .topbar { align-items: start; flex-direction: column; } .filters { grid-template-columns: 1fr; } }",
            "  </style>",
            "</head>",
            "<body>",
            "  <div class=\"app\">",
            "    <aside class=\"nav\">",
            "      <h1>Archiefbeheer</h1>",
            "      <nav>",
            "        <a class=\"active\" href=\"#\">Vernietigingstaken</a>",
            "        <a href=\"#\">Bronnen</a>",
            "        <a href=\"#\">Gebruikers</a>",
            "        <a href=\"#\">Rapportages</a>",
            "      </nav>",
            "    </aside>",
            "    <main>",
            "      <section class=\"topbar\">",
            "        <div>",
            $"          <h2>{modelName}</h2>",
            "          <p class=\"sub\">Operationeel overzicht voor beoordeling, uitvoering en archivering.</p>",
            "        </div>",
            "        <div class=\"actions\">",
            "          <button>Nieuwe taak</button>",
            "          <button class=\"secondary\">Exporteer overzicht</button>",
            "        </div>",
            "      </section>",
            "      <section class=\"kpis\">",
            "        <article class=\"card\"><div class=\"kpi-label\">Open</div><div class=\"kpi-value\">18</div></article>",
            "        <article class=\"card\"><div class=\"kpi-label\">In behandeling</div><div class=\"kpi-value\">7</div></article>",
            "        <article class=\"card\"><div class=\"kpi-label\">Wacht op akkoord</div><div class=\"kpi-value\">5</div></article>",
            "        <article class=\"card\"><div class=\"kpi-label\">Afgerond</div><div class=\"kpi-value\">42</div></article>",
            "      </section>",
            "      <section class=\"work\">",
            "        <div class=\"card\">",
            "          <div class=\"filters\">",
            "            <div><label>Status</label><select><option>Alle statussen</option><option>Open</option><option>Review</option><option>Afgerond</option></select></div>",
            "            <div><label>Datum vanaf</label><input type=\"date\" value=\"2026-06-01\" /></div>",
            "            <div><label>Behandelaar</label><select><option>Alle behandelaars</option><option>S. Jansen</option><option>M. de Vries</option></select></div>",
            "            <div><label>Zoeken</label><input placeholder=\"Zaaknummer of bron\" /></div>",
            "          </div>",
            "          <div class=\"table-wrap\">",
            "            <table>",
            "              <thead><tr><th>Datum</th><th>Status</th><th>Behandelaar</th><th>Proceseigenaar</th><th>Archivaris</th><th>Aantal bronnen</th><th>Actie</th></tr></thead>",
            "              <tbody>",
            "                <tr><td>18-06-2026</td><td><span class=\"badge review\">Review</span></td><td>S. Jansen</td><td>A. Bakker</td><td>L. Peters</td><td>4</td><td><button>Review taak</button></td></tr>",
            "                <tr><td>21-06-2026</td><td><span class=\"badge open\">Open</span></td><td>M. de Vries</td><td>A. Bakker</td><td>L. Peters</td><td>2</td><td><button>Open taak</button></td></tr>",
            "                <tr><td>12-06-2026</td><td><span class=\"badge late\">Verlopen</span></td><td>R. Ahmed</td><td>N. Smit</td><td>L. Peters</td><td>7</td><td><button>Escaleren</button></td></tr>",
            "                <tr><td>05-06-2026</td><td><span class=\"badge done\">Afgerond</span></td><td>S. Jansen</td><td>N. Smit</td><td>L. Peters</td><td>3</td><td><button class=\"secondary\">Bekijk</button></td></tr>",
            "              </tbody>",
            "            </table>",
            "          </div>",
            "        </div>",
            "        <aside class=\"card detail\">",
            "          <h3>Geselecteerde vernietigingstaak</h3>",
            "          <div class=\"detail-row\"><span>Status</span><span>Review</span></div>",
            "          <div class=\"detail-row\"><span>Datum</span><span>18-06-2026</span></div>",
            "          <div class=\"detail-row\"><span>Behandelaar</span><span>S. Jansen</span></div>",
            "          <div class=\"detail-row\"><span>Proceseigenaar</span><span>A. Bakker</span></div>",
            "          <div class=\"detail-row\"><span>Archivaris</span><span>L. Peters</span></div>",
            "          <div class=\"source\"><strong>Bron: Zaakdossier 2021-0042</strong><span>Besluiten en correspondentie rond afgeronde vergunningaanvraag.</span></div>",
            "          <div class=\"source\"><strong>Bron: E-mailarchief</strong><span>Communicatie met betrokken afdeling en proceseigenaar.</span></div>",
            "          <div class=\"actions\" style=\"margin-top:14px\"><button>Markeer als afgerond</button><button class=\"secondary\">Vraag akkoord</button></div>",
            "        </aside>",
            "      </section>",
            "    </main>",
            "  </div>",
            "</body>",
            "</html>"
        });
    }

    private sealed record DomainProfile(
        string WorkspaceTitle,
        string Entity,
        string EntityPlural,
        string NumberLabel,
        string TypeLabel,
        string OwnerLabel,
        string CasePrefix,
        string FirstType,
        string SecondType,
        string ThirdType,
        string FourthType,
        string PrimaryAction,
        string RowAction,
        string DetailHint,
        string FirstName = "",
        string SecondName = "",
        string ThirdName = "",
        string FourthName = "");

    private sealed record PageSpec(
        string PageType,
        string Title,
        string Domain,
        string PrimaryEntity,
        string Audience,
        string PrimaryColor,
        IReadOnlyList<string> Requirements,
        IReadOnlyList<string> Forbidden);

    private sealed record PageBlueprint(
        string PageType,
        string Title,
        string Domain,
        string PrimaryEntity,
        string Layout,
        IReadOnlyList<string> Navigation,
        IReadOnlyList<string> Sections,
        IReadOnlyList<string> Components,
        IReadOnlyList<string> Requirements,
        IReadOnlyList<string> Forbidden);
}
