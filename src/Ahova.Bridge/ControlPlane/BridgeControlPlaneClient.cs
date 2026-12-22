using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.Security;

namespace Ahova.Bridge.ControlPlane;

public interface IBridgeControlPlaneClient
{
    Task<PairInstallationResponse> PairAsync(PairInstallationRequest request,
        CancellationToken cancellationToken);
    Task<string> GetAccessTokenAsync(InstallationCredential credential,
        CancellationToken cancellationToken);
    Task SendHeartbeatAsync(InstallationCredential credential, BridgeHeartbeatRequest request,
        CancellationToken cancellationToken);
    Task<BridgeJobEnvelope?> PollJobAsync(InstallationCredential credential,
        CancellationToken cancellationToken);
    Task CompleteJobAsync(InstallationCredential credential, Guid jobId,
        BridgeJobCompletionRequest request, CancellationToken cancellationToken);
    Task RevokeInstallationAsync(InstallationCredential credential,
        CancellationToken cancellationToken);
}

internal sealed class BridgeControlPlaneClient(
    HttpClient httpClient,
    BridgeRuntimeConfiguration configuration) : IBridgeControlPlaneClient, IDisposable
{
    private const long MaximumJobEnvelopeBytes = 8 * 1024 * 1024;
    // The service may keep the request open until there is work, so a photo opens at once
    // instead of at the next poll. A service that does not know the parameter ignores it.
    private const int PollWaitSeconds = 20;
    private readonly SemaphoreSlim tokenLock = new(1, 1);
    private string? accessToken;
    private DateTimeOffset accessTokenExpiresAt;
    private Guid accessTokenInstallationId;
    // An older service refuses the capability; ask again later, because it may be updated
    // while this process keeps running.
    private DateTimeOffset familyModelRefusedUntil;

    public async Task<PairInstallationResponse> PairAsync(PairInstallationRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PairOnceAsync(request, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode
            == HttpStatusCode.BadRequest && AdvertisesFamilyModel(request.Capabilities))
        {
            // A service older than the capability refuses the whole request. A refused
            // code is not consumed, so asking once more without it is safe.
            return await PairOnceAsync(request with
            {
                Capabilities = WithoutFamilyModel(request.Capabilities),
            }, cancellationToken);
        }
    }

    private async Task<PairInstallationResponse> PairOnceAsync(PairInstallationRequest request,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            Endpoint("api/v1/bridge/pairings/exchange"), request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PairInstallationResponse>(cancellationToken)
            ?? throw new InvalidDataException("The pairing response was empty.");
    }

    public async Task<string> GetAccessTokenAsync(InstallationCredential credential,
        CancellationToken cancellationToken)
    {
        // The installation secret proves this Bridge to the service that paired it. If the
        // configured address now points elsewhere (an edited settings file or environment),
        // sending the secret there would hand that host the family's Bridge identity.
        if (!credential.BelongsTo(configuration.Snapshot().ControlPlaneBaseUrl))
            throw new InvalidOperationException(
                "The Ahova service address changed after pairing. Unpair before using another address.");
        if (CachedToken(credential) is { } cached) return cached;
        await tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (CachedToken(credential) is { } current) return current;
            using var response = await httpClient.PostAsJsonAsync(
                Endpoint("api/v1/bridge/installations/token"),
                new IssueInstallationTokenRequest(credential.InstallationId,
                    credential.WorkspaceId, credential.Secret),
                cancellationToken);
            response.EnsureSuccessStatusCode();
            var token = await response.Content.ReadFromJsonAsync<IssueInstallationTokenResponse>(
                cancellationToken) ?? throw new InvalidDataException("The token response was empty.");
            accessToken = token.AccessToken;
            accessTokenExpiresAt = token.ExpiresAt;
            accessTokenInstallationId = credential.InstallationId;
            return token.AccessToken;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    public async Task SendHeartbeatAsync(InstallationCredential credential,
        BridgeHeartbeatRequest request, CancellationToken cancellationToken)
    {
        var path = $"api/v1/bridge/installations/{credential.InstallationId:D}/heartbeat";
        if (familyModelRefusedUntil > DateTimeOffset.UtcNow)
            request = request with { Capabilities = WithoutFamilyModel(request.Capabilities) };
        using var response = await SendAuthorizedAsync(credential, HttpMethod.Post, path,
            () => JsonContent.Create(request), cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest
            && AdvertisesFamilyModel(request.Capabilities))
        {
            // A service older than the capability refuses the whole heartbeat.
            var reduced = request with { Capabilities = WithoutFamilyModel(request.Capabilities) };
            using var retried = await SendAuthorizedAsync(credential, HttpMethod.Post, path,
                () => JsonContent.Create(reduced), cancellationToken);
            retried.EnsureSuccessStatusCode();
            familyModelRefusedUntil = DateTimeOffset.UtcNow.AddHours(1);
            return;
        }
        response.EnsureSuccessStatusCode();
    }

    public async Task<BridgeJobEnvelope?> PollJobAsync(InstallationCredential credential,
        CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(credential, HttpMethod.Get,
            $"api/v1/bridge/installations/{credential.InstallationId:D}/jobs/next?waitSeconds={PollWaitSeconds}",
            null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaximumJobEnvelopeBytes,
            cancellationToken);
        return await response.Content.ReadFromJsonAsync<BridgeJobEnvelope>(cancellationToken)
            ?? throw new InvalidDataException("The job response was empty.");
    }

    public async Task CompleteJobAsync(InstallationCredential credential, Guid jobId,
        BridgeJobCompletionRequest request, CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(credential, HttpMethod.Post,
            $"api/v1/bridge/installations/{credential.InstallationId:D}/jobs/{jobId:D}/complete",
            () => JsonContent.Create(request), cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task RevokeInstallationAsync(InstallationCredential credential,
        CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(credential, HttpMethod.Delete,
            $"api/v1/bridge/installations/{credential.InstallationId:D}", null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        ForgetToken();
    }

    // The service may end a token early (the installation was revoked, or its database was
    // restored). One refused request drops the token and is tried again with a new one, so
    // a stale token never keeps Bridge disconnected until it would have expired.
    private async Task<HttpResponseMessage> SendAuthorizedAsync(InstallationCredential credential,
        HttpMethod method, string path, Func<HttpContent>? content,
        CancellationToken cancellationToken)
    {
        var response = await SendOnceAsync();
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        response.Dispose();
        ForgetToken();
        return await SendOnceAsync();

        async Task<HttpResponseMessage> SendOnceAsync()
        {
            var token = await GetAccessTokenAsync(credential, cancellationToken);
            using var request = new HttpRequestMessage(method, Endpoint(path))
            {
                Content = content?.Invoke(),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
    }

    // A token proves one installation. After unpairing and pairing again the worker keeps
    // this client, so the cached token must never be used for the new installation.
    private string? CachedToken(InstallationCredential credential) =>
        accessTokenInstallationId == credential.InstallationId
        && !string.IsNullOrWhiteSpace(accessToken)
        && accessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1) ? accessToken : null;

    private void ForgetToken()
    {
        accessToken = null;
        accessTokenExpiresAt = default;
        accessTokenInstallationId = default;
    }

    private static bool AdvertisesFamilyModel(IReadOnlyList<string> capabilities) =>
        capabilities.Contains(BridgeCapabilities.FamilyModel, StringComparer.Ordinal);

    private static string[] WithoutFamilyModel(IReadOnlyList<string> capabilities) =>
        capabilities.Where(value => !string.Equals(value, BridgeCapabilities.FamilyModel,
            StringComparison.Ordinal)).ToArray();

    private Uri Endpoint(string path)
    {
        var configured = configuration.Snapshot().ControlPlaneBaseUrl.Trim();
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException("The Ahova control plane is not configured.");
        return new Uri(new Uri(configured.TrimEnd('/') + "/", UriKind.Absolute), path);
    }

    public void Dispose() => tokenLock.Dispose();
}
