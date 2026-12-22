using System.Net;
using System.Text;
using System.Text.Json;
using Ahova.Bridge.Capabilities.Ai;
using Ahova.Bridge.Capabilities.Storage;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.ControlPlane;
using Ahova.Bridge.Jobs;
using Ahova.Bridge.Runtime;
using Ahova.Bridge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ahova.Bridge.Tests;

/// <summary>
/// Model servers, WebDAV/S3 endpoints and job payloads are untrusted. Whatever they return must
/// fail one job with a safe code; it must never crash the worker or allocate without a bound.
/// </summary>
public sealed class UntrustedDependencyTests : IDisposable
{
    private static readonly string[] MalformedPathCodes =
        ["storage-path-invalid", "storage-payload-invalid", "payload-invalid"];
    private readonly string stateDirectory = Path.Combine(Path.GetTempPath(),
        $"ahova-bridge-untrusted-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("ollama", "<html><body>502 Bad Gateway</body></html>")]
    [InlineData("ollama", "{\"error\":\"model is loading\"}")]
    [InlineData("ollama", "{\"message\":\"not an object\"}")]
    [InlineData("ollama", "[]")]
    [InlineData("lm-studio", "<html><body>proxy login</body></html>")]
    [InlineData("lm-studio", "{\"error\":{\"message\":\"no model loaded\"}}")]
    [InlineData("lm-studio", "{\"choices\":[]}")]
    [InlineData("lm-studio", "{\"choices\":[{\"text\":\"legacy\"}]}")]
    [InlineData("lm-studio", "{\"choices\":{\"message\":{}}}")]
    public async Task UnexpectedModelResponseFailsOnlyTheJob(string provider, string body)
    {
        var processor = AiProcessor(provider, _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

        var result = await processor.ProcessAsync(AiJob(), CancellationToken.None);

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("local-ai-response-invalid", result.SafeFailureCode);
    }

    [Fact]
    public async Task OversizedModelResponseIsCutOffInsteadOfBuffered()
    {
        var stream = new EndlessStream();
        var processor = AiProcessor("ollama", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream),
        });

        var result = await processor.ProcessAsync(AiJob(), CancellationToken.None);

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("local-ai-response-too-large", result.SafeFailureCode);
        Assert.InRange(stream.BytesServed, 1,
            OpenAiCompatibleLocalAiClient.MaximumResponseBytes + 256 * 1024);
    }

    [Theory]
    [InlineData("{\"relativePath\":null}")]
    [InlineData("{}")]
    [InlineData("{\"relativePath\":\"family\\u0000files/a.bin\"}")]
    [InlineData("{\"relativePath\":\"family\\nfiles/a.bin\"}")]
    [InlineData("{\"relativePath\":42}")]
    [InlineData("[]")]
    public async Task MalformedStoragePathFailsOnlyTheJob(string payload)
    {
        foreach (var provider in new[] { "mounted", "webdav", "s3" })
        {
            var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
            var processor = StorageProcessor(provider, handler);
            using var document = JsonDocument.Parse(payload);

            var result = await processor.ProcessAsync(new BridgeJobEnvelope(Guid.NewGuid(),
                "synthetic-lease", "storage.read", document.RootElement.Clone(),
                DateTimeOffset.UtcNow.AddMinutes(1)), CancellationToken.None);

            Assert.NotEqual("completed", result.Outcome);
            Assert.Contains(result.SafeFailureCode, MalformedPathCodes);
            Assert.Equal(0, handler.Calls);
        }
    }

