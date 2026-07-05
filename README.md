# Visma Circle - AI Ontwikkelplatform PoC in C#

Deze map bevat de C#/.NET 10 variant van de proof of concept voor het AI-ontwikkelplatform.

## Wat zit erin

- `VismaCircle.Contracts`: gedeelde events, DTO's en statuswaarden
- `VismaCircle.Infrastructure`: SQLite event store, output store en provider adapters
- `VismaCircle.DesignService`: ontvangt modeldefinities en publiceert de workflow-start
- `VismaCircle.Orchestrator`: stuurt de workflow event-driven aan
- `VismaCircle.PlannerAgent`, `VismaCircle.CoderAgent`, `VismaCircle.TesterAgent`, `VismaCircle.DebugAgent`: losse agents
- `VismaCircle.Ui`: web UI voor metamodel-import, DesignAgent intake, workflow review, versies, kwaliteit en export

## Projectmodel

De ontvangen gegevensmodeldefinitie voor vernietigingstaken staat in [`docs/vernietigingstaken-gegevensmodel.md`](docs/vernietigingstaken-gegevensmodel.md).

## Delen met anderen

Deze repository is bedoeld om via GitHub gedeeld te worden. Lokale runtime-data, logs, build output en persoonlijke instellingen staan in `.gitignore`.

Gebruik [`README-DELEN-INSTALLEREN.md`](README-DELEN-INSTALLEREN.md) als korte installatiehandleiding voor anderen.

## Starten

1. Open een PowerShell-terminal in deze map.
2. Voor gratis lokale LLM-output: installeer Ollama, start Ollama en download een model:

```powershell
ollama pull llama3.2
```

3. Start alle services automatisch:

```powershell
.\scripts\run-all.ps1
```

4. Open daarna `http://127.0.0.1:8080` in je browser.

De demo-pagina staat op:

```text
http://127.0.0.1:8080/demo
```

De UI gebruikt standaard provider `ollama`. Daarmee praat de PoC met de lokale Ollama API op `http://127.0.0.1:11434` en zijn er geen betaalde API-calls nodig. Wil je een ander lokaal model gebruiken:

```powershell
$env:VISMA_CIRCLE_MODEL = 'qwen2.5-coder:7b'
$env:OLLAMA_BASE_URL = 'http://127.0.0.1:11434'
.\scripts\run-all.ps1
```

Voor alleen een droge workflowtest zonder echte LLM kun je in de UI provider `mock` invullen.

## Demo-flow

1. Open `/demo`.
2. Klik in de hoofdapp op `Laad demo vernietigingstaken`.
3. Controleer of de metamodeltekst is omgezet naar PageSpec/JSON.
4. Gebruik eventueel `Spar met DesignAgent` en kies `Gebruik voorstel` of `Gebruik en start workflow`.
5. Start de workflow.
6. Open de workflow en bekijk `Preview`, `Kwaliteit`, `Visual check`, `Timeline`, `Agents`, `Versies`, `Git / SCM`, `Prompts`, `Deelcheck` en `Artifacts`.
7. Gebruik `Maak opnieuw` om v2/v3 te maken. De reviewpagina toont direct of regenerate queued/running is en vergelijkt versies.
8. Gebruik de review-checklist wanneer de pagina slecht is: verkeerd paginatype, mist tabel, mist styling, te veel witruimte of domein klopt niet.
9. Klik bij de beste versie op `Gebruik als beste`.
10. Download de zip-export of open `Eindrapport`.
11. Gebruik `/architecture` om de PoC naast de development-view architectuur uit te leggen.

## Belangrijkste features

- Metamodel-importer voor Nederlandse gegevensmodeltekst.
- Demo mode voor het vernietigingstakenmodel.
- DesignAgent intake met meerdere voorstellen.
- DesignAgent knop `Gebruik en start workflow`, zodat sparren direct een workflow kan starten.
- PageSpec editor zonder handmatig JSON te hoeven schrijven.
- CoderAgent schrijft ook `page-blueprint.json`: gekozen layout, navigatie, secties en componenten.
- Workflowlijst met live status en laatste versienummer.
- Provider health-check en modelbenchmark voor Ollama-modellen.
- TesterAgent met HTML/CSS sanity checks, visual smoke checks en `visual-check.json`.
- Quality gate in de Orchestrator: kwaliteitschecks of visual warnings gaan naar review.
- Versiebeheer per regenerate, inclusief versiecompare en beste versie selecteren.
- Git/SCM-export per workflowversie naar `data/scm/workflows/<categorie>/<workflow-id>`, met handmatige publicatie naar GitHub vanuit de reviewpagina.
- Reviewpagina met review-checklist, live timeline, Agent-detail, Visual check, Deelcheck en downloadbaar eindrapport.
- Architectuurpagina op `/architecture`.
- Zip-export met nette structuur: `src/`, `docs/`, `docs/prompts/`, `tests/`, PageSpec, blueprint, testreport, visual-check, eindrapport en timeline.

