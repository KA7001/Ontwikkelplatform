using System.Text.Json;
using System.Text.Json.Nodes;
using VismaCircle.Contracts;
using VismaCircle.Infrastructure;

AppPaths.EnsureDirectories();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:8081");
builder.Services.AddSingleton(_ => new SqliteDatabase(AppPaths.DatabasePath));
builder.Services.AddSingleton(sp => new FileOutputStore(sp.GetRequiredService<SqliteDatabase>()));
builder.Services.AddSingleton<ProviderAdapterFactory>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { service = ServiceNames.Design, status = "ok" }));
app.MapGet("/workflows", (SqliteDatabase db) => Results.Ok(db.ListWorkflows()));
app.MapGet("/workflows/{workflowId}", (string workflowId, SqliteDatabase db) =>
{
    var workflow = db.GetWorkflow(workflowId);
    return workflow is null
        ? Results.NotFound()
        : Results.Ok(new { workflow, artifacts = db.ListArtifacts(workflowId) });
});
app.MapPost("/assist", async (DesignAssistRequest request, ProviderAdapterFactory providerFactory, CancellationToken cancellationToken) =>
{
    var response = await RunDesignAssistAsync(request, providerFactory, cancellationToken).ConfigureAwait(false);
    return Results.Ok(response);
});
app.MapPost("/submit", async (DesignSubmissionRequest request, SqliteDatabase db, FileOutputStore outputStore, ProviderAdapterFactory providerFactory, CancellationToken cancellationToken) =>
{
    var timestamp = DateTimeOffset.UtcNow;
    var workflowId = Guid.NewGuid().ToString("N");
    var correlationId = Guid.NewGuid().ToString("N");
    var modelDefinitionId = Guid.NewGuid().ToString("N");

    var workflow = new WorkflowSnapshot(
        workflowId,
        correlationId,
        request.TenantId,
        request.MunicipalityId,
        modelDefinitionId,
        request.ModelName,
        request.Provider,
        WorkflowStatuses.Received,
        "planning",
        null,
        timestamp,
        timestamp);
    db.InsertWorkflow(workflow);

    var designReview = await RunDesignReviewAsync(request, workflowId, providerFactory, cancellationToken).ConfigureAwait(false);
    outputStore.SaveText(workflowId, "design-review.md", designReview.ReportMarkdown, "design-review", new
    {
        provider = designReview.Provider,
        designReview.ChangedModel,
        designReview.ChangedConfig,
        designReview.FallbackUsed
    });
    db.InsertAudit(ServiceNames.Design, "design_review_created", workflowId, null, new
    {
        designReview.Provider,
        designReview.ChangedModel,
        designReview.ChangedConfig,
        designReview.FallbackUsed
    });

    var modelDefinition = new ModelDefinitionSnapshot(
        modelDefinitionId,
        workflowId,
        request.ModelName,
        designReview.ModelJson,
        designReview.ConfigJson,
        timestamp);
    db.InsertModelDefinition(modelDefinition);
    db.InsertAudit(ServiceNames.Design, "submit_model", workflowId, null, request);

    var payload = JsonSerializer.SerializeToElement(new
    {
        workflowId,
        modelDefinitionId,
        tenantId = request.TenantId,
        municipalityId = request.MunicipalityId,
        modelName = request.ModelName,
        provider = request.Provider
    });

    var eventEnvelope = new EventEnvelope(
        Guid.NewGuid().ToString("N"),
        EventTypes.DesignSubmitted,
        correlationId,
        null,
        request.TenantId,
        request.MunicipalityId,
        modelDefinitionId,
        workflowId,
        ServiceNames.Design,
        ServiceNames.Orchestrator,
        timestamp,
        payload);

    db.InsertEvent(eventEnvelope);
    db.InsertAudit(ServiceNames.Design, "event_published", workflowId, eventEnvelope.EventId, new { eventType = eventEnvelope.EventType });

    return Results.Accepted($"/workflows/{workflowId}", new { workflowId, correlationId, modelDefinitionId, status = WorkflowStatuses.Received });
});

app.Run();

