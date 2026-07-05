using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace VismaCircle.Infrastructure;

public sealed class LocalGitStore
{
    private readonly string _scmDirectory;
    private readonly string _remoteUrl;
    private readonly string _branch;

    public LocalGitStore()
    {
        _scmDirectory = AppPaths.ScmDirectory;
        _remoteUrl = AppPaths.GitRemoteUrl.Trim();
        _branch = string.IsNullOrWhiteSpace(AppPaths.GitBranch) ? "main" : AppPaths.GitBranch.Trim();
        Directory.CreateDirectory(_scmDirectory);
    }

    public ScmExportResult ExportWorkflowVersion(
        string workflowId,
        int version,
        string pageCategory,
        IReadOnlyDictionary<string, string> files,
        object metadata)
    {
        var category = NormalizeCategory(pageCategory);
        var repositoryPath = Path.Combine(_scmDirectory, "workflows", category, SanitizeSegment(workflowId));
        var githubPath = $"categories/{category}/{SanitizeSegment(workflowId)}/latest";
        var previewPath = $"{githubPath}/preview.html";
        Directory.CreateDirectory(repositoryPath);

        foreach (var (relativePath, content) in files)
        {
            WriteRepositoryFile(repositoryPath, relativePath, content);
        }

        var exportMetadata = JsonSerializer.Serialize(new
        {
            workflowId,
            version,
            category,
            exportedAtUtc = DateTimeOffset.UtcNow,
            metadata
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteRepositoryFile(repositoryPath, "meta/scm-export.json", exportMetadata);

        var gitVersion = RunGit(repositoryPath, "--version");
        if (!gitVersion.Success)
        {
            return new ScmExportResult(repositoryPath, false, false, null, false, false, string.Empty, _branch, category, githubPath, previewPath, "Bestanden opgeslagen, maar git is niet beschikbaar.");
        }

        if (!Directory.Exists(Path.Combine(repositoryPath, ".git")))
        {
            var init = RunGit(repositoryPath, "init");
            if (!init.Success)
            {
                return new ScmExportResult(repositoryPath, true, false, null, HasRemote, false, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, $"Git init mislukt: {SanitizeOutput(init.Output)}");
            }

            RunGit(repositoryPath, "config", "user.name", "Visma Circle PoC");
            RunGit(repositoryPath, "config", "user.email", "visma-circle-poc@example.local");
        }

        var checkout = RunGit(repositoryPath, "checkout", "-B", _branch);
        if (!checkout.Success)
        {
            return new ScmExportResult(repositoryPath, true, false, null, HasRemote, false, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, $"Git branch instellen mislukt: {SanitizeOutput(checkout.Output)}");
        }

        var add = RunGit(repositoryPath, "add", ".");
        if (!add.Success)
        {
            return new ScmExportResult(repositoryPath, true, false, null, HasRemote, false, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, $"Git add mislukt: {SanitizeOutput(add.Output)}");
        }

        var committed = false;
        var status = RunGit(repositoryPath, "status", "--porcelain");
        if (!status.Success)
        {
            return new ScmExportResult(repositoryPath, true, false, null, HasRemote, false, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, $"Git status mislukt: {SanitizeOutput(status.Output)}");
        }

        if (!string.IsNullOrWhiteSpace(status.Output))
        {
            var commit = RunGit(repositoryPath, "commit", "-m", $"Generate workflow {workflowId} v{version}");
            if (!commit.Success)
            {
                return new ScmExportResult(repositoryPath, true, false, null, HasRemote, false, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, $"Git commit mislukt: {SanitizeOutput(commit.Output)}");
            }

            committed = true;
        }

        var hash = RunGit(repositoryPath, "rev-parse", "--short", "HEAD");
        var commitHash = hash.Success ? hash.Output.Trim() : null;
        return new ScmExportResult(repositoryPath, true, committed, commitHash, HasRemote, false, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, committed ? "Workflowversie lokaal opgeslagen. Publiceer handmatig naar GitHub vanuit de review." : "Geen lokale wijzigingen sinds vorige export.");
    }

    public ScmExportResult PublishWorkflowVersion(
        string workflowId,
        int version,
        string pageCategory,
        object metadata)
    {
        var category = NormalizeCategory(pageCategory);
        var localRepositoryPath = Path.Combine(_scmDirectory, "workflows", category, SanitizeSegment(workflowId));
        if (!Directory.Exists(localRepositoryPath))
        {
            return new ScmExportResult(localRepositoryPath, true, false, null, HasRemote, false, SanitizedRemoteUrl, _branch, category, string.Empty, string.Empty, "Lokale SCM export niet gevonden. Genereer de workflow eerst opnieuw.");
        }

        if (!HasRemote)
        {
            return new ScmExportResult(localRepositoryPath, true, false, null, false, false, string.Empty, _branch, category, string.Empty, string.Empty, "Geen GitHub remote ingesteld.");
        }

        var files = ReadRepositoryFiles(localRepositoryPath);
        return ExportToSharedRemoteRepository(workflowId, version, category, files, metadata, false, null);
    }

    private bool HasRemote => !string.IsNullOrWhiteSpace(_remoteUrl);

    private string SanitizedRemoteUrl => SanitizeRemoteUrl(_remoteUrl);

    private ScmExportResult ExportToSharedRemoteRepository(
        string workflowId,
        int version,
        string category,
        IReadOnlyDictionary<string, string> files,
        object metadata,
        bool localCommitted,
        string? localCommitHash)
    {
        var repositoryPath = Path.Combine(_scmDirectory, "github");
        var setup = EnsureSharedRemoteRepository(repositoryPath);
        if (!setup.Success)
        {
            return new ScmExportResult(repositoryPath, true, localCommitted, localCommitHash, true, false, SanitizedRemoteUrl, _branch, category, string.Empty, string.Empty, $"GitHub repository voorbereiden mislukt: {SanitizeOutput(setup.Output)}");
        }

        var workflowSegment = SanitizeSegment(workflowId);
        var workflowRoot = $"categories/{category}/{workflowSegment}";
        var versionRoot = $"{workflowRoot}/v{version}";
        foreach (var (relativePath, content) in files)
        {
            WriteRepositoryFile(repositoryPath, $"{versionRoot}/{relativePath}", content);
            WriteRepositoryFile(repositoryPath, $"{workflowRoot}/latest/{relativePath}", content);
        }

        if (files.TryGetValue("src/index.html", out var html))
        {
            WriteRepositoryFile(repositoryPath, $"{versionRoot}/preview.html", html);
            WriteRepositoryFile(repositoryPath, $"{workflowRoot}/latest/preview.html", html);
        }

        var exportMetadata = JsonSerializer.Serialize(new
        {
            workflowId,
            version,
            category,
            exportedAtUtc = DateTimeOffset.UtcNow,
            metadata
        }, new JsonSerializerOptions { WriteIndented = true });
        WriteRepositoryFile(repositoryPath, $"{versionRoot}/meta/scm-export.json", exportMetadata);
        WriteRepositoryFile(repositoryPath, $"{workflowRoot}/latest/meta/scm-export.json", exportMetadata);
        WriteRepositoryFile(repositoryPath, "README.md", BuildSharedRepositoryReadme());

        var add = RunGit(repositoryPath, "add", ".");
        if (!add.Success)
        {
            return new ScmExportResult(repositoryPath, true, localCommitted, localCommitHash, true, false, SanitizedRemoteUrl, _branch, category, workflowRoot, $"{workflowRoot}/preview.html", $"Git add voor GitHub export mislukt: {SanitizeOutput(add.Output)}");
        }

        var remoteCommitted = false;
        var status = RunGit(repositoryPath, "status", "--porcelain");
        if (!status.Success)
        {
            return new ScmExportResult(repositoryPath, true, localCommitted, localCommitHash, true, false, SanitizedRemoteUrl, _branch, category, workflowRoot, $"{workflowRoot}/preview.html", $"Git status voor GitHub export mislukt: {SanitizeOutput(status.Output)}");
        }

        if (!string.IsNullOrWhiteSpace(status.Output))
        {
            var commit = RunGit(repositoryPath, "commit", "-m", $"Export workflow {workflowId} v{version}");
            if (!commit.Success)
            {
                return new ScmExportResult(repositoryPath, true, localCommitted, localCommitHash, true, false, SanitizedRemoteUrl, _branch, category, workflowRoot, $"{workflowRoot}/preview.html", $"Git commit voor GitHub export mislukt: {SanitizeOutput(commit.Output)}");
            }

            remoteCommitted = true;
        }

        var push = RunGit(repositoryPath, "push", "-u", "origin", _branch);
        if (!push.Success)
        {
            return new ScmExportResult(repositoryPath, true, localCommitted || remoteCommitted, localCommitHash, true, false, SanitizedRemoteUrl, _branch, category, workflowRoot, $"{workflowRoot}/preview.html", $"GitHub push mislukt: {SanitizeOutput(push.Output)}");
        }

        var hash = RunGit(repositoryPath, "rev-parse", "--short", "HEAD");
        var commitHash = hash.Success ? hash.Output.Trim() : localCommitHash;
        var githubPath = $"{workflowRoot}/latest";
        var previewPath = $"{githubPath}/preview.html";
        return new ScmExportResult(repositoryPath, true, localCommitted || remoteCommitted, commitHash, true, true, SanitizedRemoteUrl, _branch, category, githubPath, previewPath, remoteCommitted ? $"Workflowversie toegevoegd aan GitHub categorie '{category}'." : "Geen nieuwe GitHub wijzigingen, remote is gecontroleerd.");
    }

    private GitCommandResult EnsureSharedRemoteRepository(string repositoryPath)
    {
        if (!Directory.Exists(Path.Combine(repositoryPath, ".git")))
        {
            if (Directory.Exists(repositoryPath) && Directory.EnumerateFileSystemEntries(repositoryPath).Any())
            {
                return new GitCommandResult(false, $"Map bestaat al maar is geen git repository: {repositoryPath}");
            }

            Directory.CreateDirectory(_scmDirectory);
            var clone = RunGit(_scmDirectory, "clone", "--branch", _branch, _remoteUrl, "github");
            if (!clone.Success)
            {
                Directory.CreateDirectory(repositoryPath);
                var init = RunGit(repositoryPath, "init");
                if (!init.Success)
                {
                    return init;
                }

                RunGit(repositoryPath, "config", "user.name", "Visma Circle PoC");
                RunGit(repositoryPath, "config", "user.email", "visma-circle-poc@example.local");

                var checkout = RunGit(repositoryPath, "checkout", "-B", _branch);
                if (!checkout.Success)
                {
                    return checkout;
                }

                return EnsureRemote(repositoryPath);
            }
        }

        RunGit(repositoryPath, "config", "user.name", "Visma Circle PoC");
        RunGit(repositoryPath, "config", "user.email", "visma-circle-poc@example.local");

        var remote = EnsureRemote(repositoryPath);
        if (!remote.Success)
        {
            return remote;
        }

        var checkoutExisting = RunGit(repositoryPath, "checkout", _branch);
        if (!checkoutExisting.Success)
        {
            var checkoutNew = RunGit(repositoryPath, "checkout", "-B", _branch);
            if (!checkoutNew.Success)
            {
                return checkoutNew;
            }
        }

        var pull = RunGit(repositoryPath, "pull", "--rebase", "origin", _branch);
        return pull.Success || pull.Output.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase)
            ? new GitCommandResult(true, pull.Output)
            : pull;
    }