## GitHub / SCM export

Elke codegeneratie schrijft een lokale repository naar:

```text
data/scm/workflows/<categorie>/<workflow-id>
```

Als GitHub is ingesteld, schrijft de PoC daarnaast naar een gedeelde repository in:

```text
data/scm/github
```

Daarin komen alle workflows per paginatype onder `categories/<categorie>/<workflow-id>/latest/` en `categories/<categorie>/<workflow-id>/v<nummer>/`. Daardoor kunnen meerdere workflows naar dezelfde GitHub repository worden gepusht zonder dat alles door elkaar komt te staan.

Voorbeelden:

```text
categories/dashboards/<workflow-id>/latest/src/index.html
categories/formulieren/<workflow-id>/latest/src/index.html
categories/login/<workflow-id>/latest/src/index.html
categories/overzichten/<workflow-id>/latest/src/index.html
categories/detailpaginas/<workflow-id>/latest/src/index.html
```

Wil je dat de gegenereerde pagina ook echt naar GitHub wordt gepusht, maak dan eerst een lege GitHub repository aan. Kopieer daarna het voorbeeldbestand:

```powershell
Copy-Item .\config\local-settings.ps1.example .\config\local-settings.ps1
notepad .\config\local-settings.ps1
```

Zet daar je repository in, bijvoorbeeld:

```powershell
$env:VISMA_CIRCLE_GIT_REMOTE_URL = 'https://github.com/<jouw-account>/<jouw-output-repo>.git'
$env:VISMA_CIRCLE_GIT_BRANCH = 'main'
```

Start daarna de PoC opnieuw:

```powershell
.\scripts\run-all.ps1
```

Als `gh auth login` bij jou `CommandNotFoundException` geeft, dan is GitHub CLI niet geinstalleerd. Dat is niet verplicht. Je kunt ook Git Credential Manager/GitHub Desktop gebruiken, of een SSH remote invullen als je SSH al hebt ingesteld.

Optioneel met GitHub CLI:

```powershell
gh auth login
```

Na een workflow zie je in de tab `Git / SCM` de lokale commit, categorie, GitHub-pad en de knop `Publiceer naar GitHub`. Tokens of credentials worden niet in artifacts opgeslagen.

## Wat wordt niet gedeeld

Deze bestanden/mappen zijn bewust lokaal en staan in `.gitignore`:

- `data/`: SQLite database, gegenereerde output, SCM clones en artifacts
- `scripts/logs/`: eventuele lokale logs
- `scripts/visma-circle-pids.txt`: process IDs van jouw draaiende services
- `config/local-settings.ps1`: jouw persoonlijke GitHub remote/branch
- `**/bin/` en `**/obj/`: build output

## Optionele Playwright visual test

Elke projectexport bevat `tests/visual.spec.js`. Die test is optioneel en bedoeld als extra screenshot/sanity check buiten de standaard .NET workflow.

Voorbeeld na export:

```powershell
npm init -y
npm install -D @playwright/test
npx playwright install chromium
npx playwright test
```

Om alles weer te stoppen:

```powershell
.\scripts\stop-all.ps1
```

Handmatig starten kan ook, in aparte terminals:

```powershell
dotnet run --project src\VismaCircle.Orchestrator
dotnet run --project src\VismaCircle.DesignService
dotnet run --project src\VismaCircle.PlannerAgent
dotnet run --project src\VismaCircle.CoderAgent
dotnet run --project src\VismaCircle.TesterAgent
dotnet run --project src\VismaCircle.DebugAgent
dotnet run --project src\VismaCircle.Ui
```

Als je eerst wilt bouwen:

```powershell
dotnet build VismaCircle.PoC.sln
```
