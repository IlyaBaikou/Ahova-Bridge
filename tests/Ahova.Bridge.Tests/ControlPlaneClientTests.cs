using System.Net;
using System.Net.Http.Json;
using Ahova.Bridge.Administration;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Ahova.Bridge.Tests;

/// <summary>
/// How Bridge talks to Ahova when tokens end early, the installation is replaced, the service is
/// older than Bridge, or something else answers in its place.
/// </summary>
public sealed class ControlPlaneClientTests : IDisposable
{
    private readonly string stateDirectory = Path.Combine(Path.GetTempPath(),
        $"ahova-bridge-control-plane-{Guid.NewGuid():N}");
    private readonly ServiceHandler service = new();

    [Fact]
    public async Task ATokenOfThePreviousInstallationIsNeverUsedForTheNewOne()
    {
        using var configuration = Configuration();
        using var client = new BridgeControlPlaneClient(new HttpClient(service), configuration);
        var first = Credential();
        var second = Credential();

        var before = await client.GetAccessTokenAsync(first, CancellationToken.None);
        var after = await client.GetAccessTokenAsync(second, CancellationToken.None);

        Assert.NotEqual(before, after);
        Assert.Equal(after, await client.GetAccessTokenAsync(second, CancellationToken.None));
        Assert.Equal(2, service.TokensIssued);
    }

    [Fact]
    public async Task ARefusedTokenIsReplacedOnceAndTheRequestRepeated()
    {
        using var configuration = Configuration();
        using var client = new BridgeControlPlaneClient(new HttpClient(service), configuration);
        var credential = Credential();
        await client.PollJobAsync(credential, CancellationToken.None);
        service.RevokeTokens();

        await client.PollJobAsync(credential, CancellationToken.None);

        Assert.Equal(2, service.TokensIssued);
        // A service that refuses every token is asked twice, not forever.
        service.RefuseAll = true;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PollJobAsync(credential, CancellationToken.None));
        Assert.Equal(3, service.TokensIssued);
    }

    [Fact]
    public async Task AnOlderServiceStillPairsAndReceivesHeartbeats()
    {
        service.KnowsFamilyModel = false;
        using var configuration = Configuration();
        using var client = new BridgeControlPlaneClient(new HttpClient(service), configuration);
        var capabilities = new[] { "ai.openai-compatible", BridgeCapabilities.FamilyModel };

        var paired = await client.PairAsync(new PairInstallationRequest("synthetic-code",
            Guid.NewGuid(), "synthetic-secret", "1.0.0", capabilities), CancellationToken.None);
        for (var beat = 0; beat < 2; beat++)
            await client.SendHeartbeatAsync(Credential(), new BridgeHeartbeatRequest("1.0.0",
                capabilities, DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal("Synthetic Family", paired.WorkspaceDisplayName);
        // Refused once, then sent without the unknown capability at once.
        Assert.Equal(3, service.Heartbeats);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "pairing-code-invalid")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "pairing-unavailable")]
    [InlineData(null, "pairing-unavailable")]
    public async Task PairingTellsAWrongCodeFromAMissingConnection(HttpStatusCode? status,
        string code)
    {
        service.PairingFailure = () => status is { } value ? new HttpResponseMessage(value)
            : throw new HttpRequestException("synthetic missing network");
        await using var factory = Factory();

        using var response = await SendAsync(factory, HttpMethod.Post, "/api/v1/pair",
            new { pairingCode = "synthetic-code" });

        Assert.Contains(code, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignInPageOfTheNetworkIsNotAPairing()
    {
        service.PairingFailure = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>Sign in</html>"),
        };
        await using var factory = Factory();

        using var response = await SendAsync(factory, HttpMethod.Post, "/api/v1/pair",
            new { pairingCode = "synthetic-code" });

        Assert.Contains("pairing-unavailable", await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        Assert.Null(await factory.Services.GetRequiredService<IInstallationCredentialStore>()
            .ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ABridgeTheFamilyAlreadyDisconnectedCanBeUnpairedHere()
    {
        service.RefuseAll = true;
        await using var factory = Factory();
        _ = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IInstallationCredentialStore>();
        await store.SaveAsync(Credential(), CancellationToken.None);
        var state = factory.Services.GetRequiredService<Runtime.BridgeRuntimeState>();
        state.ReportControlPlaneContact(DateTimeOffset.UtcNow);
        state.ReportControlPlaneFailure();

        using var response = await SendAsync(factory, HttpMethod.Delete, "/api/v1/pair");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Null(await store.ReadAsync(CancellationToken.None));
        // The next pairing starts as "checking", not with the failure of the previous one.
        var status = await state.SnapshotAsync(CancellationToken.None);
        Assert.Null(status.LastControlPlaneContactAt);
        Assert.Null(status.LastSafeFailure);
    }

    private static async Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> factory,
        HttpMethod method, string path, object? body = null)
    {
        var client = factory.CreateClient();
        var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Add("X-Ahova-Setup-Nonce",
            factory.Services.GetRequiredService<SetupSession>().Issue());
        return await client.SendAsync(request);
    }

    private static InstallationCredential Credential() => new(Guid.NewGuid(), Guid.NewGuid(),
        "synthetic-installation-secret", DateTimeOffset.UtcNow, 1, "https://api.example.test");

    private BridgeRuntimeConfiguration Configuration() => new(Options.Create(new BridgeOptions
    {
        StateDirectory = stateDirectory,
        ControlPlaneBaseUrl = "https://api.example.test",
    }));

    private WebApplicationFactory<Program> Factory() => new BridgeFactory(stateDirectory, service);

    public void Dispose()
    {
        service.Dispose();
        if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, true);
    }

    private sealed class BridgeFactory(string stateDirectory, HttpMessageHandler service)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Bridge:StateDirectory", stateDirectory);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Bridge:StateDirectory"] = stateDirectory,
                    ["Bridge:ControlPlaneBaseUrl"] = "https://api.example.test",
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddHttpClient<IBridgeControlPlaneClient, BridgeControlPlaneClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => service);
            });
        }
    }

    private sealed class ServiceHandler : HttpMessageHandler
    {
        private readonly HashSet<string> validTokens = [];

        public int TokensIssued { get; private set; }
        public int Heartbeats { get; private set; }
        public bool RefuseAll { get; set; }
        public bool KnowsFamilyModel { get; set; } = true;
        public Func<HttpResponseMessage>? PairingFailure { get; set; }

        public void RevokeTokens() => validTokens.Clear();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var unknown = !KnowsFamilyModel
                && body.Contains(BridgeCapabilities.FamilyModel, StringComparison.Ordinal);
            if (path.EndsWith("/pairings/exchange", StringComparison.Ordinal))
            {
                if (PairingFailure is not null) return PairingFailure();
                return unknown ? new HttpResponseMessage(HttpStatusCode.BadRequest) : Json(
                    new PairInstallationResponse(Guid.NewGuid(), "Synthetic Family",
                        DateTimeOffset.UtcNow));
            }
            if (request.Headers.Authorization is null)
            {
                var token = $"synthetic-token-{++TokensIssued}";
                validTokens.Add(token);
                return Json(new IssueInstallationTokenResponse(token,
                    DateTimeOffset.UtcNow.AddMinutes(15)));
            }
            if (RefuseAll || !validTokens.Contains(request.Headers.Authorization.Parameter!))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (path.EndsWith("/heartbeat", StringComparison.Ordinal)) Heartbeats++;
            return new HttpResponseMessage(unknown ? HttpStatusCode.BadRequest
                : HttpStatusCode.NoContent);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value),
        };
    }
}