static async Task<DesignAssistResponse> RunDesignAssistAsync(
    DesignAssistRequest request,
    ProviderAdapterFactory providerFactory,
    CancellationToken cancellationToken)
{
    var provider = providerFactory.Get(request.Provider);
    var intent = InferAssistIntent(request);
    var fallbackRequest = new DesignSubmissionRequest(
        request.TenantId,
        request.MunicipalityId,
        BuildSuggestedModelName(intent.PrimaryEntity, intent.PageType, request.Prompt),
        BuildAssistSeedModelJson(request, intent),
        BuildAssistSeedConfigJson(request, intent),
        request.Provider);
    var fallbackModelJson = BuildDesignReadyModelJson(fallbackRequest);
    var fallbackConfigJson = BuildDesignReadyConfigJson(fallbackRequest);

    try
    {
        var prompt = JsonSerializer.Serialize(new
        {
            userPrompt = request.Prompt,
            inferredPageType = intent.PageType,
            inferredDomain = intent.Domain,
            inferredPrimaryEntity = intent.PrimaryEntity,
            inferredStyle = intent.Style,
            inferredPrimaryColor = intent.PrimaryColor,
            request.CurrentModelJson,
            request.CurrentConfigJson,
            instruction = "Help de gebruiker sparren en zet de wens om naar een concreet pagina-contract voor model/config JSON. De vrije tekst van de gebruiker heeft voorrang boven huidige formulierwaarden."
        });

        var providerResponse = await provider.GenerateAsync(new ProviderRequest(
            prompt,
            """
            Je bent een DesignAgent waarmee een gebruiker kan sparren over wat hij wil bouwen.
            De gebruiker hoeft nog geen compleet model te hebben.
            Help in het Nederlands.
            Maak altijd een bruikbaar eerste voorstel, ook als de wens vaag is.
            Stel daarnaast maximaal 3 open vragen om ontbrekende keuzes scherp te krijgen.

            Belangrijk:
            - Output moet geschikt zijn voor CoderAgent om een complete HTML/CSS pagina te maken.
            - Geen simpele entiteitenlijst.
            - Benoem componenten, layout, states, data, interacties en acceptatiecriteria.
            - Voor dashboards: KPI's, filters, tabel, detailpaneel en acties.
            - Voor login/inlogpagina: maak ALTIJD pageType login, geen dashboard, geen KPI's, geen tabel.
            - Voor formulieren: secties, validatie, verzenden, bevestiging.
            - Voor overzichten: filters, status tabs, datatabel, rij-acties.
            - Als de gebruiker een kleur noemt, verwerk die als primaire huisstijlkleur in configJson.

            Antwoord uitsluitend als geldig JSON-object:
            {
              "replyMarkdown": "Korte reactie aan gebruiker met gekozen richting en vragen.",
              "modelName": "PascalCaseNaam",
              "modelJson": {},
              "configJson": {},
              "openQuestions": [],
              "proposals": [
                { "title": "Optie A", "summary": "kort", "modelName": "Naam", "modelJson": {}, "configJson": {} }
              ]
            }
            """,
            null,
            0.2,
            new Dictionary<string, string>
            {
                ["agent"] = "design-assist",
                ["provider"] = provider.ProviderName
            }), cancellationToken).ConfigureAwait(false);

        if (TryParseDesignAssist(providerResponse.Content, fallbackModelJson, fallbackConfigJson, provider.ProviderName, out var parsed))
        {
            return EnforceAssistContract(parsed, request, intent);
        }
    }
    catch
    {
        // Fall through to deterministic fallback below.
    }

    return EnforceAssistContract(new DesignAssistResponse(
        "Ik heb alvast een eerste bouwopdracht gemaakt. De wens was nog niet volledig genoeg, dus controleer vooral doelgroep, velden, acties en statussen voordat je de workflow start.",
        fallbackRequest.ModelName,
        fallbackModelJson,
        fallbackConfigJson,
        new[]
        {
            "Wie is de primaire gebruiker van deze pagina?",
            "Welke acties moet iemand minimaal kunnen uitvoeren?",
            "Welke statussen of velden zijn verplicht zichtbaar?"
        },
        provider.ProviderName,
        true,
        BuildFallbackProposals(request, intent, provider.ProviderName)), request, intent);
}

static bool TryParseDesignAssist(
    string content,
    string fallbackModelJson,
    string fallbackConfigJson,
    string provider,
    out DesignAssistResponse response)
{
    response = new DesignAssistResponse(string.Empty, "NieuwePagina", fallbackModelJson, fallbackConfigJson, Array.Empty<string>(), provider, true, Array.Empty<DesignAssistProposal>());
    var json = ExtractJsonObject(content);
    if (string.IsNullOrWhiteSpace(json))
    {
        return false;
    }

    try
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var reply = root.TryGetProperty("replyMarkdown", out var replyElement) && replyElement.ValueKind == JsonValueKind.String
            ? replyElement.GetString() ?? string.Empty
            : "Ik heb een eerste pagina-contract opgesteld.";
        var modelName = root.TryGetProperty("modelName", out var modelNameElement) && modelNameElement.ValueKind == JsonValueKind.String
            ? modelNameElement.GetString() ?? "NieuwePagina"
            : "NieuwePagina";
        var modelJson = TryReadJsonProperty(root, "modelJson", out var parsedModelJson)
            ? BuildDesignReadyModelJson(new DesignSubmissionRequest("", "", modelName, parsedModelJson, fallbackConfigJson, provider))
            : fallbackModelJson;
        var configJson = TryReadJsonProperty(root, "configJson", out var parsedConfigJson)
            ? BuildDesignReadyConfigJson(new DesignSubmissionRequest("", "", modelName, modelJson, parsedConfigJson, provider))
            : fallbackConfigJson;
        var questions = root.TryGetProperty("openQuestions", out var questionsElement) && questionsElement.ValueKind == JsonValueKind.Array
            ? questionsElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Take(3)
                .ToArray()
            : Array.Empty<string>();

        var proposals = TryReadProposals(root, provider);
        if (proposals.Count == 0)
        {
            proposals = BuildProposalsFromPrimary(modelName, modelJson, configJson);
        }

        response = new DesignAssistResponse(reply, modelName, modelJson, configJson, questions, provider, false, proposals);
        return true;
    }
    catch (JsonException)
    {
        return false;
    }
}

static IReadOnlyList<DesignAssistProposal> TryReadProposals(JsonElement root, string provider)
{
    if (!root.TryGetProperty("proposals", out var proposalsElement) || proposalsElement.ValueKind != JsonValueKind.Array)
    {
        return Array.Empty<DesignAssistProposal>();
    }

    var proposals = new List<DesignAssistProposal>();
    foreach (var item in proposalsElement.EnumerateArray().Take(3))
    {
        var title = item.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String
            ? titleElement.GetString() ?? "Voorstel"
            : "Voorstel";
        var summary = item.TryGetProperty("summary", out var summaryElement) && summaryElement.ValueKind == JsonValueKind.String
            ? summaryElement.GetString() ?? string.Empty
            : string.Empty;
        var modelName = item.TryGetProperty("modelName", out var modelNameElement) && modelNameElement.ValueKind == JsonValueKind.String
            ? modelNameElement.GetString() ?? "NieuwePagina"
            : "NieuwePagina";
        var modelJson = TryReadJsonProperty(item, "modelJson", out var parsedModelJson)
            ? BuildDesignReadyModelJson(new DesignSubmissionRequest("", "", modelName, parsedModelJson, "{}", provider))
            : string.Empty;
        var configJson = TryReadJsonProperty(item, "configJson", out var parsedConfigJson)
            ? BuildDesignReadyConfigJson(new DesignSubmissionRequest("", "", modelName, modelJson, parsedConfigJson, provider))
            : string.Empty;

        if (!string.IsNullOrWhiteSpace(modelJson) && !string.IsNullOrWhiteSpace(configJson))
        {
            proposals.Add(new DesignAssistProposal(title, summary, modelName, modelJson, configJson));
        }
    }

    return proposals;
}

static IReadOnlyList<DesignAssistProposal> BuildProposalsFromPrimary(string modelName, string modelJson, string configJson)
{
    return new[]
    {
        new DesignAssistProposal("Aanbevolen voorstel", "Meest passend bij je beschrijving.", modelName, modelJson, configJson)
    };
}

