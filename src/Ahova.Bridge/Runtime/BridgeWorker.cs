using System.Diagnostics;
using System.Text.Json;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Jobs;
using Ahova.Bridge.Security;

namespace Ahova.Bridge.Runtime;

internal sealed class BridgeWorker(
    IInstallationCredentialStore credentialStore,
    IBridgeControlPlaneClient controlPlane,
    IBridgeJobProcessor processor,
    IBridgeJobReceiptStore receiptStore,
    BridgeRuntimeState runtimeState,
    BridgeRuntimeConfiguration configuration,
    ILogger<BridgeWorker> logger) : BackgroundService
{
    private static readonly Action<ILogger, string, Exception?> ControlPlaneUnavailable =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1, "ControlPlaneUnavailable"),
            "Bridge control plane is unavailable ({Reason}); retrying without job content.");
    private static readonly Action<ILogger, string, Exception?> UnexpectedFailure =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(2, "WorkerIterationFailed"),
            "Bridge worker iteration failed with {ExceptionType}; continuing without job content.");
    private DateTimeOffset nextHeartbeatAt;
    private DateTimeOffset nextReceiptPruneAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = Stopwatch.GetTimestamp();
            var waited = TimeSpan.Zero;
            try
            {
                // Files are requested several at a time and each request lives for a minute:
                // take the next job at once and only wait when there was none.
                if (await RunOnceAsync(stoppingToken)) continue;
                // Time the service already spent waiting for work counts as the pause.
                waited = Stopwatch.GetElapsedTime(startedAt);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is HttpRequestException
                or InvalidOperationException or InvalidDataException or JsonException
                or OperationCanceledException)
            {
                // The exception itself names addresses; logs are shared with support.
                runtimeState.ReportControlPlaneFailure();
                ControlPlaneUnavailable(logger, Reason(exception), null);
            }
#pragma warning disable CA1031 // An unhandled BackgroundService exception stops the host.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                // Only the exception type is logged: messages may quote job or provider content.
                runtimeState.ReportFailure("internal-error");
                UnexpectedFailure(logger, exception.GetType().Name, null);
            }
            try
            {
                var pause = TimeSpan.FromSeconds(configuration.Snapshot().PollIntervalSeconds)
                    - waited;
                if (pause > TimeSpan.Zero) await Task.Delay(pause, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static string Reason(Exception exception) => exception is HttpRequestException http
        ? http.StatusCode is { } status ? $"HTTP {(int)status}" : http.HttpRequestError.ToString()
        : exception.GetType().Name;

    /// <summary>Returns whether a job was processed, so more may be waiting.</summary>
    private async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        var settings = configuration.Snapshot();
        if (nextReceiptPruneAt <= DateTimeOffset.UtcNow)
        {
            await receiptStore.PruneExpiredAsync(
                DateTimeOffset.UtcNow.AddDays(-settings.ReceiptRetentionDays), cancellationToken);
            // Frequent enough that a receipt holding model output is gone soon after
            // its job can no longer be asked for again.
            nextReceiptPruneAt = DateTimeOffset.UtcNow.AddMinutes(5);
        }
        var credential = await credentialStore.ReadAsync(cancellationToken);
        if (credential is null || string.IsNullOrWhiteSpace(settings.ControlPlaneBaseUrl)) return false;
        if (credential.ControlPlaneBaseUrl is null)
        {
            // Paired by an earlier version, which did not record the service address.
            // Bind the credential to the configured address now, before the secret is
            // used at all, so a later change of that address can never redirect it. The
            // address in effect at this first start is the one the earlier version was
            // already sending the secret to.
            credential = credential with
            {
                ControlPlaneBaseUrl = InstallationCredential.NormalizeControlPlane(
                    settings.ControlPlaneBaseUrl),
            };
            await credentialStore.SaveAsync(credential, cancellationToken);
        }
        if (nextHeartbeatAt <= DateTimeOffset.UtcNow)
        {
            await controlPlane.SendHeartbeatAsync(credential,
                new BridgeHeartbeatRequest(runtimeState.Version, runtimeState.Capabilities,
                    DateTimeOffset.UtcNow), cancellationToken);
            runtimeState.ReportControlPlaneContact(DateTimeOffset.UtcNow);
            // Keeps the unauthenticated readiness endpoint current without letting its
            // callers trigger credentialed storage requests themselves.
            await runtimeState.SnapshotAsync(HealthProbe.Fresh, cancellationToken);
            nextHeartbeatAt = DateTimeOffset.UtcNow.AddSeconds(
                settings.HeartbeatIntervalSeconds);
        }

        var job = await controlPlane.PollJobAsync(credential, cancellationToken);
        runtimeState.ReportControlPlaneContact(DateTimeOffset.UtcNow);
        if (job is null)
        {
            runtimeState.ReportHealthy();
            return false;
        }
        BridgeJobProcessingResult? result;
        try
        {
            result = await receiptStore.ReadAsync(job, cancellationToken);
        }
        catch (BridgeJobReceiptException exception)
        {
            result = new BridgeJobProcessingResult("rejected", null, exception.SafeCode);
        }
        if (result is null)
        {
            using var lease = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var remaining = job.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero) lease.CancelAfter(remaining);
            try
            {
                result = await processor.ProcessAsync(job, lease.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The job's own deadline passed; the host is not stopping.
                result = new BridgeJobProcessingResult("failed", null, "job-expired");
            }
            await receiptStore.SaveAsync(job, result, cancellationToken);
        }
        await controlPlane.CompleteJobAsync(credential, job.JobId,
            new BridgeJobCompletionRequest(job.LeaseToken, result.Outcome, result.Result,
                result.SafeFailureCode, DateTimeOffset.UtcNow), cancellationToken);
        runtimeState.ReportControlPlaneContact(DateTimeOffset.UtcNow);
        await receiptStore.DeleteAsync(job.JobId, cancellationToken);
        if (result.Outcome == "completed") runtimeState.ReportHealthy();
        else runtimeState.ReportFailure(result.SafeFailureCode ?? "job-failed");
        return true;
    }
}
