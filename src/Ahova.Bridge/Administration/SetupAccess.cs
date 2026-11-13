using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ahova.Bridge.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace Ahova.Bridge.Administration;

/// <summary>
/// The secret an operator must present before the local wizard hands out a session nonce.
/// It lives in the owner-only state directory, so only someone who can already read Bridge
/// state (the container logs, <c>ahova-bridge token</c>) can configure, pair or unpair.
/// A loopback Host header alone proves nothing: any local process, and any LAN client when the
/// port is published beyond loopback, can send one.
/// </summary>
public sealed partial class SetupAccessToken
{
    public const string FileName = "setup-token";
    public const string HeaderName = "X-Ahova-Setup-Token";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int Length = 24;
    private readonly byte[] expected;

    public SetupAccessToken(IOptions<BridgeOptions> options)
    {
        var path = Path.Combine(Path.GetFullPath(options.Value.StateDirectory), FileName);
        var value = TryRead(path);
        if (value is null)
        {
            value = new string(RandomNumberGenerator.GetItems<char>(Alphabet, Length));
            Persisted = TryWrite(path, value);
        }
        else
        {
            Persisted = true;
        }
        expected = Encoding.ASCII.GetBytes(value);
        Value = string.Join('-', value.Chunk(4).Select(group => new string(group)));
    }

    /// <summary>Grouped for reading aloud or typing; separators and case are ignored.</summary>
    public string Value { get; }

    /// <summary>False when the state directory is not writable and the token changes on restart.</summary>
    public bool Persisted { get; }

    public bool IsValid(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 64) return false;
        var normalized = Normalize(candidate);
        return normalized is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(normalized), expected);
    }

    private static string? Normalize(string candidate)
    {
        var value = Separators().Replace(candidate, string.Empty).ToUpperInvariant();
        return value.Length == Length && value.All(Alphabet.Contains) ? value : null;
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? Normalize(File.ReadAllText(path)) : null;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryWrite(string path, string value)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.incoming";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, value + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, true);
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException)
            { }
        }
    }

    [GeneratedRegex(@"[\s-]")]
    private static partial Regex Separators();
}

/// <summary>
/// Best-effort detection of a setup port that is reachable from other machines. Inside a
/// container, traffic from the host arrives from the default gateway; a client address that is
/// neither loopback, the gateway, nor one of our own addresses came through a port published
/// beyond 127.0.0.1. Docker Desktop and userland proxies hide the real client address, so
/// absence of this warning is not proof of a loopback-only binding.
/// </summary>
public sealed class SetupExposureMonitor(ILogger<SetupExposureMonitor> logger)
{
    private static readonly Action<ILogger, Exception?> Exposed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(11, "SetupReachedFromAnotherMachine"),
        "The Bridge setup port was reached from another machine. Publish port 7433 on 127.0.0.1 "
        + "only; the setup token is the only thing protecting configuration and pairing.");
    private readonly Lazy<HashSet<IPAddress>> local = new(LocalAddresses);
    private int exposed;

    public bool ExposedBeyondLoopback => Volatile.Read(ref exposed) == 1;

    public void Observe(IPAddress? remote)
    {
        if (remote is null) return;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (IPAddress.IsLoopback(remote) || local.Value.Contains(remote)) return;
        if (Interlocked.Exchange(ref exposed, 1) == 0) Exposed(logger, null);
    }

    private static HashSet<IPAddress> LocalAddresses()
    {
        var addresses = new HashSet<IPAddress>();
        try
        {
            foreach (var properties in NetworkInterface.GetAllNetworkInterfaces()
                .Select(item => item.GetIPProperties()))
            {
                foreach (var gateway in properties.GatewayAddresses)
                    addresses.Add(gateway.Address);
                foreach (var unicast in properties.UnicastAddresses)
                    addresses.Add(unicast.Address);
            }
        }
        catch (Exception exception) when (exception is NetworkInformationException
            or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            // Without interface information every non-loopback client is reported.
        }
        return addresses;
    }
}

/// <summary>
/// Response headers for the wizard. The page is one static document with a single inline script
/// and style block, so their hashes are computed from the served file instead of allowing
/// 'unsafe-inline'.
/// </summary>
public sealed partial class SetupSecurityHeaders
{
    private readonly string contentSecurityPolicy;

    public SetupSecurityHeaders(IWebHostEnvironment environment)
    {
        var html = Read(environment.WebRootFileProvider.GetFileInfo("index.html"));
        var scripts = string.Join(' ', InlineScript().Matches(html).Select(Hash));
        var styles = string.Join(' ', InlineStyle().Matches(html).Select(Hash));
        contentSecurityPolicy = string.Join("; ",
            "default-src 'none'",
            $"script-src {(scripts.Length == 0 ? "'none'" : scripts)}",
            $"style-src {(styles.Length == 0 ? "'none'" : styles)}",
            "img-src 'self'",
            "connect-src 'self'",
            "frame-ancestors 'none'",
            "base-uri 'none'",
            "form-action 'none'");
    }

    public void Apply(HttpResponse response)
    {
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers.ContentSecurityPolicy = contentSecurityPolicy;
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
    }

    private static string Read(IFileInfo file)
    {
        if (!file.Exists) return string.Empty;
        using var reader = new StreamReader(file.CreateReadStream(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Hash(Match match) => $"'sha256-{Convert.ToBase64String(
        SHA256.HashData(Encoding.UTF8.GetBytes(match.Groups[1].Value)))}'";

    [GeneratedRegex(@"<script>([\s\S]*?)</script>")]
    private static partial Regex InlineScript();

    [GeneratedRegex(@"<style>([\s\S]*?)</style>")]
    private static partial Regex InlineStyle();
}