static IReadOnlyList<DesignAssistProposal> BuildFallbackProposals(DesignAssistRequest request, AssistIntent intent, string provider)
{
    var baseRequest = new DesignSubmissionRequest(
        request.TenantId,
        request.MunicipalityId,
        BuildSuggestedModelName(intent.PrimaryEntity, intent.PageType, request.Prompt),
        BuildAssistSeedModelJson(request, intent),
        BuildAssistSeedConfigJson(request, intent),
        provider);
    var primaryModel = BuildDesignReadyModelJson(baseRequest);
    var primaryConfig = BuildDesignReadyConfigJson(baseRequest);

    var compactRequest = baseRequest with
    {
        ModelName = $"{BuildSuggestedModelName(intent.PrimaryEntity, intent.PageType, request.Prompt)}Compact",
        ConfigJson = MergeConfigJson(baseRequest.ConfigJson, new JsonObject
        {
            ["density"] = "compact",
            ["style"] = "compact professional operational"
        }.ToJsonString())
    };
    var compactModel = BuildDesignReadyModelJson(compactRequest);
    var compactConfig = BuildDesignReadyConfigJson(compactRequest);

    var reviewRequest = baseRequest with
    {
        ModelName = $"{BuildSuggestedModelName(intent.PrimaryEntity, intent.PageType, request.Prompt)}Review",
        ModelJson = MergeModelJson(baseRequest.ModelJson, new JsonObject
        {
            ["uiRequirements"] = new JsonArray("Maak review-acties prominent zichtbaar.", "Voeg detailpaneel, status en beslisknoppen toe.")
        }.ToJsonString())
    };
    var reviewModel = BuildDesignReadyModelJson(reviewRequest);
    var reviewConfig = BuildDesignReadyConfigJson(reviewRequest);

    return new[]
    {
        new DesignAssistProposal("Aanbevolen", "Gebalanceerde pagina met alle basiscomponenten.", baseRequest.ModelName, primaryModel, primaryConfig),
        new DesignAssistProposal("Compact", "Meer werkgericht met minder witruimte.", compactRequest.ModelName, compactModel, compactConfig),
        new DesignAssistProposal("Reviewgericht", "Legt nadruk op status, details en beslisacties.", reviewRequest.ModelName, reviewModel, reviewConfig)
    };
}

static DesignAssistResponse EnforceAssistContract(DesignAssistResponse response, DesignAssistRequest request, AssistIntent intent)
{
    var normalizedModelJson = NormalizeModelForIntent(response.ModelName, response.ModelJson, response.ConfigJson, request.Provider, intent);
    var normalizedConfigJson = NormalizeConfigForIntent(response.ModelName, normalizedModelJson, response.ConfigJson, request.Provider, intent);
    var proposals = (response.Proposals ?? Array.Empty<DesignAssistProposal>())
        .Select(proposal => EnforceProposalContract(proposal, request.Provider, intent))
        .ToArray();

    return response with
    {
        ModelName = BuildSuggestedModelName(intent.PrimaryEntity, intent.PageType, request.Prompt),
        ModelJson = normalizedModelJson,
        ConfigJson = normalizedConfigJson,
        Proposals = proposals.Length > 0 ? proposals : Array.Empty<DesignAssistProposal>()
    };
}

static DesignAssistProposal EnforceProposalContract(DesignAssistProposal proposal, string provider, AssistIntent intent)
{
    var modelJson = NormalizeModelForIntent(proposal.ModelName, proposal.ModelJson, proposal.ConfigJson, provider, intent);
    var configJson = NormalizeConfigForIntent(proposal.ModelName, modelJson, proposal.ConfigJson, provider, intent);
    return proposal with
    {
        ModelName = BuildSuggestedModelName(intent.PrimaryEntity, intent.PageType, proposal.ModelName),
        ModelJson = modelJson,
        ConfigJson = configJson
    };
}

static string NormalizeModelForIntent(string modelName, string modelJson, string configJson, string provider, AssistIntent intent)
{
    var model = ParseObjectOrWrap(modelJson, "rawModelInput");
    model["pageType"] = intent.PageType;
    model["domain"] = intent.Domain;
    model["primaryEntity"] = intent.PrimaryEntity;
    model["audience"] = intent.PageType.Equals("login", StringComparison.OrdinalIgnoreCase) ? "medewerker" : ReadString(model, "audience", "gemeente medewerker");
    return BuildDesignReadyModelJson(new DesignSubmissionRequest("", "", modelName, model.ToJsonString(), configJson, provider));
}

static string NormalizeConfigForIntent(string modelName, string modelJson, string configJson, string provider, AssistIntent intent)
{
    var config = ParseObjectOrWrap(configJson, "rawConfigInput");
    config["pageTypeLock"] = intent.PageType;
    config["primaryColor"] = intent.PrimaryColor;
    config["style"] = intent.Style;
    return BuildDesignReadyConfigJson(new DesignSubmissionRequest("", "", modelName, modelJson, config.ToJsonString(), provider));
}

static AssistIntent InferAssistIntent(DesignAssistRequest request)
{
    var prompt = request.Prompt ?? string.Empty;
    var lowerPrompt = prompt.ToLowerInvariant();
    var pageType = request.PageType;
    if (lowerPrompt.Contains("inlog") || lowerPrompt.Contains("login") || lowerPrompt.Contains("aanmelden"))
    {
        pageType = "login";
    }
    else if (lowerPrompt.Contains("formulier") || lowerPrompt.Contains("melden") || lowerPrompt.Contains("aanvraag indienen"))
    {
        pageType = "form";
    }
    else if (lowerPrompt.Contains("overzicht") || lowerPrompt.Contains("lijst") || lowerPrompt.Contains("tabel"))
    {
        pageType = "overview";
    }
    else if (lowerPrompt.Contains("detail"))
    {
        pageType = "detail";
    }
    else if (string.IsNullOrWhiteSpace(pageType))
    {
        pageType = "dashboard";
    }

    var primaryEntity = string.IsNullOrWhiteSpace(request.PrimaryEntity) || IsDefaultTemplateEntity(request.PrimaryEntity, lowerPrompt)
        ? InferEntityFromPrompt(prompt, pageType)
        : request.PrimaryEntity.Trim();
    var domain = string.IsNullOrWhiteSpace(request.Domain) || IsDefaultTemplateDomain(request.Domain, lowerPrompt)
        ? InferDomainFromPrompt(prompt, pageType)
        : request.Domain.Trim();
    var (primaryColor, style) = InferStyleFromPrompt(prompt, pageType);

    return new AssistIntent(pageType, domain, primaryEntity, primaryColor, style);
}