    private static string BuildSharedRepositoryReadme()
    {
        return """
        # Visma Circle gegenereerde output

        Deze repository wordt automatisch gevuld door de Visma Circle AI Ontwikkelplatform PoC.

        Structuur:

        - `categories/dashboards/<workflow-id>/latest/`: laatste versie van een dashboard
        - `categories/formulieren/<workflow-id>/latest/`: laatste versie van een formulier
        - `categories/login/<workflow-id>/latest/`: laatste versie van een loginpagina
        - `categories/overzichten/<workflow-id>/latest/`: laatste versie van een overzicht
        - `categories/detailpaginas/<workflow-id>/latest/`: laatste versie van een detailpagina
        - `categories/<categorie>/<workflow-id>/v<nummer>/`: specifieke workflowversie
        - `src/index.html`: staat per workflowversie onder bovenstaande mappen
        - `meta/`: PageSpec, blueprint en workflowmetadata
        - `tests/`: gegenereerde smoke/visual tests

        Pas bestanden in deze repository liever niet handmatig aan als dezelfde workflow opnieuw gegenereerd wordt.
        """;
    }

    private static IReadOnlyDictionary<string, string> ReadRepositoryFiles(string repositoryPath)
    {
        var root = Path.GetFullPath(repositoryPath);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(repositoryPath, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relativePath.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result[relativePath] = File.ReadAllText(file, Encoding.UTF8);
        }

        return result;
    }

