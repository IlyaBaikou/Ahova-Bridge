using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Ahova.Bridge.Configuration;
using Ahova.Bridge.Net;

namespace Ahova.Bridge.Capabilities.Storage;

internal sealed class RemoteStorageClient(HttpClient httpClient)
{
    public async Task<LocalStorageJobResult> ProcessAsync(string capability,
        LocalStorageJobRequest request, BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        var key = SafeKey(settings.StoragePrefix, request.RelativePath);
        return settings.StorageProvider switch
        {
            "webdav" => await ProcessWebDavAsync(capability, key, request, settings,
                cancellationToken),
            "s3" => await ProcessS3Async(capability, key, request, settings,
                cancellationToken),
            _ => throw new LocalStorageException("storage-provider-unsupported"),
        };
    }

    // The worker checks storage between two jobs. A server that accepts the connection and
    // never answers must not keep the family's other work waiting.
    internal static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(5);

    public async Task<bool> IsHealthyAsync(BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HealthTimeout);
        try
        {
            using var request = settings.StorageProvider == "webdav"
                ? WebDavRequest(new HttpMethod("PROPFIND"), WebDavUri(settings, string.Empty),
                    settings, null)
                : S3Request(HttpMethod.Head, S3Uri(settings, string.Empty), settings,
                    [], DateTimeOffset.UtcNow);
            if (settings.StorageProvider == "webdav")
                request.Headers.TryAddWithoutValidation("Depth", "0");
            using var response = await httpClient.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (settings.StorageProvider == "s3"
                && response.StatusCode == HttpStatusCode.Forbidden)
                return await CanReachPrefixAsync(settings, timeout.Token);
            return response.IsSuccessStatusCode
                || settings.StorageProvider == "webdav"
                    && response.StatusCode == HttpStatusCode.MultiStatus;
        }
        catch (Exception exception) when (exception is HttpRequestException
            or OperationCanceledException or UriFormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    // A key restricted to one folder may not inspect the bucket itself. Looking for an
    // object that is not there answers "not found" only when the key works in that folder.
    private async Task<bool> CanReachPrefixAsync(BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        using var request = S3Request(HttpMethod.Head, S3Uri(settings,
            SafeKey(settings.StoragePrefix, "ahova-bridge-health-check")), settings, [],
            DateTimeOffset.UtcNow);
        using var response = await httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
    }

    private async Task<LocalStorageJobResult> ProcessWebDavAsync(string capability,
        string key, LocalStorageJobRequest request, BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        var uri = WebDavUri(settings, key);
        return capability switch
        {
            "storage.stat" => await ReadRemoteAsync(uri, request.RelativePath, settings,
                false, cancellationToken),
            "storage.read" => await ReadRemoteAsync(uri, request.RelativePath, settings,
                true, cancellationToken),
            "storage.write" when !settings.StorageReadOnly => await WriteWebDavAsync(uri,
                key, request, settings, cancellationToken),
            "storage.delete" when !settings.StorageReadOnly => await DeleteWebDavAsync(uri,
                request.RelativePath, settings, cancellationToken),
            "storage.write" or "storage.delete" =>
                throw new LocalStorageException("storage-read-only"),
            _ => throw new LocalStorageException("storage-capability-unsupported"),
        };
    }

    private async Task<LocalStorageJobResult> ReadRemoteAsync(Uri uri, string relativePath,
        BridgeEditableSettings settings, bool includeContent,
        CancellationToken cancellationToken)
    {
        using var request = WebDavRequest(HttpMethod.Get, uri, settings, null);
        return await ReadBoundedAsync(request, relativePath, settings, includeContent,
            "webdav-read-failed", cancellationToken);
    }

    // stat and read share one bounded path. The job protocol requires a SHA-256 of the stored
    // bytes for both, which WebDAV PROPFIND and S3 HEAD cannot supply, so stat streams the
    // body through a hash without buffering it; read buffers at most the configured maximum.
    // Either way an oversized or lying server is cut off instead of filling memory.
    private async Task<LocalStorageJobResult> ReadBoundedAsync(HttpRequestMessage request,
        string relativePath, BridgeEditableSettings settings, bool includeContent,
        string failureCode, CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new(relativePath, 0, string.Empty, Missing: true);
        EnsureSuccess(response, failureCode);
        try
        {
            if (!includeContent)
            {
                var (length, checksum) = await BoundedHttpContent.HashAsync(response.Content,
                    settings.StorageMaximumFileBytes, cancellationToken);
                return new(relativePath, length, checksum);
            }
            var bytes = await BoundedHttpContent.ReadBytesAsync(response.Content,
                settings.StorageMaximumFileBytes, cancellationToken);
            return new(relativePath, bytes.LongLength, Sha256(bytes),
                Convert.ToBase64String(bytes));
        }
        catch (BoundedHttpContent.LimitExceededException exception)
        {
            throw new LocalStorageException("storage-file-too-large", exception);
        }
    }

    // A repeated job whose first answer was lost finds its own object. Only identical
    // stored bytes count as that earlier write; anything else is still a collision.
    private async Task<LocalStorageJobResult> SameStoredContentAsync(
        HttpRequestMessage existingRequest, string relativePath, byte[] bytes,
        BridgeEditableSettings settings, string failureCode,
        CancellationToken cancellationToken)
    {
        var existing = await ReadBoundedAsync(existingRequest, relativePath, settings, false,
            failureCode, cancellationToken);
        if (existing.Missing || existing.SizeBytes != bytes.LongLength
            || !string.Equals(existing.Sha256, Sha256(bytes), StringComparison.Ordinal))
            throw new LocalStorageException("storage-file-exists");
        return new(relativePath, bytes.LongLength, existing.Sha256);
    }

    private async Task<LocalStorageJobResult> WriteWebDavAsync(Uri uri, string key,
        LocalStorageJobRequest request, BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        var bytes = DecodeAndVerify(request, settings.StorageMaximumFileBytes);
        await EnsureWebDavFoldersAsync(settings, key, cancellationToken);
        using var message = WebDavRequest(HttpMethod.Put, uri, settings, bytes);
        if (!request.Overwrite) message.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            using var existing = WebDavRequest(HttpMethod.Get, uri, settings, null);
            return await SameStoredContentAsync(existing, request.RelativePath, bytes,
                settings, "webdav-read-failed", cancellationToken);
        }
        EnsureSuccess(response, "webdav-write-failed");
        return new(request.RelativePath, bytes.LongLength, Sha256(bytes));
    }

