using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VismaCircle.Contracts;

namespace VismaCircle.Infrastructure;

public sealed class SqliteDatabase
{
    private readonly string _connectionString;

    public SqliteDatabase(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        EnsureSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void EnsureSchema()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS workflows (
                workflow_id TEXT PRIMARY KEY,
                correlation_id TEXT NOT NULL,
                tenant_id TEXT NOT NULL,
                municipality_id TEXT NOT NULL,
                model_definition_id TEXT NOT NULL,
                model_name TEXT NOT NULL,
                provider TEXT NOT NULL,
                status TEXT NOT NULL,
                current_step TEXT NOT NULL,
                last_error TEXT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS model_definitions (
                model_definition_id TEXT PRIMARY KEY,
                workflow_id TEXT NOT NULL,
                model_name TEXT NOT NULL,
                model_json TEXT NOT NULL,
                config_json TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS events (
                event_id TEXT PRIMARY KEY,
                event_type TEXT NOT NULL,
                correlation_id TEXT NOT NULL,
                causation_id TEXT NULL,
                tenant_id TEXT NOT NULL,
                municipality_id TEXT NOT NULL,
                model_definition_id TEXT NOT NULL,
                workflow_id TEXT NOT NULL,
                source_service TEXT NOT NULL,
                target_service TEXT NOT NULL,
                created_at TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS event_deliveries (
                service_name TEXT NOT NULL,
                event_id TEXT NOT NULL,
                delivered_at TEXT NOT NULL,
                status TEXT NOT NULL,
                error_message TEXT NULL,
                PRIMARY KEY (service_name, event_id)
            );

            CREATE TABLE IF NOT EXISTS artifacts (
                artifact_id TEXT PRIMARY KEY,
                workflow_id TEXT NOT NULL,
                file_name TEXT NOT NULL,
                artifact_type TEXT NOT NULL,
                artifact_path TEXT NOT NULL,
                created_at TEXT NOT NULL,
                metadata_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_log (
                audit_id INTEGER PRIMARY KEY AUTOINCREMENT,
                occurred_at TEXT NOT NULL,
                service_name TEXT NOT NULL,
                action TEXT NOT NULL,
                workflow_id TEXT NULL,
                event_id TEXT NULL,
                details_json TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    public string NowIso() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    public void InsertWorkflow(WorkflowSnapshot workflow)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO workflows (
                workflow_id, correlation_id, tenant_id, municipality_id, model_definition_id,
                model_name, provider, status, current_step, last_error, created_at, updated_at
            ) VALUES ($workflow_id, $correlation_id, $tenant_id, $municipality_id, $model_definition_id,
                     $model_name, $provider, $status, $current_step, $last_error, $created_at, $updated_at)
            """;
        AddWorkflowParameters(command, workflow);
        command.ExecuteNonQuery();
    }

    public void UpdateWorkflow(string workflowId, Action<SqliteCommand> configure)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        configure(command);
        command.Parameters.AddWithValue("$workflow_id", workflowId);
        command.ExecuteNonQuery();
    }

    public WorkflowSnapshot? GetWorkflow(string workflowId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM workflows WHERE workflow_id = $workflow_id LIMIT 1";
        command.Parameters.AddWithValue("$workflow_id", workflowId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadWorkflow(reader) : null;
    }

    public IReadOnlyList<WorkflowSnapshot> ListWorkflows(int limit = 25)
    {
        var items = new List<WorkflowSnapshot>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM workflows ORDER BY updated_at DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            items.Add(ReadWorkflow(reader));
        }
        return items;
    }

    public void InsertModelDefinition(ModelDefinitionSnapshot modelDefinition)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO model_definitions (
                model_definition_id, workflow_id, model_name, model_json, config_json, created_at
            ) VALUES ($model_definition_id, $workflow_id, $model_name, $model_json, $config_json, $created_at)
            """;
        command.Parameters.AddWithValue("$model_definition_id", modelDefinition.ModelDefinitionId);
        command.Parameters.AddWithValue("$workflow_id", modelDefinition.WorkflowId);
        command.Parameters.AddWithValue("$model_name", modelDefinition.ModelName);
        command.Parameters.AddWithValue("$model_json", modelDefinition.ModelJson);
        command.Parameters.AddWithValue("$config_json", modelDefinition.ConfigJson);
        command.Parameters.AddWithValue("$created_at", modelDefinition.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public ModelDefinitionSnapshot? GetModelDefinition(string modelDefinitionId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM model_definitions WHERE model_definition_id = $model_definition_id LIMIT 1";
        command.Parameters.AddWithValue("$model_definition_id", modelDefinitionId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new ModelDefinitionSnapshot(
                reader.GetString(reader.GetOrdinal("model_definition_id")),
                reader.GetString(reader.GetOrdinal("workflow_id")),
                reader.GetString(reader.GetOrdinal("model_name")),
                reader.GetString(reader.GetOrdinal("model_json")),
                reader.GetString(reader.GetOrdinal("config_json")),
                DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at")), CultureInfo.InvariantCulture))
            : null;
    }

    public void InsertEvent(EventEnvelope eventEnvelope)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO events (
                event_id, event_type, correlation_id, causation_id, tenant_id, municipality_id,
                model_definition_id, workflow_id, source_service, target_service, created_at, payload_json
            ) VALUES ($event_id, $event_type, $correlation_id, $causation_id, $tenant_id, $municipality_id,
                     $model_definition_id, $workflow_id, $source_service, $target_service, $created_at, $payload_json)
            """;
        command.Parameters.AddWithValue("$event_id", eventEnvelope.EventId);
        command.Parameters.AddWithValue("$event_type", eventEnvelope.EventType);
        command.Parameters.AddWithValue("$correlation_id", eventEnvelope.CorrelationId);
        command.Parameters.AddWithValue("$causation_id", (object?)eventEnvelope.CausationId ?? DBNull.Value);
        command.Parameters.AddWithValue("$tenant_id", eventEnvelope.TenantId);
        command.Parameters.AddWithValue("$municipality_id", eventEnvelope.MunicipalityId);
        command.Parameters.AddWithValue("$model_definition_id", eventEnvelope.ModelDefinitionId);
        command.Parameters.AddWithValue("$workflow_id", eventEnvelope.WorkflowId);
        command.Parameters.AddWithValue("$source_service", eventEnvelope.SourceService);
        command.Parameters.AddWithValue("$target_service", eventEnvelope.TargetService);
        command.Parameters.AddWithValue("$created_at", eventEnvelope.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$payload_json", eventEnvelope.Payload.GetRawText());
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<EventEnvelope> FetchPendingEvents(string serviceName, IReadOnlyCollection<string> eventTypes, int limit = 10)
    {
        if (eventTypes.Count == 0)
        {
            return Array.Empty<EventEnvelope>();
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var typeParameters = eventTypes.Select((_, index) => $"$event_type_{index}").ToArray();
        command.CommandText = $"""
            SELECT e.*
            FROM events e
            LEFT JOIN event_deliveries d ON d.event_id = e.event_id AND d.service_name = $service_name
            WHERE d.event_id IS NULL
              AND e.target_service = $service_name
              AND e.event_type IN ({string.Join(", ", typeParameters)})
            ORDER BY e.created_at ASC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$service_name", serviceName);
        command.Parameters.AddWithValue("$limit", limit);
        foreach (var (eventType, index) in eventTypes.Select((item, index) => (item, index)))
        {
            command.Parameters.AddWithValue($"$event_type_{index}", eventType);
        }

        var items = new List<EventEnvelope>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            items.Add(ReadEvent(reader));
        }
        return items;
    }

    public void MarkDelivered(string serviceName, string eventId, string status = "processed", string? errorMessage = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO event_deliveries (service_name, event_id, delivered_at, status, error_message)
            VALUES ($service_name, $event_id, $delivered_at, $status, $error_message)
            """;
        command.Parameters.AddWithValue("$service_name", serviceName);
        command.Parameters.AddWithValue("$event_id", eventId);
        command.Parameters.AddWithValue("$delivered_at", NowIso());
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$error_message", (object?)errorMessage ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public ArtifactSnapshot InsertArtifact(string workflowId, string fileName, string artifactType, string artifactPath, string metadataJson)
    {
        var artifact = new ArtifactSnapshot(
            Guid.NewGuid().ToString("N"),
            workflowId,
            fileName,
            artifactType,
            artifactPath,
            DateTimeOffset.UtcNow,
            metadataJson);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO artifacts (
                artifact_id, workflow_id, file_name, artifact_type, artifact_path, created_at, metadata_json
            ) VALUES ($artifact_id, $workflow_id, $file_name, $artifact_type, $artifact_path, $created_at, $metadata_json)
            """;
        command.Parameters.AddWithValue("$artifact_id", artifact.ArtifactId);
        command.Parameters.AddWithValue("$workflow_id", artifact.WorkflowId);
        command.Parameters.AddWithValue("$file_name", artifact.FileName);
        command.Parameters.AddWithValue("$artifact_type", artifact.ArtifactType);
        command.Parameters.AddWithValue("$artifact_path", artifact.ArtifactPath);
        command.Parameters.AddWithValue("$created_at", artifact.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$metadata_json", artifact.MetadataJson);
        command.ExecuteNonQuery();
        return artifact;
    }

    public IReadOnlyList<ArtifactSnapshot> ListArtifacts(string workflowId)
    {
        var items = new List<ArtifactSnapshot>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM artifacts WHERE workflow_id = $workflow_id ORDER BY created_at ASC";
        command.Parameters.AddWithValue("$workflow_id", workflowId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            items.Add(ReadArtifact(reader));
        }
        return items;
    }

    public ArtifactSnapshot? GetArtifact(string artifactId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM artifacts WHERE artifact_id = $artifact_id LIMIT 1";
        command.Parameters.AddWithValue("$artifact_id", artifactId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadArtifact(reader) : null;
    }

    public void InsertAudit(string serviceName, string action, string? workflowId, string? eventId, object details)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_log (occurred_at, service_name, action, workflow_id, event_id, details_json)
            VALUES ($occurred_at, $service_name, $action, $workflow_id, $event_id, $details_json)
            """;
        command.Parameters.AddWithValue("$occurred_at", NowIso());
        command.Parameters.AddWithValue("$service_name", serviceName);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$workflow_id", (object?)workflowId ?? DBNull.Value);
        command.Parameters.AddWithValue("$event_id", (object?)eventId ?? DBNull.Value);
        command.Parameters.AddWithValue("$details_json", JsonSerializer.Serialize(details));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AuditLogSnapshot> ListAuditLog(string workflowId, int limit = 120)
    {
        var items = new List<AuditLogSnapshot>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT *
            FROM audit_log
            WHERE workflow_id = $workflow_id
            ORDER BY occurred_at ASC, audit_id ASC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$workflow_id", workflowId);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new AuditLogSnapshot(
                reader.GetInt64(reader.GetOrdinal("audit_id")),
                DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("occurred_at")), CultureInfo.InvariantCulture),
                reader.GetString(reader.GetOrdinal("service_name")),
                reader.GetString(reader.GetOrdinal("action")),
                reader.IsDBNull(reader.GetOrdinal("workflow_id")) ? null : reader.GetString(reader.GetOrdinal("workflow_id")),
                reader.IsDBNull(reader.GetOrdinal("event_id")) ? null : reader.GetString(reader.GetOrdinal("event_id")),
                reader.GetString(reader.GetOrdinal("details_json"))));
        }

        return items;
    }

    public void DeleteWorkflowData(string workflowId)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "event_deliveries", "events", "artifacts", "audit_log", "model_definitions", "workflows" })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = table == "event_deliveries"
                ? """
                  DELETE FROM event_deliveries
                  WHERE event_id IN (SELECT event_id FROM events WHERE workflow_id = $workflow_id)
                  """
                : $"DELETE FROM {table} WHERE workflow_id = $workflow_id";
            command.Parameters.AddWithValue("$workflow_id", workflowId);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void DeleteAllWorkflowData()
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "event_deliveries", "events", "artifacts", "audit_log", "model_definitions", "workflows" })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table}";
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void AddWorkflowParameters(SqliteCommand command, WorkflowSnapshot workflow)
    {
        command.Parameters.AddWithValue("$workflow_id", workflow.WorkflowId);
        command.Parameters.AddWithValue("$correlation_id", workflow.CorrelationId);
        command.Parameters.AddWithValue("$tenant_id", workflow.TenantId);
        command.Parameters.AddWithValue("$municipality_id", workflow.MunicipalityId);
        command.Parameters.AddWithValue("$model_definition_id", workflow.ModelDefinitionId);
        command.Parameters.AddWithValue("$model_name", workflow.ModelName);
        command.Parameters.AddWithValue("$provider", workflow.Provider);
        command.Parameters.AddWithValue("$status", workflow.Status);
        command.Parameters.AddWithValue("$current_step", workflow.CurrentStep);
        command.Parameters.AddWithValue("$last_error", (object?)workflow.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("$created_at", workflow.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated_at", workflow.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
    }

    private static WorkflowSnapshot ReadWorkflow(SqliteDataReader reader)
    {
        return new WorkflowSnapshot(
            reader.GetString(reader.GetOrdinal("workflow_id")),
            reader.GetString(reader.GetOrdinal("correlation_id")),
            reader.GetString(reader.GetOrdinal("tenant_id")),
            reader.GetString(reader.GetOrdinal("municipality_id")),
            reader.GetString(reader.GetOrdinal("model_definition_id")),
            reader.GetString(reader.GetOrdinal("model_name")),
            reader.GetString(reader.GetOrdinal("provider")),
            reader.GetString(reader.GetOrdinal("status")),
            reader.GetString(reader.GetOrdinal("current_step")),
            reader.IsDBNull(reader.GetOrdinal("last_error")) ? null : reader.GetString(reader.GetOrdinal("last_error")),
            DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at")), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("updated_at")), CultureInfo.InvariantCulture));
    }

    private static EventEnvelope ReadEvent(SqliteDataReader reader)
    {
        var payloadJson = reader.GetString(reader.GetOrdinal("payload_json"));
        using var payloadDocument = JsonDocument.Parse(payloadJson);
        return new EventEnvelope(
            reader.GetString(reader.GetOrdinal("event_id")),
            reader.GetString(reader.GetOrdinal("event_type")),
            reader.GetString(reader.GetOrdinal("correlation_id")),
            reader.IsDBNull(reader.GetOrdinal("causation_id")) ? null : reader.GetString(reader.GetOrdinal("causation_id")),
            reader.GetString(reader.GetOrdinal("tenant_id")),
            reader.GetString(reader.GetOrdinal("municipality_id")),
            reader.GetString(reader.GetOrdinal("model_definition_id")),
            reader.GetString(reader.GetOrdinal("workflow_id")),
            reader.GetString(reader.GetOrdinal("source_service")),
            reader.GetString(reader.GetOrdinal("target_service")),
            DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at")), CultureInfo.InvariantCulture),
            payloadDocument.RootElement.Clone());
    }

    private static ArtifactSnapshot ReadArtifact(SqliteDataReader reader)
    {
        return new ArtifactSnapshot(
            reader.GetString(reader.GetOrdinal("artifact_id")),
            reader.GetString(reader.GetOrdinal("workflow_id")),
            reader.GetString(reader.GetOrdinal("file_name")),
            reader.GetString(reader.GetOrdinal("artifact_type")),
            reader.GetString(reader.GetOrdinal("artifact_path")),
            DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("created_at")), CultureInfo.InvariantCulture),
            reader.GetString(reader.GetOrdinal("metadata_json")));
    }
}
