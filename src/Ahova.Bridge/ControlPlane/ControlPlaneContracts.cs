using System.Text.Json;

namespace Ahova.Bridge.ControlPlane;

public sealed record PairInstallationRequest(
    string PairingCode,
    Guid InstallationId,
    string InstallationSecret,
    string Version,
    IReadOnlyList<string> Capabilities);

public sealed record PairInstallationResponse(
    Guid WorkspaceId,
    string WorkspaceDisplayName,
    DateTimeOffset PairedAt);

public sealed record IssueInstallationTokenRequest(
    Guid InstallationId,
    Guid WorkspaceId,
    string InstallationSecret);

public sealed record IssueInstallationTokenResponse(string AccessToken, DateTimeOffset ExpiresAt);

public sealed record BridgeHeartbeatRequest(
    string Version,
    IReadOnlyList<string> Capabilities,
    DateTimeOffset ObservedAt);

public sealed record BridgeJobEnvelope(
    Guid JobId,
    string LeaseToken,
    string Capability,
    JsonElement Payload,
    DateTimeOffset ExpiresAt);

public sealed record BridgeJobCompletionRequest(
    string LeaseToken,
    string Outcome,
    JsonElement? Result,
    string? SafeFailureCode,
    DateTimeOffset CompletedAt);

public sealed record BridgeRuntimeStatus(
    bool Paired,
    Guid? InstallationId,
    bool ControlPlaneConfigured,
    IReadOnlyList<string> Capabilities,
    string Version,
    string? LastSafeFailure,
    string AiHealth,
    string StorageHealth,
    DateTimeOffset? LastControlPlaneContactAt,
    bool ControlPlaneConnected)
{
    public bool Ready => Paired && ControlPlaneConfigured && ControlPlaneConnected
        && Capabilities.Count > 0
        && AiHealth is "healthy" or "disabled"
        && StorageHealth is "healthy" or "disabled";
}

public static class BridgeCapabilities
{
    /// <summary>
    /// Tells Ahova that this Bridge answers with the model the family chose, whatever model
    /// name a job carries, so the family's questions may be sent here instead of to a
    /// managed provider.
    /// </summary>
    public const string FamilyModel = "ai.family-model";
}
