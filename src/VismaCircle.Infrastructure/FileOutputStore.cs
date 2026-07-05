using System.Text.Json;
using VismaCircle.Contracts;

namespace VismaCircle.Infrastructure;

public sealed class FileOutputStore
{
    private readonly SqliteDatabase _database;
    private readonly string _outputDirectory;

    public FileOutputStore(SqliteDatabase database)
    {
        _database = database;
        _outputDirectory = AppPaths.OutputDirectory;
        Directory.CreateDirectory(_outputDirectory);
    }

    public ArtifactSnapshot SaveText(string workflowId, string fileName, string content, string artifactType, object? metadata = null)
    {
        var workflowDirectory = Path.Combine(_outputDirectory, workflowId);
        Directory.CreateDirectory(workflowDirectory);

        var artifactPath = Path.Combine(workflowDirectory, fileName);
        var artifactDirectory = Path.GetDirectoryName(artifactPath);
        if (!string.IsNullOrWhiteSpace(artifactDirectory))
        {
            Directory.CreateDirectory(artifactDirectory);
        }
        File.WriteAllText(artifactPath, content);
        var metadataJson = JsonSerializer.Serialize(metadata ?? new { });
        return _database.InsertArtifact(workflowId, fileName, artifactType, artifactPath, metadataJson);
    }
}