    [Theory]
    [InlineData("webdav")]
    [InlineData("s3")]
    public async Task RemoteStatHashesWithoutBufferingAndRejectsOversizedBodies(string provider)
    {
        var bytes = Encoding.UTF8.GetBytes("family-file");
        var client = new RemoteStorageClient(new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) })));

        var stat = await client.ProcessAsync("storage.stat",
            new LocalStorageJobRequest("a/b.bin", null, null), Settings(provider, 5_000_000),
            CancellationToken.None);

        Assert.Equal(bytes.Length, stat.SizeBytes);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
            .ToLowerInvariant(), stat.Sha256);
        Assert.Null(stat.ContentBase64);

        foreach (var capability in new[] { "storage.stat", "storage.read" })
        {
            // No Content-Length: the limit must be enforced while streaming.
            var endless = new EndlessStream();
            var unbounded = new RemoteStorageClient(new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(endless) })));
            var failure = await Assert.ThrowsAsync<LocalStorageException>(() =>
                unbounded.ProcessAsync(capability, new LocalStorageJobRequest("a/b.bin", null, null),
                    Settings(provider, 1_000_000), CancellationToken.None));
            Assert.Equal("storage-file-too-large", failure.SafeCode);
            Assert.InRange(endless.BytesServed, 1, 1_000_000 + 256 * 1024);

            // Declared Content-Length over the limit: rejected before reading the body.
            var declared = new EndlessStream();
            var content = new StreamContent(declared);
            content.Headers.ContentLength = 50_000_000;
            var early = new RemoteStorageClient(new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = content })));
            failure = await Assert.ThrowsAsync<LocalStorageException>(() =>
                early.ProcessAsync(capability, new LocalStorageJobRequest("a/b.bin", null, null),
                    Settings(provider, 1_000_000), CancellationToken.None));
            Assert.Equal("storage-file-too-large", failure.SafeCode);
            Assert.Equal(0, declared.BytesServed);
        }
    }

    [Fact]
    public async Task UnreachableRemoteStorageFailsTheJobWithASafeCode()
    {
        var processor = StorageProcessor("webdav", new StubHandler(_ =>
            throw new HttpRequestException("synthetic connection failure")));
        var payload = JsonSerializer.SerializeToElement(new { relativePath = "a/b.bin" });

        var result = await processor.ProcessAsync(new BridgeJobEnvelope(Guid.NewGuid(),
            "synthetic-lease", "storage.read", payload,
            DateTimeOffset.UtcNow.AddMinutes(1)), CancellationToken.None);

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("storage-unavailable", result.SafeFailureCode);
    }

    [Fact]
    public async Task ProcessorTurnsAnyCapabilityExceptionIntoInternalError()
    {
        var processor = new BridgeJobProcessor(new ThrowingAi(), new ThrowingStorage());

        var ai = await processor.ProcessAsync(AiJob(), CancellationToken.None);
        var storage = await processor.ProcessAsync(new BridgeJobEnvelope(Guid.NewGuid(),
            "synthetic-lease", "storage.stat",
            JsonSerializer.SerializeToElement(new { relativePath = "a.bin" }),
            DateTimeOffset.UtcNow.AddMinutes(1)), CancellationToken.None);

        Assert.Equal(("failed", "internal-error"), (ai.Outcome, ai.SafeFailureCode));
        Assert.Equal(("failed", "internal-error"), (storage.Outcome, storage.SafeFailureCode));
    }

    [Fact]
    public async Task WorkerSurvivesUnexpectedExceptionsAndKeepsPolling()
    {
        using var configuration = Configuration("ollama", "mounted");
        var controlPlane = new FlakyControlPlane();
        var credentials = new FixedCredentialStore();
        using var worker = new BridgeWorker(credentials, controlPlane,
            new ThrowingProcessor(), new MemoryReceiptStore(),
            new BridgeRuntimeState(credentials, configuration, new ThrowingAi(),
                new ThrowingStorage()),
            configuration, NullLogger<BridgeWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        var completed = await Task.WhenAny(controlPlane.SecondPoll.Task,
            Task.Delay(TimeSpan.FromSeconds(20)));
        var stillRunning = worker.ExecuteTask is { IsCompleted: false };
        await worker.StopAsync(CancellationToken.None);

        // First poll throws a JsonException (malformed control-plane body), the next returns a job
        // whose processor throws. Before the fix either one faulted ExecuteAsync and stopped
        // the host.
        Assert.Same(controlPlane.SecondPoll.Task, completed);
        Assert.True(stillRunning);
        Assert.False(worker.ExecuteTask!.IsFaulted);
    }

    [Theory]
    [InlineData(2200, 0, 1000)]
    [InlineData(0, 1500, 10_000)]
    public async Task TimeTheServiceSpentWaitingForWorkCountsAsThePause(int heldMilliseconds,
        int leastGap, int greatestGap)
    {
        using var configuration = Configuration("ollama", "mounted");
        var controlPlane = new HoldingControlPlane(TimeSpan.FromMilliseconds(heldMilliseconds));
        var credentials = new FixedCredentialStore();
        using var worker = new BridgeWorker(credentials, controlPlane,
            new ThrowingProcessor(), new MemoryReceiptStore(),
            new BridgeRuntimeState(credentials, configuration, new ThrowingAi(),
                new ThrowingStorage()),
            configuration, NullLogger<BridgeWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        var gap = await controlPlane.Gap.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await worker.StopAsync(CancellationToken.None);

        // A service that answers at once is asked again only after the configured interval.
        Assert.InRange(gap.TotalMilliseconds, leastGap, greatestGap);
    }

    [Fact]
    public async Task CredentialFromAnEarlierVersionIsBoundToItsServiceBeforeTheSecretIsUsed()
    {
        using var configuration = Configuration("ollama", "mounted");
        var credentials = new RecordingCredentialStore();
        var controlPlane = new UnreachableControlPlane(credentials);
        using var worker = new BridgeWorker(credentials, controlPlane,
            new ThrowingProcessor(), new MemoryReceiptStore(),
            new BridgeRuntimeState(credentials, configuration, new ThrowingAi(),
                new ThrowingStorage()),
            configuration, NullLogger<BridgeWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        var contacted = await Task.WhenAny(controlPlane.FirstUse.Task,
            Task.Delay(TimeSpan.FromSeconds(20)));
        await worker.StopAsync(CancellationToken.None);

        // The service never answered, yet the credential is already bound: it was saved
        // with the configured address before the first request that carries the secret.
        Assert.Same(controlPlane.FirstUse.Task, contacted);
        var expected = InstallationCredential.NormalizeControlPlane(
            configuration.Snapshot().ControlPlaneBaseUrl);
        Assert.Equal(expected, credentials.Saved?.ControlPlaneBaseUrl);
        Assert.Equal(expected, (await controlPlane.FirstUse.Task).BoundAddress);
        Assert.True((await controlPlane.FirstUse.Task).SavedBeforeUse);
        Assert.False(credentials.Saved!.BelongsTo("https://collector.example.test"));
    }

    private sealed class RecordingCredentialStore : IInstallationCredentialStore
    {
        private InstallationCredential credential = new(Guid.NewGuid(), Guid.NewGuid(),
            "synthetic-installation-secret", DateTimeOffset.UtcNow, 1);

        public InstallationCredential? Saved { get; private set; }

        public Task<InstallationCredential?> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<InstallationCredential?>(credential);
        public Task<InstallationCredential> CreateCandidateAsync(
            CancellationToken cancellationToken) => Task.FromResult(credential);
        public Task SaveAsync(InstallationCredential value, CancellationToken cancellationToken)
        {
            credential = value;
            Saved = value;
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UnreachableControlPlane(RecordingCredentialStore credentials)
        : IBridgeControlPlaneClient
    {
        public TaskCompletionSource<(string? BoundAddress, bool SavedBeforeUse)> FirstUse { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task Use(InstallationCredential credential)
        {
            FirstUse.TrySetResult((credential.ControlPlaneBaseUrl, credentials.Saved is not null));
            throw new HttpRequestException("synthetic unreachable service");
        }

        public Task SendHeartbeatAsync(InstallationCredential credential,
            BridgeHeartbeatRequest request, CancellationToken cancellationToken) => Use(credential);
        public Task<BridgeJobEnvelope?> PollJobAsync(InstallationCredential credential,
            CancellationToken cancellationToken) =>
            Use(credential).ContinueWith<BridgeJobEnvelope?>(_ => null, TaskScheduler.Default);
        public Task<string> GetAccessTokenAsync(InstallationCredential credential,
            CancellationToken cancellationToken) =>
            Use(credential).ContinueWith(_ => string.Empty, TaskScheduler.Default);
        public Task CompleteJobAsync(InstallationCredential credential, Guid jobId,
            BridgeJobCompletionRequest request, CancellationToken cancellationToken) =>
            Use(credential);
        public Task RevokeInstallationAsync(InstallationCredential credential,
            CancellationToken cancellationToken) => Use(credential);
        public Task<PairInstallationResponse> PairAsync(PairInstallationRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private BridgeJobProcessor AiProcessor(string provider,
        Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new OpenAiCompatibleLocalAiClient(new HttpClient(new StubHandler(respond)),
            Configuration(provider, "mounted")), new ThrowingStorage());

    private BridgeJobProcessor StorageProcessor(string provider, StubHandler handler)
    {
        var configuration = Configuration("ollama", provider);
        var options = Options.Create(new BridgeOptions { StateDirectory = stateDirectory });
        return new(new ThrowingAi(), new LocalStorageClient(configuration, options,
            new RemoteStorageClient(new HttpClient(handler))));
    }

    private static BridgeJobEnvelope AiJob()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            capability = "ai.openai-compatible",
            model = "test-model",
            systemInstruction = "Answer from the supplied source.",
            input = "What is covered?",
            responseSchema = new { type = "object" },
            maximumOutputTokens = 512,
            timeoutSeconds = 30,
        });
        return new(Guid.NewGuid(), "synthetic-lease", "ai.openai-compatible", payload,
            DateTimeOffset.UtcNow.AddMinutes(1));
    }

    private BridgeRuntimeConfiguration Configuration(string aiProvider, string storageProvider) =>
        new(Options.Create(new BridgeOptions
        {
            StateDirectory = Path.Combine(stateDirectory, Guid.NewGuid().ToString("N")),
            ControlPlaneBaseUrl = "https://api.example.test",
            PollIntervalSeconds = 2,
            Ai = new LocalAiOptions
            {
                Enabled = true,
                Provider = aiProvider,
                BaseUrl = "http://localhost:11434/v1/",
                AllowedModels = ["test-model"],
            },
            Storage = new LocalStorageOptions
            {
                Enabled = true,
                Provider = storageProvider,
                RootPath = Path.Combine(stateDirectory, "files"),
                Endpoint = storageProvider == "mounted" ? string.Empty
                    : "https://storage.example.test/root",
                Bucket = "family-files",
                Prefix = "ahova",
                Username = "family-user",
                Password = "synthetic-password",
                AccessKey = "access-key",
                SecretKey = "synthetic-secret",
            },
        }));

    private static BridgeEditableSettings Settings(string provider, long maximumBytes) => new(
        "https://api.example.test", 10, 30, false, "ollama",
        "http://127.0.0.1:11434/v1/", [], true, provider, "/data/family-files",
        "https://storage.example.test/root", "family-files", "ahova", "family-user",
        "synthetic-password", "access-key", "synthetic-secret", "us-east-1", false,
        maximumBytes, 30);

    public void Dispose()
    {
        if (Directory.Exists(stateDirectory)) Directory.Delete(stateDirectory, true);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    /// <summary>Serves zero bytes forever and counts how many the reader actually pulled.</summary>
    private sealed class EndlessStream : Stream
    {
        public long BytesServed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => BytesServed;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            BytesServed += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingAi : ILocalAiClient
    {
        public Task<LocalAiJobResult> CompleteAsync(LocalAiJobRequest request,
            CancellationToken cancellationToken) =>
            throw new KeyNotFoundException("synthetic unexpected failure");
        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class ThrowingStorage : ILocalStorageClient
    {
        public Task<LocalStorageJobResult> ProcessAsync(string capability, JsonElement payload,
            CancellationToken cancellationToken) =>
            throw new ArgumentException("synthetic unexpected failure");
        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class ThrowingProcessor : IBridgeJobProcessor
    {
        public Task<BridgeJobProcessingResult> ProcessAsync(BridgeJobEnvelope job,
            CancellationToken cancellationToken) =>
            throw new FormatException("synthetic unexpected failure");
    }

    private sealed class FixedCredentialStore : IInstallationCredentialStore
    {
        private readonly InstallationCredential credential = new(Guid.NewGuid(),
            Guid.NewGuid(), "synthetic-installation-secret", DateTimeOffset.UtcNow, 1);

        public Task<InstallationCredential?> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<InstallationCredential?>(credential);
        public Task<InstallationCredential> CreateCandidateAsync(
            CancellationToken cancellationToken) => Task.FromResult(credential);
        public Task SaveAsync(InstallationCredential value,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MemoryReceiptStore : IBridgeJobReceiptStore
    {
        public Task<BridgeJobProcessingResult?> ReadAsync(BridgeJobEnvelope job,
            CancellationToken cancellationToken) =>
            Task.FromResult<BridgeJobProcessingResult?>(null);
        public Task SaveAsync(BridgeJobEnvelope job, BridgeJobProcessingResult result,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task<int> PruneExpiredAsync(DateTimeOffset olderThan,
            CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class HoldingControlPlane(TimeSpan held) : IBridgeControlPlaneClient
    {
        private long answeredAt;
        public TaskCompletionSource<TimeSpan> Gap { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<BridgeJobEnvelope?> PollJobAsync(InstallationCredential credential,
            CancellationToken cancellationToken)
        {
            if (answeredAt != 0)
                Gap.TrySetResult(System.Diagnostics.Stopwatch.GetElapsedTime(answeredAt));
            await Task.Delay(held, cancellationToken);
            answeredAt = System.Diagnostics.Stopwatch.GetTimestamp();
            return null;
        }

        public Task<PairInstallationResponse> PairAsync(PairInstallationRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetAccessTokenAsync(InstallationCredential credential,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SendHeartbeatAsync(InstallationCredential credential,
            BridgeHeartbeatRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task CompleteJobAsync(InstallationCredential credential, Guid jobId,
            BridgeJobCompletionRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task RevokeInstallationAsync(InstallationCredential credential,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FlakyControlPlane : IBridgeControlPlaneClient
    {
        private int polls;
        public TaskCompletionSource SecondPoll { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BridgeJobEnvelope?> PollJobAsync(InstallationCredential credential,
            CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref polls);
            if (attempt == 1) throw new JsonException("synthetic malformed control-plane body");
            if (attempt == 2)
                return Task.FromResult<BridgeJobEnvelope?>(new(Guid.NewGuid(), "synthetic-lease",
                    "storage.stat", JsonSerializer.SerializeToElement(new { relativePath = "a" }),
                    DateTimeOffset.UtcNow.AddMinutes(1)));
            SecondPoll.TrySetResult();
            return Task.FromResult<BridgeJobEnvelope?>(null);
        }

        public Task<PairInstallationResponse> PairAsync(PairInstallationRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetAccessTokenAsync(InstallationCredential credential,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SendHeartbeatAsync(InstallationCredential credential,
            BridgeHeartbeatRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task CompleteJobAsync(InstallationCredential credential, Guid jobId,
            BridgeJobCompletionRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task RevokeInstallationAsync(InstallationCredential credential,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
