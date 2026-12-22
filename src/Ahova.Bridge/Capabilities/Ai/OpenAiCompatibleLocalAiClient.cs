using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.Net;

namespace Ahova.Bridge.Capabilities.Ai;

internal sealed class OpenAiCompatibleLocalAiClient(
    HttpClient httpClient,
    BridgeRuntimeConfiguration configuration) : ILocalAiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    // 4096 output tokens are far below this; anything larger is not a completion.
    internal const int MaximumResponseBytes = 2 * 1024 * 1024;

    public async Task<LocalAiJobResult> CompleteAsync(LocalAiJobRequest request,
        CancellationToken cancellationToken)
    {
        var settings = configuration.Snapshot();
        if (!settings.AiEnabled) throw new LocalAiException("ai-disabled");
        if (settings.AiAllowedModels.Count == 0)
            throw new LocalAiException("model-not-allowed");
        // The family chooses the model in the wizard and Ahova does not know its name. A
        // requested model is only a hint: anything outside the family's own list is
        // answered with the family's first choice, never with a model it did not allow.
        if (!settings.AiAllowedModels.Contains(request.Model, StringComparer.Ordinal))
            request = request with { Model = settings.AiAllowedModels[0] };
        if (request.MaximumOutputTokens is < 64 or > 4096)
            throw new LocalAiException("output-limit-invalid");
        if (request.TimeoutSeconds is < 5 or > 120)
            throw new LocalAiException("timeout-invalid");
        if (string.IsNullOrWhiteSpace(request.SystemInstruction)
            || string.IsNullOrWhiteSpace(request.Input))
            throw new LocalAiException("input-invalid");
        if (request.SystemInstruction.Length > 32_000 || request.Input.Length > 200_000
            || request.ResponseSchema.GetRawText().Length > 64_000)
            throw new LocalAiException("input-limit-exceeded");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        var content = IsOllama(settings.AiProvider)
            ? await CompleteWithOllamaAsync(settings, request, timeout.Token)
            : await CompleteWithOpenAiCompatibleAsync(settings, request, timeout.Token);
        if (string.IsNullOrWhiteSpace(content)) throw new LocalAiException("empty-result");
        try
        {
            using var result = JsonDocument.Parse(content);
            return new LocalAiJobResult(result.RootElement.GetRawText(), settings.AiProvider,
                request.Model);
        }
        catch (JsonException exception)
        {
            throw new LocalAiException("invalid-json-result", exception);
        }
    }

    private async Task<string?> CompleteWithOpenAiCompatibleAsync(
        BridgeEditableSettings settings, LocalAiJobRequest request,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            model = request.Model,
            messages = new object[]
            {
                new { role = "system", content = request.SystemInstruction },
                new { role = "user", content = request.Input },
            },
            temperature = 0,
            max_tokens = request.MaximumOutputTokens,
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "ahova_bridge_result",
                    strict = true,
                    schema = request.ResponseSchema,
                },
            },
        };
        using var document = await SendAsync(
            Endpoint(settings.AiBaseUrl, "chat/completions"), body, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new LocalAiException("local-ai-response-invalid");
        RejectTruncated(choices[0], "finish_reason");
        return MessageContent(choices[0]);
    }

    private async Task<string?> CompleteWithOllamaAsync(BridgeEditableSettings settings,
        LocalAiJobRequest request, CancellationToken cancellationToken)
    {
        // Ollama's OpenAI compatibility layer converts a JSON schema to a grammar. Large bounded
        // strings and regexes can exceed its repetition limits. Its native endpoint can still
        // enforce the important object shape after those costly bounds are removed; the control
        // plane validates the complete schema before accepting the result.
        var schemaInstruction = $"""
            {request.SystemInstruction}

            Return only one JSON object matching this JSON Schema. Do not use Markdown fences.
            {request.ResponseSchema.GetRawText()}
            """;
        var body = new
        {
            model = request.Model,
            messages = new object[]
            {
                new { role = "system", content = schemaInstruction },
                new { role = "user", content = request.Input },
            },
            stream = false,
            // A reasoning model would spend the bounded output and time on its reasoning
            // and return no answer. Models without reasoning ignore this.
            think = false,
            format = OllamaGrammarSchema(request.ResponseSchema),
            options = new
            {
                temperature = 0,
                num_predict = request.MaximumOutputTokens,
                num_ctx = ContextTokens(schemaInstruction, request),
            },
        };
        using var document = await SendAsync(
            OllamaEndpoint(settings.AiBaseUrl, "api/chat"), body, cancellationToken);
        RejectTruncated(document.RootElement, "done_reason");
        return MessageContent(document.RootElement);
    }

    // An answer that ran out of room is unfinished JSON. Its own code tells a model that needs
    // more room from one that cannot follow the schema.
    private static void RejectTruncated(JsonElement container, string property)
    {
        if (container.ValueKind == JsonValueKind.Object
            && container.TryGetProperty(property, out var reason)
            && reason.ValueKind == JsonValueKind.String && reason.ValueEquals("length"))
            throw new LocalAiException("local-ai-output-truncated");
    }

    // Ollama silently cuts a prompt that does not fit its default context, which is smaller
    // than Ahova's instruction alone. Ask for what this request needs, in steps so that
    // the model is not reloaded for every question, and with a limit for home computers.
    internal static int ContextTokens(string instruction, LocalAiJobRequest request)
    {
        const int step = 4096, maximum = 32_768;
        var tokens = EstimateTokens(instruction) + EstimateTokens(request.Input)
            + request.MaximumOutputTokens + 256;
        return Math.Clamp((tokens + step - 1) / step * step, 2 * step, maximum);
    }

    // Deliberately generous: about three Latin characters, or one and a half of any other
    // script, make one token.
    private static int EstimateTokens(string text)
    {
        var ascii = text.Count(char.IsAscii);
        return ascii / 3 + (text.Length - ascii) * 2 / 3 + 1;
    }

    // The model server is an untrusted dependency: it may answer with an HTML error page, a
    // JSON error object, or an unbounded stream. None of those may escape as an unhandled
    // exception or an unbounded allocation.
    private async Task<JsonDocument> SendAsync(Uri endpoint, object body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body, options: JsonOptions),
        };
        using var response = await httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        try
        {
            var bytes = await BoundedHttpContent.ReadBytesAsync(response.Content,
                MaximumResponseBytes, cancellationToken);
            return JsonDocument.Parse(bytes);
        }
        catch (BoundedHttpContent.LimitExceededException exception)
        {
            throw new LocalAiException("local-ai-response-too-large", exception);
        }
        catch (JsonException exception)
        {
            throw new LocalAiException("local-ai-response-invalid", exception);
        }
        catch (IOException exception)
        {
            throw new HttpRequestException("Local AI response was interrupted.", exception);
        }
    }

    private static string? MessageContent(JsonElement container) =>
        container.ValueKind == JsonValueKind.Object
        && container.TryGetProperty("message", out var message)
        && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content)
        && content.ValueKind is JsonValueKind.String or JsonValueKind.Null
            ? content.GetString()
            : throw new LocalAiException("local-ai-response-invalid");

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        var settings = configuration.Snapshot();
        if (!settings.AiEnabled || settings.AiAllowedModels.Count == 0) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var response = await httpClient.GetAsync(
                IsOllama(settings.AiProvider)
                    ? OllamaEndpoint(settings.AiBaseUrl, "api/tags")
                    : Endpoint(settings.AiBaseUrl, "models"), timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException
            or TaskCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    private static Uri Endpoint(string baseUrl, string path) =>
        new(new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute), path);

    private static Uri OllamaEndpoint(string baseUrl, string path)
    {
        var source = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var builder = new UriBuilder(source);
        var rootPath = builder.Path.TrimEnd('/');
        if (rootPath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            rootPath = rootPath[..^3];
        builder.Path = $"{rootPath.TrimEnd('/')}/{path.TrimStart('/')}";
        builder.Query = string.Empty;
        builder.Fragment = string.Empty;
        return builder.Uri;
    }

    private static bool IsOllama(string provider) =>
        string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase);

    private static JsonElement OllamaGrammarSchema(JsonElement schema)
    {
        var root = JsonNode.Parse(schema.GetRawText())
            ?? throw new LocalAiException("response-schema-invalid");
        RemoveExpensiveGrammarBounds(root);
        return JsonSerializer.SerializeToElement(root, JsonOptions);
    }

    private static void RemoveExpensiveGrammarBounds(JsonNode node)
    {
        if (node is JsonObject value)
        {
            foreach (var key in ExpensiveGrammarKeywords) value.Remove(key);
            foreach (var child in value.Select(item => item.Value).Where(item => item is not null))
                RemoveExpensiveGrammarBounds(child!);
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.Where(item => item is not null))
                RemoveExpensiveGrammarBounds(child!);
        }
    }

    private static readonly string[] ExpensiveGrammarKeywords =
    [
        "minLength", "maxLength", "pattern", "format",
        "uniqueItems", "contains", "minContains", "maxContains",
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf",
        "minProperties", "maxProperties",
    ];
}

public sealed class LocalAiException(string safeCode, Exception? inner = null)
    : Exception(safeCode, inner)
{
    public string SafeCode { get; } = safeCode;
}
