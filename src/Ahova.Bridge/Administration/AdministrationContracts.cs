namespace Ahova.Bridge.Administration;

public sealed record PairBridgeRequest(string PairingCode);

public sealed record PairBridgeResponse(
    Guid InstallationId,
    Guid WorkspaceId,
    string WorkspaceDisplayName);

public sealed record BridgeSetupCheck(
    string Id,
    string State,
    string Summary,
    string? Action = null);

public sealed record BridgeSetupAssessment(
    bool Ready,
    IReadOnlyList<BridgeSetupCheck> Checks);

public sealed record DiscoverLocalAiRequest(
    string? Provider = null,
    string? BaseUrl = null);

public sealed record DiscoveredLocalAi(
    string Provider,
    string BaseUrl,
    IReadOnlyList<string> Models);

public sealed record LocalAiDiscoveryResult(
    IReadOnlyList<DiscoveredLocalAi> Servers);

public sealed record ConfigureBridgeRequest(
    string ControlPlaneBaseUrl,
    int PollIntervalSeconds,
    int HeartbeatIntervalSeconds,
    bool AiEnabled,
    string AiProvider,
    string AiBaseUrl,
    IReadOnlyList<string> AiAllowedModels,
    bool StorageEnabled,
    string StorageRootPath,
    bool StorageReadOnly,
    long StorageMaximumFileBytes,
    int ReceiptRetentionDays,
    string StorageProvider = "mounted",
    string? StorageEndpoint = null,
    string? StorageBucket = null,
    string? StoragePrefix = null,
    string? StorageUsername = null,
    string? StoragePassword = null,
    string? StorageAccessKey = null,
    string? StorageSecretKey = null,
    string? StorageRegion = null);

/// <summary>
/// Short-lived wizard sessions. A session is issued only in exchange for the setup token and
/// is the only thing the page keeps, so the long-lived token never has to be stored by the
/// browser. Sessions live in memory: they end after <see cref="Lifetime"/> or on restart.
/// </summary>
public sealed class SetupSession
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private const int MaximumSessions = 8;
    private readonly object sync = new();
    private readonly List<(byte[] Nonce, DateTimeOffset ExpiresAt)> sessions = [];
    private readonly TimeProvider clock;

    public SetupSession() : this(TimeProvider.System) { }

    internal SetupSession(TimeProvider clock) => this.clock = clock;

    public string Issue()
    {
        var nonce = Convert.ToHexString(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        lock (sync)
        {
            var now = clock.GetUtcNow();
            sessions.RemoveAll(item => item.ExpiresAt <= now);
            if (sessions.Count >= MaximumSessions) sessions.RemoveAt(0);
            sessions.Add((System.Text.Encoding.ASCII.GetBytes(nonce), now.Add(Lifetime)));
        }
        return nonce;
    }

    public bool IsValid(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length != 64) return false;
        var supplied = System.Text.Encoding.UTF8.GetBytes(candidate);
        var valid = false;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            foreach (var (nonce, expiresAt) in sessions)
            {
                valid |= expiresAt > now && supplied.Length == nonce.Length
                    && System.Security.Cryptography.CryptographicOperations
                        .FixedTimeEquals(supplied, nonce);
            }
        }
        return valid;
    }
}