static bool IsDefaultTemplateEntity(string value, string lowerPrompt)
{
    return value.Equals("Vernietigingstaak", StringComparison.OrdinalIgnoreCase)
        && !lowerPrompt.Contains("vernietiging");
}

static bool IsDefaultTemplateDomain(string value, string lowerPrompt)
{
    return value.Equals("archiefbeheer", StringComparison.OrdinalIgnoreCase)
        && !lowerPrompt.Contains("archief");
}

static string InferEntityFromPrompt(string prompt, string pageType)
{
    var lowerPrompt = prompt.ToLowerInvariant();
    if (pageType.Equals("login", StringComparison.OrdinalIgnoreCase))
    {
        return lowerPrompt.Contains("medewerker") ? "MedewerkerLogin" : "Login";
    }

    if (lowerPrompt.Contains("vergunning"))
    {
        return "Vergunningaanvraag";
    }

    if (lowerPrompt.Contains("burger"))
    {
        return "Burger";
    }

    if (lowerPrompt.Contains("zaak"))
    {
        return "Zaak";
    }

    return "Pagina";
}

static string InferDomainFromPrompt(string prompt, string pageType)
{
    var lowerPrompt = prompt.ToLowerInvariant();
    if (pageType.Equals("login", StringComparison.OrdinalIgnoreCase))
    {
        return "toegangsbeheer";
    }

    if (lowerPrompt.Contains("vergunning"))
    {
        return "vergunningverlening";
    }

    if (lowerPrompt.Contains("burger"))
    {
        return "burgerzaken";
    }

    return "gemeentelijke dienstverlening";
}

static (string PrimaryColor, string Style) InferStyleFromPrompt(string prompt, string pageType)
{
    var lowerPrompt = prompt.ToLowerInvariant();
    if (lowerPrompt.Contains("rood") || lowerPrompt.Contains("rode"))
    {
        return ("#b4232a", pageType.Equals("login", StringComparison.OrdinalIgnoreCase) ? "secure calm red municipal" : "professional red municipal");
    }

    if (lowerPrompt.Contains("groen") || lowerPrompt.Contains("groene"))
    {
        return ("#146c43", "professional green municipal");
    }

    if (lowerPrompt.Contains("blauw") || lowerPrompt.Contains("blauwe"))
    {
        return ("#123b66", "professional blue municipal");
    }

    return ("#123b66", pageType.Equals("login", StringComparison.OrdinalIgnoreCase) ? "secure calm professional" : "professional operational");
}

