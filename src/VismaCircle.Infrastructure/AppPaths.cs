namespace VismaCircle.Infrastructure;

public static class AppPaths
{
    public static string DataDirectory => Environment.GetEnvironmentVariable("VISMA_CIRCLE_DATA_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "data");

    public static string DatabasePath => Environment.GetEnvironmentVariable("VISMA_CIRCLE_DATABASE_PATH")
        ?? Path.Combine(DataDirectory, "visma_circle.db");

    public static string OutputDirectory => Environment.GetEnvironmentVariable("VISMA_CIRCLE_OUTPUT_DIR")
        ?? Path.Combine(DataDirectory, "output");

    public static string ScmDirectory => Environment.GetEnvironmentVariable("VISMA_CIRCLE_SCM_DIR")
        ?? Path.Combine(DataDirectory, "scm");

    public static string GitRemoteUrl => Environment.GetEnvironmentVariable("VISMA_CIRCLE_GIT_REMOTE_URL") ?? string.Empty;

    public static string GitBranch => Environment.GetEnvironmentVariable("VISMA_CIRCLE_GIT_BRANCH") ?? "main";

    public static string ProviderName => (Environment.GetEnvironmentVariable("VISMA_CIRCLE_PROVIDER") ?? "mock").Trim().ToLowerInvariant();

    public static string DefaultModel => Environment.GetEnvironmentVariable("VISMA_CIRCLE_MODEL") ?? "mock";

    public static string OllamaBaseUrl => Environment.GetEnvironmentVariable("OLLAMA_BASE_URL") ?? "http://127.0.0.1:11434";

    public static string DesignServiceBaseUrl => Environment.GetEnvironmentVariable("VISMA_CIRCLE_DESIGN_URL") ?? "http://127.0.0.1:8081";

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(OutputDirectory);
        Directory.CreateDirectory(ScmDirectory);
    }
}
