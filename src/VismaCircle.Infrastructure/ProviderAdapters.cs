using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VismaCircle.Contracts;

namespace VismaCircle.Infrastructure;

public interface IProviderAdapter
{
    string ProviderName { get; }

    Task<ProviderResponse> GenerateAsync(ProviderRequest request, CancellationToken cancellationToken);
}

public sealed class MockProviderAdapter : IProviderAdapter
{
    public string ProviderName => "mock";

    public Task<ProviderResponse> GenerateAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        var systemPrompt = request.SystemPrompt.ToLowerInvariant();
        var modelName = "generated-solution";
        if (request.Metadata is { } metadata)
        {
            if (metadata.TryGetValue("model_name", out var snakeCaseValue))
            {
                modelName = snakeCaseValue;
            }
            else if (metadata.TryGetValue("modelName", out var camelCaseValue))
            {
                modelName = camelCaseValue;
            }
        }

        string content;
        if (systemPrompt.Contains("plan"))
        {
            content = string.Join(Environment.NewLine, new[]
            {
                $"# Implementation plan for {modelName}",
                string.Empty,
                "1. Validate the municipal model definition.",
                "2. Generate code and tests from the normalized model.",
                "3. Run lightweight validation.",
                "4. Store artifacts and audit metadata."
            });
        }
        else if (systemPrompt.Contains("test"))
        {
            content = string.Join(Environment.NewLine, new[]
            {
                "from app_generated import main",
                string.Empty,
                string.Empty,
                "def test_main_returns_text():",
                $"    assert \"{modelName}\" in main()"
            });
        }
        else
        {
            content = string.Join(Environment.NewLine, new[]
            {
                $"\"\"\"Generated for {modelName}.\"\"\"",
                string.Empty,
                "def main() -> str:",
                $"    return \"{modelName} is ready\"",
                string.Empty,
                string.Empty,
                "if __name__ == '__main__':",
                "    print(main())"
            });
        }

        return Task.FromResult(new ProviderResponse(content, FinishReason: "stop", Metadata: new Dictionary<string, string>
        {
            ["provider"] = ProviderName
        }));
    }
}

public sealed class OllamaProviderAdapter : IProviderAdapter
{
    private readonly string _endpoint;
    private readonly string _model;
    private readonly HttpClient _httpClient = new();

    public OllamaProviderAdapter(string endpoint, string model)
    {
        _endpoint = endpoint.TrimEnd('/');
        _model = string.IsNullOrWhiteSpace(model) || model.Equals("mock", StringComparison.OrdinalIgnoreCase)
            ? "llama3.2"
            : model;
    }

    public string ProviderName => "ollama";

    public async Task<ProviderResponse> GenerateAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        var payload = new
        {
            model = string.IsNullOrWhiteSpace(request.Model) ? _model : request.Model,
            stream = false,
            messages = new[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user", content = request.Prompt }
            },
            options = new
            {
                temperature = request.Temperature
            }
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint}/api/chat")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(raw);
        var content = document.RootElement
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
        var finishReason = document.RootElement.TryGetProperty("done_reason", out var doneReasonElement)
            ? doneReasonElement.GetString() ?? "stop"
            : "stop";

        return new ProviderResponse(content, raw, finishReason, new Dictionary<string, string>
        {
            ["provider"] = ProviderName,
            ["model"] = string.IsNullOrWhiteSpace(request.Model) ? _model : request.Model
        });
    }
}

public sealed class OpenAiCompatibleProviderAdapter : IProviderAdapter
{
    private readonly string _providerName;
    private readonly string _endpoint;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly HttpClient _httpClient = new();

    public OpenAiCompatibleProviderAdapter(string providerName, string endpoint, string apiKey, string model)
    {
        _providerName = providerName;
        _endpoint = endpoint.TrimEnd('/');
        _apiKey = apiKey;
        _model = model;
    }

    public string ProviderName => _providerName;

    public async Task<ProviderResponse> GenerateAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        var payload = new
        {
            model = string.IsNullOrWhiteSpace(request.Model) ? _model : request.Model,
            messages = new[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user", content = request.Prompt }
            },
            temperature = request.Temperature
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint}/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(raw);
        var content = document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
        var finishReason = document.RootElement.GetProperty("choices")[0].TryGetProperty("finish_reason", out var finishReasonElement)
            ? finishReasonElement.GetString() ?? "stop"
            : "stop";

        return new ProviderResponse(content, raw, finishReason, new Dictionary<string, string>
        {
            ["provider"] = ProviderName
        });
    }
}

public sealed class ProviderAdapterFactory
{
    private readonly Dictionary<string, IProviderAdapter> _adapters;
    private readonly string _defaultProvider;

    public ProviderAdapterFactory()
    {
        _defaultProvider = AppPaths.ProviderName;
        _adapters = new Dictionary<string, IProviderAdapter>(StringComparer.OrdinalIgnoreCase)
        {
            ["mock"] = new MockProviderAdapter(),
            ["ollama"] = new OllamaProviderAdapter(AppPaths.OllamaBaseUrl, AppPaths.DefaultModel)
        };

        var openAiEndpoint = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        var openAiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(openAiEndpoint) && !string.IsNullOrWhiteSpace(openAiKey))
        {
            _adapters["openai"] = new OpenAiCompatibleProviderAdapter("openai", openAiEndpoint, openAiKey, AppPaths.DefaultModel);
        }

        var azureEndpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
        var azureKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(azureEndpoint) && !string.IsNullOrWhiteSpace(azureKey))
        {
            _adapters["azure-openai"] = new OpenAiCompatibleProviderAdapter("azure-openai", azureEndpoint, azureKey, AppPaths.DefaultModel);
        }
    }

    public IProviderAdapter Get(string? provider = null)
    {
        var key = string.IsNullOrWhiteSpace(provider) ? _defaultProvider : provider.Trim();
        var providerParts = key.Split(':', 2, StringSplitOptions.TrimEntries);
        if (providerParts.Length == 2 && !string.IsNullOrWhiteSpace(providerParts[1]))
        {
            if (providerParts[0].Equals("ollama", StringComparison.OrdinalIgnoreCase))
            {
                return new OllamaProviderAdapter(AppPaths.OllamaBaseUrl, providerParts[1]);
            }

            if (providerParts[0].Equals("openai", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_BASE_URL"))
                && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
            {
                return new OpenAiCompatibleProviderAdapter(
                    "openai",
                    Environment.GetEnvironmentVariable("OPENAI_BASE_URL")!,
                    Environment.GetEnvironmentVariable("OPENAI_API_KEY")!,
                    providerParts[1]);
            }

            key = providerParts[0];
        }

        return _adapters.TryGetValue(key, out var adapter)
            ? adapter
            : _adapters["mock"];
    }
}
