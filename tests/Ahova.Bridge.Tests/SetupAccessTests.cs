using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ahova.Bridge.Administration;
using Ahova.Bridge.Capabilities.Ai;
using Ahova.Bridge.Capabilities.Storage;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.Runtime;
using Ahova.Bridge.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ahova.Bridge.Tests;

/// <summary>
/// The wizard used to hand its mutation nonce to anyone who sent a loopback Host header. These
/// tests pin the setup token, secret handling on endpoint changes, and the passive health path.
/// </summary>
public sealed class SetupAccessTests : IDisposable
{
    private readonly string stateDirectory = Path.Combine(Path.GetTempPath(),
        $"ahova-bridge-setup-{Guid.NewGuid():N}");

    [Fact]
    public async Task SessionNonceIsNotIssuedWithoutTheSetupToken()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();

        using var missing = await client.GetAsync("/api/v1/setup/session");
        using var wrongRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        wrongRequest.Headers.Add(SetupAccessToken.HeaderName, "AAAA-AAAA-AAAA-AAAA-AAAA-AAAA");
        using var wrong = await client.SendAsync(wrongRequest);
        var token = factory.Services.GetRequiredService<SetupAccessToken>().Value;
        using var rightRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/setup/session");
        // Typed by hand: lower case, no separators.
        rightRequest.Headers.Add(SetupAccessToken.HeaderName,
            token.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant());
        using var right = await client.SendAsync(rightRequest);

        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("setup-token-required", (await missing.Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.DoesNotContain("nonce", await missing.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("setup-token-invalid", (await wrong.Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace((await right.Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("nonce").GetString()));
    }

    [Fact]
    public async Task SetupTokenIsOwnerOnlyAndSurvivesRestart()
    {
        string first;
        await using (var factory = Factory())
        {
            _ = factory.CreateClient();
            first = factory.Services.GetRequiredService<SetupAccessToken>().Value;
        }
        await using var restarted = Factory();
        _ = restarted.CreateClient();
        var second = restarted.Services.GetRequiredService<SetupAccessToken>();
        var path = Path.Combine(stateDirectory, SetupAccessToken.FileName);

        Assert.Equal(first, second.Value);
        Assert.True(second.Persisted);
        Assert.Matches("^([A-HJ-NP-Z2-9]{4}-){5}[A-HJ-NP-Z2-9]{4}$", first);
        Assert.False(second.IsValid(null));
        Assert.False(second.IsValid(first[..^1]));
        Assert.False(second.IsValid(new string('A', 4096)));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task ChangingTheStorageTargetDropsSavedSecretsInsteadOfSendingThemElsewhere()
    {
        using var configuration = new BridgeRuntimeConfiguration(Options.Create(
            new BridgeOptions { StateDirectory = stateDirectory }));
        await configuration.UpdateAsync(Request("webdav", "https://dav.example.test/family",
            username: "family-user", password: "synthetic-password"), CancellationToken.None);

        // Same account on the same server: a blank field keeps the secret (documented UX).
        await configuration.UpdateAsync(Request("webdav", "https://dav.example.test/family/"),
            CancellationToken.None);
        Assert.Equal("synthetic-password", configuration.Snapshot().StoragePassword);

        // A different host, user, or provider without a new password must not inherit it.
        foreach (var request in new[]
        {
            Request("webdav", "https://attacker.example.test/collect"),
            Request("webdav", "https://dav.example.test/family", username: "someone-else"),
            Request("webdav", "http://dav.example.test/family"),
        })
        {
            var failure = await Assert.ThrowsAsync<BridgeConfigurationException>(() =>
                configuration.UpdateAsync(request, CancellationToken.None));
            Assert.Contains(failure.Errors, error => error.StartsWith(
                "WebDAV username and password are required.", StringComparison.Ordinal));
            Assert.Equal("https://dav.example.test/family/",
                configuration.Snapshot().StorageEndpoint);
        }

        await configuration.UpdateAsync(Request("s3", "https://s3.example.test",
            bucket: "family", accessKey: "access-key", secretKey: "synthetic-secret"),
            CancellationToken.None);
        Assert.Equal(string.Empty, configuration.Snapshot().StoragePassword);
        await configuration.UpdateAsync(Request("s3", "https://s3.example.test",
            bucket: "family"), CancellationToken.None);
        Assert.Equal("synthetic-secret", configuration.Snapshot().StorageSecretKey);
        foreach (var request in new[]
        {
            Request("s3", "https://attacker.example.test", bucket: "family"),
            Request("s3", "https://s3.example.test", bucket: "other-bucket"),
            Request("s3", "https://s3.example.test", bucket: "family", accessKey: "other-key"),
        })
        {
            await Assert.ThrowsAsync<BridgeConfigurationException>(() =>
                configuration.UpdateAsync(request, CancellationToken.None));
        }
        Assert.Equal("synthetic-secret", configuration.Snapshot().StorageSecretKey);
    }

    [Fact]
    public async Task AnonymousReadinessNeverTriggersACredentialedStorageCheck()
    {
        var storage = new CountingStorage();
        var ai = new CountingAi();
        await using var factory = Factory(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<ILocalStorageClient>();
            services.AddSingleton<ILocalStorageClient>(storage);
            services.RemoveAll<ILocalAiClient>();
            services.AddSingleton<ILocalAiClient>(ai);
        }, new Dictionary<string, string?>
        {
            ["Bridge:ControlPlaneBaseUrl"] = "https://api.example.test",
            ["Bridge:Ai:Enabled"] = "true",
            ["Bridge:Storage:Enabled"] = "true",
            ["Bridge:Storage:Provider"] = "webdav",
            ["Bridge:Storage:Endpoint"] = "https://dav.example.test/family",
            ["Bridge:Storage:Username"] = "family-user",
            ["Bridge:Storage:Password"] = "synthetic-password",
        });
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IInstallationCredentialStore>();
        await store.SaveAsync((await store.CreateCandidateAsync(CancellationToken.None)) with
        {
            WorkspaceId = Guid.NewGuid(),
        }, CancellationToken.None);
        var state = factory.Services.GetRequiredService<BridgeRuntimeState>();
        state.ReportControlPlaneContact(DateTimeOffset.UtcNow);

        for (var attempt = 0; attempt < 25; attempt++)
        {
            using var ready = await client.GetAsync("/health/ready");
            using var status = await client.GetAsync("/api/v1/status");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, status.StatusCode);
        }
        Assert.Equal(0, storage.HealthChecks);
        Assert.Equal(1, ai.HealthChecks);

        // The worker (or the unlocked wizard) observes health; readiness then reports it.
        await state.SnapshotAsync(HealthProbe.Fresh, CancellationToken.None);
        using var observed = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, observed.StatusCode);
        Assert.Equal(1, storage.HealthChecks);
    }

    [Fact]
    public async Task ResponsesCarryFramingSniffingAndScriptRestrictions()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();

        using var page = await client.GetAsync("/");
        using var api = await client.GetAsync("/api/v1/setup/session");
        var html = await page.Content.ReadAsStringAsync();
        var policy = page.Headers.GetValues("Content-Security-Policy").Single();

        foreach (var response in new[] { page, api })
        {
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
            Assert.Contains("frame-ancestors 'none'",
                response.Headers.GetValues("Content-Security-Policy").Single(),
                StringComparison.Ordinal);
        }
        Assert.Contains("no-store", api.Headers.GetValues("Cache-Control").Single(),
            StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", policy, StringComparison.Ordinal);
        // The policy must authorize exactly the inline script the page ships.
        var script = html[(html.IndexOf("<script>", StringComparison.Ordinal) + 8)..html.IndexOf("</script>", StringComparison.Ordinal)];
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(script)));
        Assert.Contains($"script-src 'sha256-{hash}'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain(" onclick=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" style=\"", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExposureIsReportedOnlyForClientsThatAreNotThisMachine()
    {
        var monitor = new SetupExposureMonitor(NullLogger<SetupExposureMonitor>.Instance);

        monitor.Observe(null);
        monitor.Observe(IPAddress.Loopback);
        monitor.Observe(IPAddress.IPv6Loopback);
        monitor.Observe(IPAddress.Parse("::ffff:127.0.0.1"));
        Assert.False(monitor.ExposedBeyondLoopback);

        // TEST-NET-3 is never a local interface or gateway.
        monitor.Observe(IPAddress.Parse("203.0.113.7"));
        Assert.True(monitor.ExposedBeyondLoopback);
    }

    private static ConfigureBridgeRequest Request(string provider, string endpoint,
        string? username = null, string? password = null, string? bucket = null,
        string? accessKey = null, string? secretKey = null) => new(
        "https://api.example.test", 10, 30, false, "ollama",
        "http://host.docker.internal:11434/v1/", [], true, "/data/family-files", false,
        5_000_000, 30, provider, endpoint, bucket, "ahova", username, password, accessKey,
        secretKey, null);

    private SetupFactory Factory(Action<IServiceCollection>? configure = null,
        Dictionary<string, string?>? settings = null) =>
        new(stateDirectory, configure, settings);

    public void Dispose()
    {
        if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, true);
    }

    private sealed class SetupFactory(string stateDirectory,
        Action<IServiceCollection>? configure, Dictionary<string, string?>? settings)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Bridge:StateDirectory", stateDirectory);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var values = new Dictionary<string, string?>(settings ?? [])
                {
                    ["Bridge:StateDirectory"] = stateDirectory,
                    ["Bridge:Ai:AllowedModels:0"] = "synthetic-model",
                };
                configuration.AddInMemoryCollection(values);
            });
            if (configure is not null) builder.ConfigureServices(configure);
        }
    }

    private sealed class CountingStorage : ILocalStorageClient
    {
        private int healthChecks;
        public int HealthChecks => Volatile.Read(ref healthChecks);

        public Task<LocalStorageJobResult> ProcessAsync(string capability, JsonElement payload,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref healthChecks);
            return Task.FromResult(true);
        }
    }

    private sealed class CountingAi : ILocalAiClient
    {
        private int healthChecks;
        public int HealthChecks => Volatile.Read(ref healthChecks);

        public Task<LocalAiJobResult> CompleteAsync(LocalAiJobRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref healthChecks);
            return Task.FromResult(true);
        }
    }
}
