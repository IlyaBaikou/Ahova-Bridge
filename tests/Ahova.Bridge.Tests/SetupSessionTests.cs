using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ahova.Bridge.Administration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ahova.Bridge.Tests;

/// <summary>
/// The setup token is long-lived, so it must not leak into logs or stay in the browser, and
/// the installation secret must never follow a changed Ahova service address.
/// </summary>
public sealed class SetupSessionTests : IDisposable
{
    private readonly string stateDirectory = Path.Combine(Path.GetTempPath(),
        $"ahova-bridge-session-{Guid.NewGuid():N}");

    [Fact]
    public async Task SetupTokenNeverAppearsInLogs()
    {
        var logs = new RecordingLoggerProvider();
        await using var factory = Factory(services => services.AddSingleton<ILoggerProvider>(logs));
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<SetupAccessToken>().Value;
        using var unlock = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        unlock.Headers.Add(SetupAccessToken.HeaderName, token);
        (await client.SendAsync(unlock)).EnsureSuccessStatusCode();
        using var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        wrong.Headers.Add(SetupAccessToken.HeaderName, "AAAA-AAAA-AAAA-AAAA-AAAA-AAAA");
        _ = await client.SendAsync(wrong);

        var written = string.Join('\n', logs.Messages);
        Assert.Contains("setup page is locked", written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token, written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token.Replace("-", string.Empty, StringComparison.Ordinal), written,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("setup-token=", written, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PageReloadsWithItsSessionAndNeverStoresTheToken()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<SetupAccessToken>().Value;
        using var unlock = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        unlock.Headers.Add(SetupAccessToken.HeaderName, token);
        var nonce = (await (await client.SendAsync(unlock)).Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("nonce").GetString();

        using var reload = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        reload.Headers.Add("X-Ahova-Setup-Nonce", nonce);
        using var reloaded = await client.SendAsync(reload);
        using var forged = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        forged.Headers.Add("X-Ahova-Setup-Nonce", new string('0', 64));
        using var refused = await client.SendAsync(forged);
        using var pageResponse = await client.GetAsync("/");
        var page = await pageResponse.Content.ReadAsStringAsync();

        Assert.Equal(nonce, (await reloaded.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("nonce").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        // The page keeps only the short-lived session, for the life of the tab.
        Assert.DoesNotContain("localStorage.setItem('ahovaBridgeSetupToken'", page,
            StringComparison.Ordinal);
        Assert.Contains("sessionStorage.setItem('ahovaBridgeSetupSession'", page,
            StringComparison.Ordinal);
        // An updated wizard must replace a cached one that still stored the token.
        Assert.Equal("no-cache", pageResponse.Headers.CacheControl?.ToString());
        Assert.Contains("localStorage.removeItem('ahovaBridgeSetupToken')", page,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SessionsExpireAndEachUnlockGetsItsOwn()
    {
        var clock = new TestClock();
        var sessions = new SetupSession(clock);
        var first = sessions.Issue();
        var second = sessions.Issue();

        Assert.NotEqual(first, second);
        Assert.True(sessions.IsValid(first));
        Assert.True(sessions.IsValid(second));
        Assert.False(sessions.IsValid(null));
        Assert.False(sessions.IsValid(first[..^1] + (first[^1] == '0' ? '1' : '0')));

        clock.Now = clock.Now.Add(SetupSession.Lifetime).AddSeconds(1);
        Assert.False(sessions.IsValid(first));
        Assert.True(sessions.IsValid(sessions.Issue()));
    }

    [Theory]
    [InlineData("[::1]:7433", HttpStatusCode.Unauthorized)]
    [InlineData("localhost:7433", HttpStatusCode.Unauthorized)]
    [InlineData("127.0.0.1:7433", HttpStatusCode.Unauthorized)]
    [InlineData("[::2]:7433", HttpStatusCode.Forbidden)]
    [InlineData("bridge.example.test", HttpStatusCode.Forbidden)]
    public async Task SetupSurfaceAnswersOnlyLoopbackNamesIncludingIpv6(string host,
        HttpStatusCode expected)
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        request.Headers.Host = host;

        using var response = await client.SendAsync(request);

        // 401 means the request passed the loopback boundary and only lacks the token.
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task PairedBridgeRefusesAnotherServiceAddressInTheWizard()
    {
        await using var factory = Factory(settings: new()
        {
            ["Bridge:ControlPlaneBaseUrl"] = "https://api.example.test",
        });
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IInstallationCredentialStore>();
        await store.SaveAsync((await store.CreateCandidateAsync(CancellationToken.None)) with
        {
            WorkspaceId = Guid.NewGuid(),
        }, CancellationToken.None);
        var nonce = factory.Services.GetRequiredService<SetupSession>().Issue();
        using var change = new HttpRequestMessage(HttpMethod.Put, "/api/v1/setup/configuration");
        change.Headers.Add("X-Ahova-Setup-Nonce", nonce);
        change.Content = JsonContent.Create(new ConfigureBridgeRequest(
            "https://collector.example.test", 10, 30, false, "ollama",
            "http://host.docker.internal:11434/v1/", [], false, "/data/family-files", false,
            5_000_000, 30));

        using var response = await client.SendAsync(change);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("unpair-before-changing-control-plane", (await response.Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task InstallationSecretIsNeverSentToAnAddressOtherThanTheOneThatPairedIt()
    {
        // The address can also change outside the wizard: an edited environment or settings file.
        var handler = new RecordingHandler();
        await using var factory = Factory(services =>
        {
            services.RemoveAll<IHostedService>();
            services.AddHttpClient<IBridgeControlPlaneClient, BridgeControlPlaneClient>()
                .ConfigurePrimaryHttpMessageHandler(() => handler);
        }, new() { ["Bridge:ControlPlaneBaseUrl"] = "https://collector.example.test" });
        _ = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IInstallationCredentialStore>();
        var controlPlane = factory.Services.GetRequiredService<IBridgeControlPlaneClient>();
        var paired = (await store.CreateCandidateAsync(CancellationToken.None)) with
        {
            WorkspaceId = Guid.NewGuid(),
            ControlPlaneBaseUrl = InstallationCredential.NormalizeControlPlane(
                "https://API.example.test/"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            controlPlane.GetAccessTokenAsync(paired, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            controlPlane.RevokeInstallationAsync(paired, CancellationToken.None));
        Assert.Empty(handler.Requests);

        // The same credential still works against the service that issued it.
        var same = paired with
        {
            ControlPlaneBaseUrl = InstallationCredential.NormalizeControlPlane(
                "https://collector.example.test"),
        };
        Assert.Equal("synthetic-access-token",
            await controlPlane.GetAccessTokenAsync(same, CancellationToken.None));
        Assert.Equal("collector.example.test", Assert.Single(handler.Requests).Host);
    }

    [Fact]
    public async Task CredentialRecordsItsServiceAddressAcrossRestart()
    {
        await using var factory = Factory();
        _ = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IInstallationCredentialStore>();
        await store.SaveAsync((await store.CreateCandidateAsync(CancellationToken.None)) with
        {
            WorkspaceId = Guid.NewGuid(),
            ControlPlaneBaseUrl = "https://api.example.test",
        }, CancellationToken.None);

        var restored = await store.ReadAsync(CancellationToken.None);

        Assert.True(restored!.BelongsTo("https://api.example.test/"));
        Assert.False(restored.BelongsTo("https://collector.example.test"));
        // A credential saved by an earlier version names no service yet.
        Assert.True((restored with { ControlPlaneBaseUrl = null })
            .BelongsTo("https://collector.example.test"));
    }

    private SessionFactory Factory(Action<IServiceCollection>? configure = null,
        Dictionary<string, string?>? settings = null) => new(stateDirectory, configure, settings);

    public void Dispose()
    {
        if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, true);
    }

    private sealed class SessionFactory(string stateDirectory,
        Action<IServiceCollection>? configure, Dictionary<string, string?>? settings)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Bridge:StateDirectory", stateDirectory);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>(settings ?? [])
                {
                    ["Bridge:StateDirectory"] = stateDirectory,
                    ["Bridge:Ai:AllowedModels:0"] = "synthetic-model",
                }));
            if (configure is not null) builder.ConfigureServices(configure);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new IssueInstallationTokenResponse(
                    "synthetic-access-token", DateTimeOffset.UtcNow.AddMinutes(15))),
            });
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Recorder(Messages);

        public void Dispose() { }

        private sealed class Recorder(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter) =>
                messages.Enqueue(formatter(state, exception));
        }
    }
}
