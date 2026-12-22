using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Jobs;
using Microsoft.Extensions.Options;

namespace Ahova.Bridge.Security;

public interface IBridgeJobReceiptStore
{
    Task<BridgeJobProcessingResult?> ReadAsync(BridgeJobEnvelope job,
        CancellationToken cancellationToken);
    Task SaveAsync(BridgeJobEnvelope job, BridgeJobProcessingResult result,
        CancellationToken cancellationToken);
    Task DeleteAsync(Guid jobId, CancellationToken cancellationToken);
    Task<int> PruneExpiredAsync(DateTimeOffset olderThan, CancellationToken cancellationToken);
}

internal sealed class BridgeJobReceiptStore : IBridgeJobReceiptStore
{
    /// <summary>
    /// How long a receipt that carries content (local model output) may stay after it
    /// was written. A job lives at most two minutes, so after this the control plane
    /// can no longer ask for that answer again.
    /// </summary>
    internal static readonly TimeSpan ContentReceiptLifetime = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string root;

    public BridgeJobReceiptStore(IOptions<BridgeOptions> options)
    {
        root = Path.Combine(Path.GetFullPath(options.Value.StateDirectory), "job-receipts");
    }

    public async Task<BridgeJobProcessingResult?> ReadAsync(BridgeJobEnvelope job,
        CancellationToken cancellationToken)
    {
        var path = PathFor(job.JobId);
        if (!RequiresReceipt(job.Capability) || !File.Exists(path)) return null;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var receipt = await JsonSerializer.DeserializeAsync<PersistedJobReceipt>(input,
            JsonOptions, cancellationToken) ?? throw new InvalidDataException(
                "A Bridge job receipt is invalid.");
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(receipt.Fingerprint),
                Encoding.ASCII.GetBytes(Fingerprint(job))))
            throw new BridgeJobReceiptException("job-replay-mismatch");
        return receipt.Result;
    }

    public async Task SaveAsync(BridgeJobEnvelope job, BridgeJobProcessingResult result,
        CancellationToken cancellationToken)
    {
        // Only a finished model answer is worth keeping. A stored failure would answer the
        // retry that was meant to try again.
        if (!RequiresReceipt(job.Capability) || result.Outcome != "completed") return;
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = PathFor(job.JobId);
        var temporary = $"{path}.{Guid.NewGuid():N}.incoming";
        try
        {
            await using var output = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await JsonSerializer.SerializeAsync(output,
                new PersistedJobReceipt(Fingerprint(job), result, DateTimeOffset.UtcNow,
                    job.Capability),
                JsonOptions, cancellationToken);
            await output.FlushAsync(cancellationToken);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public Task DeleteAsync(Guid jobId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(jobId);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    public async Task<int> PruneExpiredAsync(DateTimeOffset olderThan,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) return 0;
        var contentBefore = DateTime.UtcNow - ContentReceiptLifetime;
        var removed = 0;
        foreach (var path in Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var written = File.GetLastWriteTimeUtc(path);
            if (written >= olderThan.UtcDateTime
                && (written >= contentBefore || !await CarriesContentAsync(path, cancellationToken)))
                continue;
            File.Delete(path);
            removed++;
        }
        return removed;
    }

    // Every storage job can safely run again: a write that already happened finds its own
    // identical file, and a delete finds nothing. Answering from a receipt instead would
    // report a file as stored after the family folder or provider was changed.
    internal static bool RequiresReceipt(string? capability) =>
        capability?.StartsWith("storage.", StringComparison.Ordinal) != true;

    // Write and delete receipts left by earlier versions hold only a path, a size and a
    // checksum and are never read again; they go after the configured retention. Anything
    // else is content. The oldest receipts name no capability and are recognized by shape.
    private static async Task<bool> CarriesContentAsync(string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var receipt = await JsonSerializer.DeserializeAsync<PersistedJobReceipt>(input,
                JsonOptions, cancellationToken);
            if (receipt is null) return true;
            if (receipt.Capability is not null)
                return receipt.Capability is not ("storage.write" or "storage.delete");
            return receipt.Result.Result is not { ValueKind: JsonValueKind.Object } result
                || !result.TryGetProperty("relativePath", out _)
                || result.TryGetProperty("contentBase64", out var content)
                    && content.ValueKind != JsonValueKind.Null;
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            // An unreadable receipt can never be replayed; do not keep what it may hold.
            return true;
        }
    }

    private string PathFor(Guid jobId) => Path.Combine(root, $"{jobId:D}.json");

    private static string Fingerprint(BridgeJobEnvelope job)
    {
        var payload = Encoding.UTF8.GetBytes($"{job.Capability}\n{job.Payload.GetRawText()}");
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private sealed record PersistedJobReceipt(string Fingerprint,
        BridgeJobProcessingResult Result, DateTimeOffset CreatedAt, string? Capability = null);
}

public sealed class BridgeJobReceiptException(string safeCode) : Exception(safeCode)
{
    public string SafeCode { get; } = safeCode;
}
