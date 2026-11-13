using System.Text.Json;
using Ahova.Bridge.Capabilities.Ai;
using Ahova.Bridge.Capabilities.Storage;
using Ahova.Bridge.ControlPlane;

namespace Ahova.Bridge.Jobs;

public sealed record BridgeJobProcessingResult(
    string Outcome,
    JsonElement? Result,
    string? SafeFailureCode);

public interface IBridgeJobProcessor
{
    Task<BridgeJobProcessingResult> ProcessAsync(BridgeJobEnvelope job,
        CancellationToken cancellationToken);
}

internal sealed class BridgeJobProcessor(ILocalAiClient aiClient,
    ILocalStorageClient storageClient) : IBridgeJobProcessor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<BridgeJobProcessingResult> ProcessAsync(BridgeJobEnvelope job,
        CancellationToken cancellationToken)
    {
        // Jobs, model output and storage responses are untrusted. Whatever they make a
        // capability throw must end this one job, never the worker or the host process.
        try
        {
            return await ProcessCoreAsync(job, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new("failed", null, "internal-error");
        }
    }

    private async Task<BridgeJobProcessingResult> ProcessCoreAsync(BridgeJobEnvelope job,
        CancellationToken cancellationToken)
    {
        if (job.Capability is null || job.Payload.ValueKind != JsonValueKind.Object)
            return new("rejected", null, "payload-invalid");
        if (job.ExpiresAt <= DateTimeOffset.UtcNow)
            return new("rejected", null, "job-expired");
        if (job.Capability.StartsWith("storage.", StringComparison.Ordinal))
        {
            try
            {
                var result = await storageClient.ProcessAsync(job.Capability, job.Payload,
                    cancellationToken);
                return new("completed", JsonSerializer.SerializeToElement(result, JsonOptions), null);
            }
            catch (LocalStorageException exception)
            {
                return new("failed", null, exception.SafeCode);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            {
                return new("failed", null, "local-storage-unavailable");
            }
            catch (Exception exception) when (exception is HttpRequestException
                or UriFormatException || exception is OperationCanceledException
                    && !cancellationToken.IsCancellationRequested)
            {
                return new("failed", null, "storage-unavailable");
            }
        }
        if (!string.Equals(job.Capability, "ai.openai-compatible",
            StringComparison.Ordinal))
            return new("rejected", null, "capability-unsupported");
        LocalAiJobRequest? request;
        try
        {
            request = job.Payload.Deserialize<LocalAiJobRequest>(JsonOptions);
        }
        catch (JsonException)
        {
            return new("rejected", null, "payload-invalid");
        }
        if (request is null || !string.Equals(job.Capability, request.Capability,
            StringComparison.Ordinal)) return new("rejected", null, "capability-mismatch");
        if (request.Model is null || request.SystemInstruction is null || request.Input is null
            || request.ResponseSchema.ValueKind != JsonValueKind.Object)
            return new("rejected", null, "payload-invalid");
        try
        {
            var result = await aiClient.CompleteAsync(request, cancellationToken);
            using var json = JsonDocument.Parse(result.Json);
            return new("completed", json.RootElement.Clone(), null);
        }
        catch (LocalAiException exception)
        {
            return new("failed", null, exception.SafeCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("failed", null, "local-ai-timeout");
        }
        catch (HttpRequestException)
        {
            return new("failed", null, "local-ai-unavailable");
        }
    }
}