static string BuildAssistSeedModelJson(DesignAssistRequest request, AssistIntent intent)
{
    var primaryEntity = intent.PrimaryEntity;
    var domain = intent.Domain;
    var pageType = intent.PageType;

    var model = new JsonObject
    {
        ["pageType"] = pageType,
        ["domain"] = domain,
        ["audience"] = pageType.Equals("login", StringComparison.OrdinalIgnoreCase) ? "medewerker" : "gemeente medewerker",
        ["primaryEntity"] = primaryEntity,
        ["goal"] = request.Prompt,
        ["entities"] = pageType.Equals("login", StringComparison.OrdinalIgnoreCase)
            ? new JsonArray(new JsonObject
            {
                ["name"] = "MedewerkerAccount",
                ["fields"] = new JsonArray(
                    new JsonObject { ["name"] = "E-mailadres", ["type"] = "email" },
                    new JsonObject { ["name"] = "Wachtwoord", ["type"] = "password" },
                    new JsonObject { ["name"] = "Organisatie", ["type"] = "text" })
            })
            : new JsonArray(new JsonObject
            {
                ["name"] = primaryEntity,
                ["fields"] = new JsonArray(
                    new JsonObject { ["name"] = "Naam", ["type"] = "text" },
                    new JsonObject { ["name"] = "Status", ["type"] = "text" },
                    new JsonObject { ["name"] = "Datum", ["type"] = "date" })
            }),
        ["uiRequirements"] = pageType.Equals("login", StringComparison.OrdinalIgnoreCase)
            ? new JsonArray(
                "Maak een volledige inlogpagina, geen dashboard.",
                "Gebruik een rode huisstijl als primaire kleur.",
                "Toon velden voor e-mailadres en wachtwoord.",
                "Voeg knoppen toe voor Inloggen en Inloggen met organisatieaccount.",
                "Voeg links toe voor wachtwoord vergeten, privacy en toegankelijkheid.",
                "Toon veilige omgeving/trust signal en foutmelding-state.")
            : new JsonArray("Maak een complete bruikbare pagina met echte voorbeelddata.")
    };

    return model.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

static string BuildAssistSeedConfigJson(DesignAssistRequest request, AssistIntent intent)
{
    var pageType = intent.PageType;
    var config = new JsonObject
    {
        ["theme"] = "municipal",
        ["primaryColor"] = intent.PrimaryColor,
        ["secondaryColor"] = pageType.Equals("login", StringComparison.OrdinalIgnoreCase) ? "#7f1d1d" : "#0e5a8a",
        ["layout"] = pageType.Equals("dashboard", StringComparison.OrdinalIgnoreCase)
            ? "sidebar dashboard"
            : pageType.Equals("login", StringComparison.OrdinalIgnoreCase) ? "centered split login" : "structured page",
        ["style"] = intent.Style,
        ["language"] = "nl",
        ["visualRequirements"] = pageType.Equals("login", StringComparison.OrdinalIgnoreCase)
            ? new JsonArray(
                "Gebruik een professionele rode huisstijl.",
                "Maak een rustige veilige loginervaring.",
                "Geen KPI-kaarten, filters, dashboardtabel of detailpaneel.",
                "Gebruik geen standaard blauwe dashboardstijl.",
                "Zorg dat de login card centraal en volledig ingevuld is.")
            : new JsonArray("Gebruik een professionele overheidstijl.")
    };

    return config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

static string BuildSuggestedModelName(string primaryEntity, string pageType, string prompt)
{
    var baseName = !string.IsNullOrWhiteSpace(primaryEntity)
        ? primaryEntity
        : prompt.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "NieuwePagina";
    return $"{ToPascalCase(baseName)}{ToPascalCase(string.IsNullOrWhiteSpace(pageType) ? "Pagina" : pageType)}";
}

static string ToPascalCase(string value)
{
    var parts = value
        .Normalize()
        .Split([' ', '-', '_', '.', ',', ';', ':', '/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    var text = string.Concat(parts.Select(part => char.ToUpperInvariant(part[0]) + (part.Length > 1 ? part[1..] : string.Empty)));
    return string.IsNullOrWhiteSpace(text) ? "NieuwePagina" : text;
}

static async Task<DesignReviewResult> RunDesignReviewAsync(
    DesignSubmissionRequest request,
    string workflowId,
    ProviderAdapterFactory providerFactory,
    CancellationToken cancellationToken)
{
    var provider = providerFactory.Get(request.Provider);
    var originalModelJson = BuildDesignReadyModelJson(request);
    var originalConfigJson = BuildDesignReadyConfigJson(request);
    var fallbackReport = BuildFallbackDesignReport(request, provider.ProviderName, "Provider review is overgeslagen of kon niet betrouwbaar worden verwerkt. De DesignAgent heeft daarom zelf een gestructureerde bouwopdracht gemaakt.");

    try
    {
        var prompt = JsonSerializer.Serialize(new
        {
            workflowId,
            request.TenantId,
            request.MunicipalityId,
            request.ModelName,
            modelJson = request.ModelJson,
            configJson = request.ConfigJson,
            instruction = "Zet de ruwe input om naar een design-ready bouwopdracht voor PlannerAgent en CoderAgent."
        });

        var response = await provider.GenerateAsync(new ProviderRequest(
            prompt,
            """
            Je bent de DesignAgent van het Visma Circle AI Ontwikkelplatform.
            Je helpt een engineer voordat de workflow start.
            Taken:
            - Valideer of modelJson en configJson bruikbaar zijn.
            - Zet ruwe domeininput om naar een concrete bouwopdracht voor een webpagina.
            - Vul ontbrekende maar logische UI-intentie aan, zoals pageType, audience, primaryEntity, relaties, componenten, navigatie, states en acceptanceCriteria.
            - Behoud domeinbetekenis; verzin geen compleet ander gegevensmodel.
            - Maak overheid/municipal UI concreet en professioneel.
            - Geef CoderAgent expliciete componenten en kwaliteitseisen zodat er geen simpele entiteitenlijst ontstaat.
            - Antwoord uitsluitend als geldig JSON-object, zonder markdown.

            Verwacht schema:
            {
              "normalizedModelJson": {
                "pageType": "dashboard | login | overview | form | detail",
                "domain": "kort domein",
                "audience": "doelgroep",
                "primaryEntity": "hoofdobject",
                "entities": [],
                "designBrief": {
                  "purpose": "wat de pagina moet doen",
                  "userTasks": [],
                  "requiredComponents": [],
                  "navigation": [],
                  "states": [],
                  "sampleDataRules": [],
                  "acceptanceCriteria": [],
                  "qualityBar": [],
                  "forbiddenOutput": []
                }
              },
              "normalizedConfigJson": {
                "theme": "municipal",
                "layout": "concrete layout",
                "style": "professional operational",
                "language": "nl",
                "componentRules": [],
                "visualRequirements": []
              },
              "reviewMarkdown": "Korte Nederlandstalige review met gemaakte designkeuzes, risico's en instructies voor Planner/Coder.",
              "changedModel": true,
              "changedConfig": true
            }
            """,
            null,
            0.1,
            new Dictionary<string, string>
            {
                ["workflowId"] = workflowId,
                ["modelName"] = request.ModelName,
                ["agent"] = "design"
            }), cancellationToken).ConfigureAwait(false);

        if (!TryParseDesignReview(response.Content, originalModelJson, originalConfigJson, provider.ProviderName, out var result))
        {
            return new DesignReviewResult(originalModelJson, originalConfigJson, fallbackReport, provider.ProviderName, false, false, true);
        }

        return EnforceDesignReviewContract(request, originalModelJson, originalConfigJson, result);
    }
    catch (Exception exception)
    {
        var report = BuildFallbackDesignReport(request, provider.ProviderName, $"Provider review faalde: {exception.Message}");
        return new DesignReviewResult(originalModelJson, originalConfigJson, report, provider.ProviderName, false, false, true);
    }
}

static string BuildDesignReadyModelJson(DesignSubmissionRequest request)
{
    var model = ParseObjectOrWrap(request.ModelJson, "rawModelInput");
    var pageType = ReadString(model, "pageType", InferPageType(request.ModelName, model));
    var primaryEntity = ReadString(model, "primaryEntity", InferPrimaryEntity(request.ModelName, model));
    var domain = ReadString(model, "domain", InferDomain(request.ModelName, primaryEntity));
    var audience = ReadString(model, "audience", "gemeente medewerker");

    model["pageType"] = pageType;
    model["domain"] = domain;
    model["audience"] = audience;
    model["primaryEntity"] = primaryEntity;
    model["pageSpec"] = new JsonObject
    {
        ["locked"] = true,
        ["pageType"] = pageType,
        ["domain"] = domain,
        ["primaryEntity"] = primaryEntity,
        ["audience"] = audience,
        ["title"] = BuildSuggestedModelName(primaryEntity, pageType, request.ModelName),
        ["requiredComponents"] = BuildRequiredComponents(pageType),
        ["forbiddenOutput"] = BuildForbiddenOutput(pageType)
    };
    model["designBrief"] = new JsonObject
    {
        ["purpose"] = BuildPurpose(pageType, primaryEntity, domain),
        ["targetUsers"] = new JsonArray(audience),
        ["userTasks"] = BuildUserTasks(pageType, primaryEntity),
        ["requiredComponents"] = BuildRequiredComponents(pageType),
        ["navigation"] = BuildNavigation(pageType, primaryEntity),
        ["states"] = new JsonArray("empty", "loading", "error", "success", "needs_review"),
        ["sampleDataRules"] = new JsonArray(
            "Gebruik realistische Nederlandse voorbeelddata.",
            "Gebruik geen generieke namen zoals Jan Doe.",
            "Gebruik statuswaarden die passen bij het domein.",
            "Vul tabellen, KPI's en detailpanelen zichtbaar met voorbeeldinhoud."),
        ["acceptanceCriteria"] = BuildAcceptanceCriteria(pageType, primaryEntity),
        ["qualityBar"] = new JsonArray(
            "De pagina voelt als een professioneel intern overheidssysteem.",
            "Geen horizontale pagina-scroll op desktop of mobiel.",
            "Geen overlappende tekst, lege kaarten of willekeurige knoppen.",
            "Gebruik duidelijke statusbadges, consistente spacing en leesbare tabellen.",
            "De eerste viewport laat direct zien welk probleem de pagina oplost."),
        ["forbiddenOutput"] = BuildForbiddenOutput(pageType)
    };

    return model.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

static string BuildDesignReadyConfigJson(DesignSubmissionRequest request)
{
    var config = ParseObjectOrWrap(request.ConfigJson, "rawConfigInput");
    var model = ParseObjectOrWrap(request.ModelJson, "rawModelInput");
    var pageType = ReadString(model, "pageType", InferPageType(request.ModelName, model));

    config["theme"] = ReadString(config, "theme", "municipal");
    config["pageTypeLock"] = pageType;
    config["layout"] = LayoutForPageType(pageType);
    config["style"] = ReadString(config, "style", "professional operational");
    config["language"] = ReadString(config, "language", "nl");
    config["density"] = ReadString(config, "density", pageType.Equals("dashboard", StringComparison.OrdinalIgnoreCase) ? "compact" : "comfortable");
    config["componentRules"] = new JsonArray(
        "Gebruik vaste responsive grid/flex layouts.",
        "Gebruik iconische of compacte acties waar logisch.",
        "Toon primaire acties boven de fold.",
        "Zorg dat knoppen en tabelcellen tekst niet afkappen zonder tooltip/title.");
    config["visualRequirements"] = new JsonArray(
        "Gebruik een rustige zakelijke overheidstijl.",
        "Gebruik voldoende contrast en duidelijke typografie.",
        "Vermijd marketing hero's voor operationele tools.",
        "Gebruik kaarten alleen voor KPI's, herhaalde items of panelen met echte inhoud.",
        "Gebruik geen decoratieve gradient-orbs of lege illustraties.");

    return config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

static string MergeModelJson(string baseJson, string patchJson) => MergeJson(baseJson, patchJson);

static string MergeConfigJson(string baseJson, string patchJson) => MergeJson(baseJson, patchJson);

static string MergeJson(string baseJson, string patchJson)
{
    var target = ParseObjectOrWrap(baseJson, "value");
    var patch = ParseObjectOrWrap(patchJson, "value");
    foreach (var item in patch)
    {
        target[item.Key] = item.Value?.DeepClone();
    }

    return target.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

static JsonObject ParseObjectOrWrap(string json, string fallbackPropertyName)
{
    try
    {
        var node = JsonNode.Parse(json);
        if (node is JsonObject obj)
        {
            return obj.DeepClone().AsObject();
        }
    }
    catch (JsonException)
    {
    }

    return new JsonObject
    {
        [fallbackPropertyName] = json
    };
}

static string ReadString(JsonObject obj, string propertyName, string fallback)
{
    return obj.TryGetPropertyValue(propertyName, out var value) && value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
        ? text
        : fallback;
}

static string InferPageType(string modelName, JsonObject model)
{
    var text = $"{modelName} {model.ToJsonString()}";
    if (text.Contains("login", StringComparison.OrdinalIgnoreCase) || text.Contains("inlog", StringComparison.OrdinalIgnoreCase))
    {
        return "login";
    }

    if (text.Contains("formulier", StringComparison.OrdinalIgnoreCase) || text.Contains("melding", StringComparison.OrdinalIgnoreCase))
    {
        return "form";
    }

    if (text.Contains("detail", StringComparison.OrdinalIgnoreCase))
    {
        return "detail";
    }

    if (text.Contains("overzicht", StringComparison.OrdinalIgnoreCase))
    {
        return "overview";
    }

    return "dashboard";
}

static string InferPrimaryEntity(string modelName, JsonObject model)
{
    if (model.TryGetPropertyValue("entities", out var entitiesNode) && entitiesNode is JsonArray entities)
    {
        var firstEntityName = entities
            .OfType<JsonObject>()
            .Select(entity => ReadString(entity, "name", string.Empty))
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
        if (!string.IsNullOrWhiteSpace(firstEntityName))
        {
            return firstEntityName;
        }
    }

    if (modelName.Contains("Vernietiging", StringComparison.OrdinalIgnoreCase))
    {
        return "Vernietigingstaak";
    }

    if (modelName.Contains("Burger", StringComparison.OrdinalIgnoreCase))
    {
        return "Burger";
    }

    return modelName;
}

static string InferDomain(string modelName, string primaryEntity)
{
    var text = $"{modelName} {primaryEntity}";
    if (text.Contains("Vernietiging", StringComparison.OrdinalIgnoreCase))
    {
        return "archiefbeheer";
    }

    if (text.Contains("Burger", StringComparison.OrdinalIgnoreCase))
    {
        return "burgerzaken";
    }

    return "gemeentelijke dienstverlening";
}

static string LayoutForPageType(string pageType)
{
    return pageType.ToLowerInvariant() switch
    {
        "login" => "centered split login",
        "form" => "guided form",
        "overview" => "data overview",
        "detail" => "detail workspace",
        _ => "sidebar dashboard"
    };
}

static string BuildPurpose(string pageType, string primaryEntity, string domain)
{
    return pageType.ToLowerInvariant() switch
    {
        "login" => "Bied veilige, duidelijke toegang tot de applicatie.",
        "form" => $"Laat gebruikers een {primaryEntity.ToLowerInvariant()} zorgvuldig invoeren of melden binnen {domain}.",
        "detail" => $"Toon alle relevante informatie en acties voor een geselecteerde {primaryEntity}.",
        "overview" => $"Geef een filterbaar overzicht van {primaryEntity} records voor snelle beoordeling.",
        _ => $"Geef medewerkers overzicht, prioriteit en acties rond {primaryEntity} binnen {domain}."
    };
}

static JsonArray BuildUserTasks(string pageType, string primaryEntity)
{
    return pageType.ToLowerInvariant() switch
    {
        "login" => new JsonArray("inloggen", "wachtwoord herstellen", "organisatieaccount gebruiken", "foutmelding begrijpen"),
        "form" => new JsonArray("gegevens invullen", "verplichte velden controleren", "concept controleren", "formulier verzenden"),
        "detail" => new JsonArray("details lezen", "status beoordelen", "gerelateerde informatie bekijken", "actie uitvoeren"),
        "overview" => new JsonArray("zoeken", "filteren", "sorteren", "record openen", "status vergelijken"),
        _ => new JsonArray("werkvoorraad scannen", "filteren op status", "record selecteren", "detail beoordelen", "vervolgactie uitvoeren")
    };
}

static JsonArray BuildRequiredComponents(string pageType)
{
    return pageType.ToLowerInvariant() switch
    {
        "login" => new JsonArray("brandHeader", "loginCard", "usernameField", "passwordField", "rememberOption", "primaryLoginButton", "forgotPasswordLink", "securityNotice"),
        "form" => new JsonArray("pageHeader", "sectionedForm", "validationSummary", "inputFields", "textareaFields", "submitActions", "confirmationState"),
        "detail" => new JsonArray("pageHeader", "summaryPanel", "statusBadge", "detailSections", "relatedItems", "actionBar", "auditTimeline"),
        "overview" => new JsonArray("pageHeader", "filterBar", "searchInput", "statusTabs", "dataTable", "pagination", "rowActions"),
        _ => new JsonArray("sidebarOrTopNav", "pageHeader", "kpiCards", "filterBar", "statusTabs", "dataTable", "detailPanel", "actionBar")
    };
}

static JsonArray BuildForbiddenOutput(string pageType)
{
    var output = new JsonArray(
        "Geen implementatieplan als eindoutput.",
        "Geen simpele entiteitenlijst.",
        "Geen lege witte cards zonder inhoud.",
        "Geen placeholderlinks die als hoofdinteractie voelen.",
        "Geen absolute-position layout die kan overlappen.");

    switch (pageType.ToLowerInvariant())
    {
        case "login":
            output.Add("Geen dashboard, KPI-kaarten of datatabel als hoofdscherm.");
            break;
        case "form":
            output.Add("Geen dashboard, KPI-kaarten of datatabel als hoofdscherm.");
            output.Add("Geen loginformulier maken.");
            break;
        case "overview":
            output.Add("Geen detailpagina als hoofdscherm.");
            output.Add("Geen loginformulier maken.");
            break;
        case "detail":
            output.Add("Geen dashboard als hoofdscherm.");
            output.Add("Geen loginformulier maken.");
            break;
        default:
            output.Add("Geen loginformulier of wachtwoordvelden maken.");
            break;
    }

    return output;
}

static JsonArray BuildNavigation(string pageType, string primaryEntity)
{
    return pageType.ToLowerInvariant() switch
    {
        "login" => new JsonArray("Help", "Privacy", "Toegankelijkheid"),
        "form" => new JsonArray("Overzicht", "Nieuw formulier", "Concepten"),
        _ => new JsonArray("Dashboard", $"{primaryEntity} overzicht", "Rapportages", "Instellingen")
    };
}

static JsonArray BuildAcceptanceCriteria(string pageType, string primaryEntity)
{
    var criteria = new JsonArray(
        "De output is een complete HTML-pagina met inline CSS.",
        "Alle zichtbare labels zijn Nederlandstalig.",
        "De pagina is responsive en bruikbaar op desktop en mobiel.",
        "Er is realistische voorbeelddata aanwezig.",
        "Er zijn duidelijke primaire en secundaire acties.");

    if (pageType.Equals("dashboard", StringComparison.OrdinalIgnoreCase))
    {
        criteria.Add("Het dashboard bevat KPI-kaarten met zichtbare getallen.");
        criteria.Add($"Het dashboard bevat een tabel waarin {primaryEntity} centraal staat.");
        criteria.Add("Het dashboard bevat filters en een detailpaneel.");
    }
    else if (pageType.Equals("login", StringComparison.OrdinalIgnoreCase))
    {
        criteria.Add("De pagina bevat een loginformulier met e-mailadres en wachtwoord.");
        criteria.Add("De pagina bevat geen KPI's, dashboardtabel of operationele werkvoorraad.");
    }
    else if (pageType.Equals("form", StringComparison.OrdinalIgnoreCase))
    {
        criteria.Add("Het formulier bevat secties, verplichte velden, validatie en verzendacties.");
        criteria.Add("Het formulier bevat geen dashboard of KPI-strip als hoofdscherm.");
    }
    else if (pageType.Equals("overview", StringComparison.OrdinalIgnoreCase))
    {
        criteria.Add("Het overzicht bevat filters, statustabs, datatabel en rij-acties.");
        criteria.Add("Het overzicht is geen detailpagina en geen dashboard met KPI-strip.");
    }
    else if (pageType.Equals("detail", StringComparison.OrdinalIgnoreCase))
    {
        criteria.Add("De detailpagina bevat metadata, gerelateerde items, tijdlijn en acties.");
        criteria.Add("De detailpagina is geen dashboard of overzichtstabel als hoofdscherm.");
    }

    return criteria;
}

static bool TryParseDesignReview(
    string content,
    string originalModelJson,
    string originalConfigJson,
    string provider,
    out DesignReviewResult result)
{
    result = new DesignReviewResult(
        originalModelJson,
        originalConfigJson,
        BuildFallbackDesignReport(null, provider, "Provider gaf geen bruikbare design-review terug."),
        provider,
        false,
        false,
        true);

    var json = ExtractJsonObject(content);
    if (string.IsNullOrWhiteSpace(json))
    {
        return false;
    }

    try
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var modelJson = TryReadJsonProperty(root, "normalizedModelJson", out var normalizedModel)
            ? normalizedModel
            : originalModelJson;
        var configJson = TryReadJsonProperty(root, "normalizedConfigJson", out var normalizedConfig)
            ? normalizedConfig
            : originalConfigJson;
        var reviewMarkdown = root.TryGetProperty("reviewMarkdown", out var reviewElement) && reviewElement.ValueKind == JsonValueKind.String
            ? reviewElement.GetString() ?? string.Empty
            : string.Empty;
        var changedModel = root.TryGetProperty("changedModel", out var changedModelElement) && changedModelElement.ValueKind == JsonValueKind.True;
        var changedConfig = root.TryGetProperty("changedConfig", out var changedConfigElement) && changedConfigElement.ValueKind == JsonValueKind.True;

        if (string.IsNullOrWhiteSpace(reviewMarkdown))
        {
            reviewMarkdown = BuildFallbackDesignReport(null, provider, "Model en configuratie zijn gecontroleerd, maar de provider gaf geen toelichting terug.");
        }

        result = new DesignReviewResult(modelJson, configJson, reviewMarkdown, provider, changedModel, changedConfig, false);
        return true;
    }
    catch (JsonException)
    {
        return false;
    }
}

static bool TryReadJsonProperty(JsonElement root, string propertyName, out string json)
{
    json = string.Empty;
    if (!root.TryGetProperty(propertyName, out var element))
    {
        return false;
    }

    if (element.ValueKind == JsonValueKind.String)
    {
        var value = element.GetString() ?? string.Empty;
        json = NormalizeJsonOrOriginal(value);
        return !string.IsNullOrWhiteSpace(json);
    }

    json = JsonSerializer.Serialize(element, new JsonSerializerOptions { WriteIndented = true });
    return true;
}

static string NormalizeJsonOrOriginal(string value)
{
    try
    {
        using var document = JsonDocument.Parse(value);
        return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
    }
    catch (JsonException)
    {
        return value;
    }
}

static string ExtractJsonObject(string content)
{
    var trimmed = content.Trim();
    if (trimmed.StartsWith("```", StringComparison.Ordinal))
    {
        var firstNewLine = trimmed.IndexOf('\n');
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (firstNewLine >= 0 && lastFence > firstNewLine)
        {
            trimmed = trimmed[(firstNewLine + 1)..lastFence].Trim();
        }
    }

    var start = trimmed.IndexOf('{');
    var end = trimmed.LastIndexOf('}');
    return start >= 0 && end > start
        ? trimmed[start..(end + 1)]
        : trimmed;
}

static string BuildFallbackDesignReport(DesignSubmissionRequest? request, string provider, string reason)
{
    var modelName = request?.ModelName ?? "model";
    return $"""
        # DesignAgent review

        Provider: {provider}

        De DesignAgent heeft de input niet aangepast.

        Reden: {reason}

        Advies voor {modelName}:
        - Controleer of modelJson de entiteiten, attributen en relaties expliciet beschrijft.
        - Controleer of configJson het paginatype, doelgroep, layout, componenten en acceptatiecriteria benoemt.
        - Gebruik concrete Nederlandse voorbeelddata en duidelijke overheidsterminologie.
        """;
}

static DesignReviewResult EnforceDesignReviewContract(
    DesignSubmissionRequest request,
    string originalModelJson,
    string originalConfigJson,
    DesignReviewResult result)
{
    var originalModel = ParseObjectOrWrap(originalModelJson, "rawModelInput");
    var providerModel = ParseObjectOrWrap(result.ModelJson, "rawModelInput");
    var pageType = ReadString(originalModel, "pageType", InferPageType(request.ModelName, originalModel));
    var primaryEntity = ReadString(originalModel, "primaryEntity", InferPrimaryEntity(request.ModelName, originalModel));
    var domain = ReadString(originalModel, "domain", InferDomain(request.ModelName, primaryEntity));
    var audience = ReadString(originalModel, "audience", "gemeente medewerker");

    providerModel["pageType"] = pageType;
    providerModel["primaryEntity"] = primaryEntity;
    providerModel["domain"] = domain;
    providerModel["audience"] = audience;

    var normalizedModelJson = BuildDesignReadyModelJson(request with
    {
        ModelJson = providerModel.ToJsonString(),
        ConfigJson = originalConfigJson
    });

    var providerConfig = ParseObjectOrWrap(result.ConfigJson, "rawConfigInput");
    providerConfig["pageTypeLock"] = pageType;
    providerConfig["layout"] = LayoutForPageType(pageType);
    var normalizedConfigJson = BuildDesignReadyConfigJson(request with
    {
        ModelJson = normalizedModelJson,
        ConfigJson = providerConfig.ToJsonString()
    });

    return result with
    {
        ModelJson = normalizedModelJson,
        ConfigJson = normalizedConfigJson,
        ChangedModel = result.ChangedModel || !JsonEquivalent(normalizedModelJson, result.ModelJson),
        ChangedConfig = result.ChangedConfig || !JsonEquivalent(normalizedConfigJson, result.ConfigJson)
    };
}

static bool JsonEquivalent(string left, string right)
{
    try
    {
        using var leftDoc = JsonDocument.Parse(left);
        using var rightDoc = JsonDocument.Parse(right);
        return JsonSerializer.Serialize(leftDoc.RootElement) == JsonSerializer.Serialize(rightDoc.RootElement);
    }
    catch (JsonException)
    {
        return string.Equals(left, right, StringComparison.Ordinal);
    }
}

sealed record DesignReviewResult(
    string ModelJson,
    string ConfigJson,
    string ReportMarkdown,
    string Provider,
    bool ChangedModel,
    bool ChangedConfig,
    bool FallbackUsed);

sealed record AssistIntent(string PageType, string Domain, string PrimaryEntity, string PrimaryColor, string Style);
