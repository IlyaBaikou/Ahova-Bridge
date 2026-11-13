using System.Security.Cryptography;

namespace Ahova.Bridge.Net;

/// <summary>
/// Reads untrusted HTTP response bodies without letting the peer decide how much memory Bridge
/// allocates. Callers must send with <see cref="HttpCompletionOption.ResponseHeadersRead"/>.
/// </summary>
internal static class BoundedHttpContent
{
    public sealed class LimitExceededException() : Exception("Response body exceeds its limit.");

    /// <summary>Buffers at most <paramref name="maximumBytes"/> bytes.</summary>
    public static async Task<byte[]> ReadBytesAsync(HttpContent content, long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximumBytes) throw new LimitExceededException();
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream(
            (int)Math.Min(content.Headers.ContentLength ?? 0, maximumBytes));
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximumBytes) throw new LimitExceededException();
            output.Write(buffer, 0, read);
        }
    }

    /// <summary>Hashes the body without buffering it; fails once the limit is passed.</summary>
    public static async Task<(long Length, string Sha256)> HashAsync(HttpContent content,
        long maximumBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximumBytes) throw new LimitExceededException();
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                return (total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
            total += read;
            if (total > maximumBytes) throw new LimitExceededException();
            hash.AppendData(buffer, 0, read);
        }
    }
}
