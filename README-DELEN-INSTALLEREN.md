# Installeren en starten

Deze handleiding is voor iemand die deze PoC via GitHub clone of als zip downloadt.

## Vereisten

- Windows met PowerShell
- .NET SDK 10
- Ollama, als je gratis lokaal met een LLM wilt draaien
- Git, als je de repository wilt clonen of gegenereerde output naar GitHub wilt publiceren

Controleer of .NET werkt:

```powershell
dotnet --version
```

Controleer of Ollama werkt:

```powershell
ollama --version
```

Download daarna een lokaal model:

```powershell
ollama pull llama3.2
```

## Starten

Clone de repository of pak de zip uit. Open daarna PowerShell in de map `dotnet-poc`.

Bouw het project:

```powershell
dotnet build VismaCircle.PoC.sln
```

Start alle services:

```powershell
.\scripts\run-all.ps1
```

Open daarna in je browser:

```text
http://127.0.0.1:8080
```

## Eerste workflow

1. Open `http://127.0.0.1:8080`.
2. Kies een template of klik op `Laad demo vernietigingstaken`.
3. Gebruik eventueel `Spar met DesignAgent`.
4. Klik op `Start workflow`.
5. Open de workflow in de lijst.
6. Bekijk `Preview`, `Kwaliteit`, `Versies`, `Git / SCM` en `Artifacts`.

## Stoppen

In de PowerShell waarin `run-all.ps1` draait:

```text
Press Enter here to stop all services
```

Of vanuit een nieuwe PowerShell:

```powershell
.\scripts\stop-all.ps1
```

## Ander model gebruiken

Standaard gebruikt de UI provider `ollama`.

Optioneel kun je een ander Ollama-model gebruiken:

```powershell
ollama pull qwen2.5-coder:7b
$env:VISMA_CIRCLE_MODEL = 'qwen2.5-coder:7b'
.\scripts\run-all.ps1
```

Zonder LLM testen kan ook door in de UI provider `mock` in te vullen.

## Optioneel: publiceren naar GitHub

Standaard wordt gegenereerde output alleen lokaal opgeslagen in `data/`. Wil je vanuit de reviewpagina kunnen publiceren naar een GitHub repository, kopieer dan eerst het voorbeeldbestand:

```powershell
Copy-Item .\config\local-settings.ps1.example .\config\local-settings.ps1
notepad .\config\local-settings.ps1
```

Vul daarin je eigen repository in:

```powershell
$env:VISMA_CIRCLE_GIT_REMOTE_URL = 'https://github.com/<your-account>/<your-generated-output-repo>.git'
$env:VISMA_CIRCLE_GIT_BRANCH = 'main'
```

Start daarna opnieuw:

```powershell
.\scripts\run-all.ps1
```

Open een workflow en gebruik de knop `Publiceer naar GitHub` in de tab `Git / SCM`.

## Waar komt output terecht?

Bij het starten maakt de applicatie lokaal automatisch een map `data/` aan. Daarin komen de SQLite database en gegenereerde output, zoals HTML, plannen, design reviews, test reports en debug reports.

Deze lokale output wordt niet gedeeld via GitHub, omdat `data/` in `.gitignore` staat.

## Niet meedelen

De volgende lokale bestanden/mappen horen niet in GitHub:

- `data/`
- `scripts/logs/`
- `scripts/visma-circle-pids.txt`
- `config/local-settings.ps1`
- `bin/` en `obj/`
