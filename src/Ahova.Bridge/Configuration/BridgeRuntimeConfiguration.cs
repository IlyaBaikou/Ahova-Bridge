using System.Text.Json;
using Ahova.Bridge.Administration;
using Microsoft.Extensions.Options;

namespace Ahova.Bridge.Configuration;

public sealed record BridgeEditableSettings(
    string ControlPlaneBaseUrl,
    int PollIntervalSeconds,
    int HeartbeatIntervalSeconds,
    bool AiEnabled,
    string AiProvider,
    string AiBaseUrl,
    IReadOnlyList<string> AiAllowedModels,
    bool StorageEnabled,
    string StorageProvider,
    string StorageRootPath,
    string StorageEndpoint,
    string StorageBucket,
    string StoragePrefix,
    string StorageUsername,
    string StoragePassword,
    string StorageAccessKey,
    string StorageSecretKey,
    string StorageRegion,
    bool StorageReadOnly,
    long StorageMaximumFileBytes,
    int ReceiptRetentionDays);

public sealed class BridgeRuntimeConfiguration : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string settingsPath;
    // BRIDGE_STORAGE_READ_ONLY is the operator's restriction on this computer. Settings saved
    // in the wizard may add the restriction but never lift it.
    private readonly bool readOnlyRequired;
    private BridgeEditableSettings current;

    public BridgeRuntimeConfiguration(IOptions<BridgeOptions> options)
    {
        var defaults = options.Value;
        settingsPath = Path.Combine(Path.GetFullPath(defaults.StateDirectory), "settings.json");
        readOnlyRequired = defaults.Storage.ReadOnly;
        var loaded = Load(settingsPath) ?? FromOptions(defaults);
        current = loaded with { StorageReadOnly = loaded.StorageReadOnly || readOnlyRequired };
        var errors = Validate(current);
        if (errors.Count > 0)
            throw new InvalidDataException(string.Join(Environment.NewLine, errors));
    }

    public BridgeEditableSettings Snapshot() => Volatile.Read(ref current);
    public BridgeEditableSettings PublicSnapshot() => Snapshot() with
    {
        StoragePassword = string.Empty,
        StorageAccessKey = string.Empty,
        StorageSecretKey = string.Empty,
    };

    public async Task<BridgeEditableSettings> UpdateAsync(ConfigureBridgeRequest request,
        CancellationToken cancellationToken)
    {
        // A blank secret field means "keep what is saved" only while it would still be sent to
        // the same account on the same server. Otherwise whoever can edit the endpoint could
        // have Bridge present the saved WebDAV password or S3 signature to a host they chose.
        var provider = (request.StorageProvider ?? "mounted").Trim().ToLowerInvariant();
        var endpoint = request.StorageEndpoint?.Trim() ?? string.Empty;
        var bucket = request.StorageBucket?.Trim() ?? string.Empty;
        var sameTarget = string.Equals(provider, current.StorageProvider, StringComparison.Ordinal)
            && string.Equals(endpoint.TrimEnd('/'), current.StorageEndpoint.TrimEnd('/'),
                StringComparison.Ordinal);
        var username = string.IsNullOrWhiteSpace(request.StorageUsername)
            ? current.StorageUsername : request.StorageUsername.Trim();
        var password = !string.IsNullOrEmpty(request.StoragePassword) ? request.StoragePassword
            : sameTarget && string.Equals(username, current.StorageUsername,
                StringComparison.Ordinal) ? current.StoragePassword : string.Empty;
        var accessKey = !string.IsNullOrWhiteSpace(request.StorageAccessKey)
            ? request.StorageAccessKey.Trim()
            : sameTarget ? current.StorageAccessKey : string.Empty;
        var secretKey = !string.IsNullOrEmpty(request.StorageSecretKey) ? request.StorageSecretKey
            : sameTarget && string.Equals(bucket, current.StorageBucket, StringComparison.Ordinal)
                && string.Equals(accessKey, current.StorageAccessKey, StringComparison.Ordinal)
                ? current.StorageSecretKey : string.Empty;
        var candidate = new BridgeEditableSettings(
            request.ControlPlaneBaseUrl.Trim(),
            Math.Clamp(request.PollIntervalSeconds, 2, 300),
            Math.Clamp(request.HeartbeatIntervalSeconds, 5, 600),
            request.AiEnabled,
            request.AiProvider.Trim().ToLowerInvariant(),
            request.AiBaseUrl.Trim(),
            request.AiAllowedModels.Select(item => item.Trim())
                .Where(item => item.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            request.StorageEnabled,
            provider,
            request.StorageRootPath.Trim(),
            endpoint,
            bucket,
            request.StoragePrefix?.Trim().Trim('/') ?? string.Empty,
            username,
            password,
            accessKey,
            secretKey,
            string.IsNullOrWhiteSpace(request.StorageRegion) ? "us-east-1" : request.StorageRegion.Trim(),
            request.StorageReadOnly || readOnlyRequired,
            request.StorageMaximumFileBytes,
            request.ReceiptRetentionDays);
        var errors = Validate(candidate);
        if (errors.Count > 0) throw new BridgeConfigurationException(errors);

        await gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(settingsPath)!;
            Directory.CreateDirectory(directory);
            var temporary = $"{settingsPath}.{Guid.NewGuid():N}.incoming";
            try
            {
                await using var output = new FileStream(temporary, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                await JsonSerializer.SerializeAsync(output, candidate, JsonOptions,
                    cancellationToken);
                await output.FlushAsync(cancellationToken);
                Protect(temporary);
                File.Move(temporary, settingsPath, true);
                Protect(settingsPath);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            Volatile.Write(ref current, candidate);
            return candidate;
        }
        finally
        {
            gate.Release();
        }
    }

    private static BridgeEditableSettings FromOptions(BridgeOptions options) => new(
        options.ControlPlaneBaseUrl, options.PollIntervalSeconds,
        options.HeartbeatIntervalSeconds, options.Ai.Enabled, options.Ai.Provider,
        options.Ai.BaseUrl, options.Ai.AllowedModels, options.Storage.Enabled,
        options.Storage.Provider, options.Storage.RootPath, options.Storage.Endpoint,
        options.Storage.Bucket, options.Storage.Prefix, options.Storage.Username,
        options.Storage.Password, options.Storage.AccessKey, options.Storage.SecretKey,
        options.Storage.Region, options.Storage.ReadOnly,
        options.Storage.MaximumFileBytes, options.ReceiptRetentionDays);

    private static BridgeEditableSettings? Load(string path)
    {
        if (!File.Exists(path)) return null;
        using var input = File.OpenRead(path);
        var loaded = JsonSerializer.Deserialize<BridgeEditableSettings>(input, JsonOptions);
        return loaded is null ? null : loaded with
        {
            ReceiptRetentionDays = loaded.ReceiptRetentionDays == 0 ? 30 : loaded.ReceiptRetentionDays,
            StorageProvider = string.IsNullOrWhiteSpace(loaded.StorageProvider)
                ? "mounted" : loaded.StorageProvider,
            StorageEndpoint = loaded.StorageEndpoint ?? string.Empty,
            StorageBucket = loaded.StorageBucket ?? string.Empty,
            StoragePrefix = loaded.StoragePrefix ?? string.Empty,
            StorageUsername = loaded.StorageUsername ?? string.Empty,
            StoragePassword = loaded.StoragePassword ?? string.Empty,
            StorageAccessKey = loaded.StorageAccessKey ?? string.Empty,
            StorageSecretKey = loaded.StorageSecretKey ?? string.Empty,
            StorageRegion = string.IsNullOrWhiteSpace(loaded.StorageRegion)
                ? "us-east-1" : loaded.StorageRegion,
        };
    }

    private static IReadOnlyList<string> Validate(BridgeEditableSettings settings)
    {
        var options = new BridgeOptions
        {
            StateDirectory = "/runtime-validation",
            ControlPlaneBaseUrl = settings.ControlPlaneBaseUrl,
            PollIntervalSeconds = settings.PollIntervalSeconds,
            HeartbeatIntervalSeconds = settings.HeartbeatIntervalSeconds,
            ReceiptRetentionDays = settings.ReceiptRetentionDays,
            Ai = new LocalAiOptions
            {
                Enabled = settings.AiEnabled,
                Provider = settings.AiProvider,
                BaseUrl = settings.AiBaseUrl,
                AllowedModels = settings.AiAllowedModels,
            },
            Storage = new LocalStorageOptions
            {
                Enabled = settings.StorageEnabled,
                Provider = settings.StorageProvider,
                RootPath = settings.StorageRootPath,
                Endpoint = settings.StorageEndpoint,
                Bucket = settings.StorageBucket,
                Prefix = settings.StoragePrefix,
                Username = settings.StorageUsername,
                Password = settings.StoragePassword,
                AccessKey = settings.StorageAccessKey,
                SecretKey = settings.StorageSecretKey,
                Region = settings.StorageRegion,
                ReadOnly = settings.StorageReadOnly,
                MaximumFileBytes = settings.StorageMaximumFileBytes,
            },
        };
        return BridgeOptionsRules.Validate(options);
    }

    private static void Protect(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void Dispose()
    {
        gate.Dispose();
        GC.SuppressFinalize(this);
    }
}

public sealed class BridgeConfigurationException(IReadOnlyList<string> errors)
    : Exception("Bridge configuration is invalid.")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}