    private GitCommandResult EnsureRemote(string repositoryPath)
    {
        var existingRemote = RunGit(repositoryPath, "remote", "get-url", "origin");
        if (!existingRemote.Success)
        {
            return RunGit(repositoryPath, "remote", "add", "origin", _remoteUrl);
        }

        if (!existingRemote.Output.Trim().Equals(_remoteUrl, StringComparison.OrdinalIgnoreCase))
        {
            return RunGit(repositoryPath, "remote", "set-url", "origin", _remoteUrl);
        }

        return new GitCommandResult(true, "origin already configured");
    }

    private static string NormalizeCategory(string value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Contains("dashboard"))
        {
            return "dashboards";
        }

        if (normalized.Contains("login"))
        {
            return "login";
        }

        if (normalized.Contains("form") || normalized.Contains("formulier") || normalized.Contains("aanvraag"))
        {
            return "formulieren";
        }

        if (normalized.Contains("overview") || normalized.Contains("overzicht") || normalized.Contains("list") || normalized.Contains("lijst"))
        {
            return "overzichten";
        }

        if (normalized.Contains("detail"))
        {
            return "detailpaginas";
        }

        return "algemeen";
    }

    private static void WriteRepositoryFile(string repositoryPath, string relativePath, string content)
    {
        var safePath = NormalizeRelativePath(relativePath);
        var fullPath = Path.GetFullPath(Path.Combine(repositoryPath, safePath));
        var rootPath = Path.GetFullPath(repositoryPath);
        if (!fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Invalid SCM export path: {relativePath}");
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, content, Encoding.UTF8);
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        var parts = relativePath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != "." && part != "..")
            .Select(SanitizeSegment)
            .ToArray();
        return Path.Combine(parts);
    }

    private static string SanitizeSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '_');
        }

        var sanitized = builder.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? "item" : sanitized;
    }

    private static string SanitizeRemoteUrl(string remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return string.Empty;
        }

        var atIndex = remoteUrl.IndexOf('@', StringComparison.Ordinal);
        var schemeIndex = remoteUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0 && atIndex > schemeIndex)
        {
            return remoteUrl[..(schemeIndex + 3)] + "***@" + remoteUrl[(atIndex + 1)..];
        }

        return remoteUrl;
    }

    private string SanitizeOutput(string output)
    {
        return string.IsNullOrWhiteSpace(_remoteUrl)
            ? output
            : output.Replace(_remoteUrl, SanitizedRemoteUrl, StringComparison.OrdinalIgnoreCase);
    }

    private static GitCommandResult RunGit(string workingDirectory, params string[] arguments)
    {
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = "git";
            process.StartInfo.WorkingDirectory = workingDirectory;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.UseShellExecute = false;
            foreach (var argument in arguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            process.Start();
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit(10000);
            return new GitCommandResult(process.ExitCode == 0, string.Join(Environment.NewLine, new[] { output, error }.Where(item => !string.IsNullOrWhiteSpace(item))).Trim());
        }
        catch (Exception ex)
        {
            return new GitCommandResult(false, ex.Message);
        }
    }

    private sealed record GitCommandResult(bool Success, string Output);
}

public sealed record ScmExportResult(
    string RepositoryPath,
    bool GitAvailable,
    bool Committed,
    string? CommitHash,
    bool RemoteConfigured,
    bool Pushed,
    string RemoteUrl,
    string Branch,
    string Category,
    string GitHubPath,
    string PreviewPath,
    string Message);