    private async Task EnsureWebDavFoldersAsync(BridgeEditableSettings settings, string key,
        CancellationToken cancellationToken)
    {
        var segments = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var count = 1; count < segments.Length; count++)
        {
            var folder = string.Join('/', segments.Take(count));
            using var request = WebDavRequest(new HttpMethod("MKCOL"),
                WebDavUri(settings, folder), settings, null);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode is not
                (HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict))
                EnsureSuccess(response, "webdav-folder-create-failed");
        }
    }

    private async Task<LocalStorageJobResult> DeleteWebDavAsync(Uri uri,
        string relativePath, BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        using var request = WebDavRequest(HttpMethod.Delete, uri, settings, null);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            EnsureSuccess(response, "webdav-delete-failed");
        using var verify = WebDavRequest(HttpMethod.Head, uri, settings, null);
        using var verified = await httpClient.SendAsync(verify, cancellationToken);
        if (verified.StatusCode != HttpStatusCode.NotFound)
            throw new LocalStorageException("storage-delete-unverified");
        return new(relativePath, 0, string.Empty, Missing: true);
    }

    private async Task<LocalStorageJobResult> ProcessS3Async(string capability, string key,
        LocalStorageJobRequest request, BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        return capability switch
        {
            "storage.stat" => await ReadS3Async(key, request.RelativePath, settings,
                false, cancellationToken),
            "storage.read" => await ReadS3Async(key, request.RelativePath, settings,
                true, cancellationToken),
            "storage.write" when !settings.StorageReadOnly => await WriteS3Async(key,
                request, settings, cancellationToken),
            "storage.delete" when !settings.StorageReadOnly => await DeleteS3Async(key,
                request.RelativePath, settings, cancellationToken),
            "storage.write" or "storage.delete" =>
                throw new LocalStorageException("storage-read-only"),
            _ => throw new LocalStorageException("storage-capability-unsupported"),
        };
    }

    private async Task<LocalStorageJobResult> ReadS3Async(string key, string relativePath,
        BridgeEditableSettings settings, bool includeContent,
        CancellationToken cancellationToken)
    {
        using var request = S3Request(HttpMethod.Get, S3Uri(settings, key), settings, [],
            DateTimeOffset.UtcNow);
        return await ReadBoundedAsync(request, relativePath, settings, includeContent,
            "s3-read-failed", cancellationToken);
    }

    private async Task<LocalStorageJobResult> WriteS3Async(string key,
        LocalStorageJobRequest request, BridgeEditableSettings settings,
        CancellationToken cancellationToken)
    {
        var bytes = DecodeAndVerify(request, settings.StorageMaximumFileBytes);
        using var message = S3Request(HttpMethod.Put, S3Uri(settings, key), settings, bytes,
            DateTimeOffset.UtcNow);
        if (!request.Overwrite) message.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            using var existing = S3Request(HttpMethod.Get, S3Uri(settings, key), settings, [],
                DateTimeOffset.UtcNow);
            return await SameStoredContentAsync(existing, request.RelativePath, bytes,
                settings, "s3-read-failed", cancellationToken);
        }
        EnsureSuccess(response, "s3-write-failed");
        return new(request.RelativePath, bytes.LongLength, Sha256(bytes));
    }

    private async Task<LocalStorageJobResult> DeleteS3Async(string key, string relativePath,
        BridgeEditableSettings settings, CancellationToken cancellationToken)
    {
        using var request = S3Request(HttpMethod.Delete, S3Uri(settings, key), settings, [],
            DateTimeOffset.UtcNow);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            EnsureSuccess(response, "s3-delete-failed");
        using var verify = S3Request(HttpMethod.Head, S3Uri(settings, key), settings, [],
            DateTimeOffset.UtcNow);
        using var verified = await httpClient.SendAsync(verify, cancellationToken);
        if (verified.StatusCode != HttpStatusCode.NotFound)
            throw new LocalStorageException("storage-delete-unverified");
        return new(relativePath, 0, string.Empty, Missing: true);
    }

    private static HttpRequestMessage WebDavRequest(HttpMethod method, Uri uri,
        BridgeEditableSettings settings, byte[]? bytes)
    {
        var request = new HttpRequestMessage(method, uri);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{settings.StorageUsername}:{settings.StoragePassword}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        if (bytes is not null) request.Content = new ByteArrayContent(bytes);
        return request;
    }

    private static HttpRequestMessage S3Request(HttpMethod method, Uri uri,
        BridgeEditableSettings settings, byte[] body, DateTimeOffset now)
    {
        var payloadHash = Sha256(body);
        var amzDate = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var canonicalHeaders = $"host:{uri.Authority}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonicalRequest = $"{method.Method}\n{uri.AbsolutePath}\n{uri.Query.TrimStart('?')}\n"
            + $"{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
        var scope = $"{date}/{settings.StorageRegion}/s3/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Sha256(Encoding.UTF8.GetBytes(canonicalRequest))}";
        var dateKey = Hmac(Encoding.UTF8.GetBytes($"AWS4{settings.StorageSecretKey}"), date);
        var regionKey = Hmac(dateKey, settings.StorageRegion);
        var serviceKey = Hmac(regionKey, "s3");
        var signingKey = Hmac(serviceKey, "aws4_request");
        var signature = Convert.ToHexString(HMACSHA256.HashData(signingKey,
            Encoding.UTF8.GetBytes(stringToSign))).ToLowerInvariant();
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={settings.StorageAccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
        if (method == HttpMethod.Put) request.Content = new ByteArrayContent(body);
        return request;
    }

    private static byte[] Hmac(byte[] key, string value) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    private static Uri WebDavUri(BridgeEditableSettings settings, string key) =>
        Combine(settings.StorageEndpoint, key);

    private static Uri S3Uri(BridgeEditableSettings settings, string key) =>
        Combine(settings.StorageEndpoint,
            string.Join('/', new[] { settings.StorageBucket, key }
                .Where(value => !string.IsNullOrWhiteSpace(value))));

    private static Uri Combine(string endpoint, string key)
    {
        var root = new Uri(endpoint.TrimEnd('/') + "/", UriKind.Absolute);
        var encoded = string.Join('/', key.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));
        return new Uri(root, encoded);
    }

    private static string SafeKey(string prefix, string relativePath)
    {
        if (!StoragePathRules.IsWellFormed(relativePath))
            throw new LocalStorageException("storage-path-invalid");
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."
                || segment.StartsWith(".ahova-bridge-", StringComparison.Ordinal)))
            throw new LocalStorageException("storage-path-invalid");
        return string.Join('/', new[] { prefix.Trim('/'), string.Join('/', segments) }
            .Where(value => value.Length > 0));
    }

    private static byte[] DecodeAndVerify(LocalStorageJobRequest request, long maximumBytes)
    {
        if (string.IsNullOrWhiteSpace(request.ContentBase64))
            throw new LocalStorageException("storage-content-required");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.ContentBase64); }
        catch (FormatException exception)
        { throw new LocalStorageException("storage-content-invalid", exception); }
        EnsureSize(bytes.LongLength, maximumBytes);
        var checksum = Sha256(bytes);
        if (!string.IsNullOrWhiteSpace(request.ExpectedSha256)
            && !string.Equals(checksum, request.ExpectedSha256.Trim(),
                StringComparison.OrdinalIgnoreCase))
            throw new LocalStorageException("storage-checksum-mismatch");
        return bytes;
    }

    private static void EnsureSize(long size, long maximum)
    {
        if (size > maximum) throw new LocalStorageException("storage-file-too-large");
    }

    private static void EnsureSuccess(HttpResponseMessage response, string fallback)
    {
        if (response.IsSuccessStatusCode) return;
        throw new LocalStorageException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "storage-access-denied",
            HttpStatusCode.InsufficientStorage => "storage-quota-exceeded",
            HttpStatusCode.TooManyRequests => "storage-rate-limited",
            _ => fallback,
        });
    }

    private static string Sha256(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
