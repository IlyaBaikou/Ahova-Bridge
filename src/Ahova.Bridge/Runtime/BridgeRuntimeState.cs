using System.Reflection;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Security;
using Ahova.Bridge.Capabilities.Ai;
using Ahova.Bridge.Capabilities.Storage;

namespace Ahova.Bridge.Runtime;

/// <summary>How much outbound work a status request may cause.</summary>
public enum HealthProbe
{
    /// <summary>An authenticated operator or the worker: check every enabled capability now.</summary>
    Fresh,

    /// <summary>
    /// An unauthenticated caller (health endpoint). The local model and mounted-folder
    /// checks run at most once per <c>LocalProbeInterval</c>; WebDAV/S3 is never contacted
    /// and reports the last observation.
    /// </summary>
    CachedOnly,
}

public sealed class BridgeRuntimeState(
    IInstallationCredentialStore credentialStore,
    BridgeRuntimeConfiguration configuration,
    ILocalAiClient aiClient,
    ILocalStorageClient storageClient)
{
    private string? lastSafeFailure;
    private long lastControlPlaneContactUnixMilliseconds;
    private int controlPlaneConnected;

    public IReadOnlyList<string> Capabilities
    {
        get
        {
            var settings = configuration.Snapshot();
            var capabilities = new List<string>();
            if (settings.AiEnabled)
            {
                capabilities.Add("ai.openai-compatible");
                capabilities.Add(BridgeCapabilities.FamilyModel);
            }
            if (settings.StorageEnabled)
            {
                capabilities.Add("storage.stat");
                capabilities.Add("storage.read");
                if (!settings.StorageReadOnly)
                {
                    capabilities.Add("storage.write");
                    capabilities.Add("storage.delete");
                }
            }
            return capabilities;
        }
    }

    public string Version { get; } = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        .Split('+')[0] ?? "0.0.0";

    public void ReportFailure(string safeCode) =>
        Volatile.Write(ref lastSafeFailure, safeCode);

    public void ReportHealthy() => Volatile.Write(ref lastSafeFailure, null);

    public void ReportControlPlaneFailure()
    {
        Volatile.Write(ref controlPlaneConnected, 0);
        ReportFailure("control-plane-unavailable");
    }

    /// <summary>
    /// The installation was paired or unpaired: what was observed for the previous one says
    /// nothing about it.
    /// </summary>
    public void ForgetControlPlane()
    {
        Interlocked.Exchange(ref lastControlPlaneContactUnixMilliseconds, 0);
        Volatile.Write(ref controlPlaneConnected, 0);
        ReportHealthy();
    }

    public void ReportControlPlaneContact(DateTimeOffset contactedAt)
    {
        Interlocked.Exchange(ref lastControlPlaneContactUnixMilliseconds,
            contactedAt.ToUnixTimeMilliseconds());
        Volatile.Write(ref controlPlaneConnected, 1);
    }

    private static readonly TimeSpan LocalProbeInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RemoteObservationLifetime = TimeSpan.FromMinutes(5);
    private Observation? aiObservation;
    private Observation? storageObservation;

    public Task<BridgeRuntimeStatus> SnapshotAsync(CancellationToken cancellationToken) =>
        SnapshotAsync(HealthProbe.Fresh, cancellationToken);

    public async Task<BridgeRuntimeStatus> SnapshotAsync(HealthProbe probe,
        CancellationToken cancellationToken)
    {
        var credential = await credentialStore.ReadAsync(cancellationToken);
        var settings = configuration.Snapshot();
        var now = DateTimeOffset.UtcNow;
        string aiHealth;
        if (!settings.AiEnabled) aiHealth = "disabled";
        else if (probe == HealthProbe.CachedOnly
            && Current(ref aiObservation, settings, now, LocalProbeInterval) is { } ai)
            aiHealth = ai.Health;
        else
            aiHealth = Remember(ref aiObservation, settings,
                await aiClient.IsHealthyAsync(cancellationToken));
        string storageHealth;
        if (!settings.StorageEnabled) storageHealth = "disabled";
        else if (probe == HealthProbe.CachedOnly && settings.StorageProvider != "mounted")
            storageHealth = Current(ref storageObservation, settings, now,
                RemoteObservationLifetime)?.Health ?? "unavailable";
        else if (probe == HealthProbe.CachedOnly
            && Current(ref storageObservation, settings, now, LocalProbeInterval) is { } mounted)
            storageHealth = mounted.Health;
        else
            storageHealth = Remember(ref storageObservation, settings,
                await storageClient.IsHealthyAsync(cancellationToken));
        var lastContact = Interlocked.Read(ref lastControlPlaneContactUnixMilliseconds);
        return new BridgeRuntimeStatus(
            credential is not null,
            credential?.InstallationId,
            !string.IsNullOrWhiteSpace(configuration.Snapshot().ControlPlaneBaseUrl),
            Capabilities,
            Version,
            Volatile.Read(ref lastSafeFailure),
            aiHealth,
            storageHealth,
            lastContact == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(lastContact),
            Volatile.Read(ref controlPlaneConnected) == 1);
    }

    // Observations are bound to the settings instance that produced them, so a configuration
    // change can never be answered with the health of the previous endpoint.
    private static Observation? Current(ref Observation? slot, BridgeEditableSettings settings,
        DateTimeOffset now, TimeSpan lifetime) =>
        Volatile.Read(ref slot) is { } value && ReferenceEquals(value.Settings, settings)
            && now - value.ObservedAt <= lifetime ? value : null;

    private static string Remember(ref Observation? slot, BridgeEditableSettings settings,
        bool healthy)
    {
        var health = healthy ? "healthy" : "unavailable";
        Volatile.Write(ref slot, new Observation(settings, health, DateTimeOffset.UtcNow));
        return health;
    }

    private sealed record Observation(BridgeEditableSettings Settings, string Health,
        DateTimeOffset ObservedAt);
}
