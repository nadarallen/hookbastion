using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace HookBastion.Core.Ssrf;

/// <summary>
/// Represents the result of validating a webhook destination URL against the SSRF URL policy.
/// </summary>
/// <param name="Ok">Whether the URL is valid and permitted by policy.</param>
/// <param name="ErrorCode">Either <c>invalid-url</c> or <c>ssrf-blocked</c> when <paramref name="Ok"/> is <c>false</c>.</param>
/// <param name="Reason">Short, stable reason code that never contains the URL itself.</param>
/// <param name="Uri">The parsed absolute <see cref="System.Uri"/> when <paramref name="Ok"/> is <c>true</c>.</param>
public readonly record struct SsrfUrlResult(bool Ok, string? ErrorCode, string? Reason, Uri? Uri)
{
    /// <summary>Creates a successful URL validation result.</summary>
    public static SsrfUrlResult Success(Uri uri) => new(true, null, null, uri);

    /// <summary>Creates a failure result for a malformed or disallowed URL shape.</summary>
    public static SsrfUrlResult InvalidUrl(string reason) => new(false, "invalid-url", reason, null);

    /// <summary>Creates a failure result for a URL targeting a blocked host or address.</summary>
    public static SsrfUrlResult SsrfBlocked(string reason) => new(false, "ssrf-blocked", reason, null);
}

/// <summary>
/// Validates webhook destination URLs before DNS resolution or HTTP connection,
/// inspecting the raw authority before <see cref="Uri"/> normalisation can hide ambiguous hosts.
/// </summary>
public sealed class UrlPolicy
{
    private const int MaxUrlLength = 2048;
    private static readonly IdnMapping Idn = new();

    private readonly SsrfOptions _options;
    private readonly IpPolicy _ipPolicy;

    /// <summary>
    /// Initializes a new instance of the <see cref="UrlPolicy"/> class.
    /// </summary>
    /// <param name="options">SSRF configuration options.</param>
    /// <param name="ipPolicy">IP address policy used for IP-literal hosts.</param>
    public UrlPolicy(SsrfOptions options, IpPolicy ipPolicy)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ipPolicy);
        _options = options;
        _ipPolicy = ipPolicy;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UrlPolicy"/> class using a new <see cref="IpPolicy"/>.
    /// </summary>
    /// <param name="options">SSRF configuration options.</param>
    public UrlPolicy(SsrfOptions options)
        : this(options, new IpPolicy(options))
    {
    }

    /// <summary>
    /// Validates a raw URL string against SEC-001 rules.
    /// </summary>
    /// <param name="url">The untrusted URL string.</param>
    /// <returns>The validation result.</returns>
    public SsrfUrlResult Check(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return SsrfUrlResult.InvalidUrl("url-empty");
        }

        if (url.Length > MaxUrlLength)
        {
            return SsrfUrlResult.InvalidUrl("url-too-long");
        }

        if (ContainsDisallowedCharacters(url))
        {
            return SsrfUrlResult.InvalidUrl("url-invalid-chars");
        }

        int schemeSeparator = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator <= 0)
        {
            return SsrfUrlResult.InvalidUrl("url-not-absolute");
        }

        string scheme = url[..schemeSeparator].ToLowerInvariant();
        if (scheme != "https" && !(scheme == "http" && _options.AllowHttp))
        {
            return SsrfUrlResult.InvalidUrl("scheme-not-allowed");
        }

        if (url.Contains('#', StringComparison.Ordinal))
        {
            return SsrfUrlResult.InvalidUrl("fragment-not-allowed");
        }

        string authority = ExtractAuthority(url, schemeSeparator + 3);
        if (authority.Length == 0)
        {
            return SsrfUrlResult.InvalidUrl("host-missing");
        }

        if (authority.Contains('@', StringComparison.Ordinal))
        {
            return SsrfUrlResult.InvalidUrl("userinfo-not-allowed");
        }

        if (!TrySplitHostAndPort(authority, out string rawHost, out string? rawPort))
        {
            return SsrfUrlResult.InvalidUrl("host-invalid");
        }

        if (!TryValidatePort(scheme, rawPort, out string? portReason))
        {
            return SsrfUrlResult.InvalidUrl(portReason!);
        }

        if (rawHost.Contains('%', StringComparison.Ordinal))
        {
            return SsrfUrlResult.InvalidUrl("host-percent-encoded");
        }

        SsrfUrlResult hostResult = rawHost.StartsWith('[')
            ? ValidateIpv6Literal(rawHost)
            : ValidateHostOrIpv4(rawHost);

        if (!hostResult.Ok)
        {
            return hostResult;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri))
        {
            return SsrfUrlResult.InvalidUrl("url-invalid");
        }

        return SsrfUrlResult.Success(parsedUri);
    }

    /// <summary>
    /// Validates a <see cref="Uri"/> using its <see cref="Uri.OriginalString"/> so redirect hops
    /// receive the same raw-host checks as initial registration.
    /// </summary>
    /// <param name="uri">The URI to validate.</param>
    /// <returns>The validation result.</returns>
    public SsrfUrlResult Check(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return Check(uri.OriginalString);
    }

    private static bool ContainsDisallowedCharacters(string url)
    {
        foreach (char c in url)
        {
            if (c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractAuthority(string url, int authorityStart)
    {
        int end = url.IndexOfAny(['/', '?', '#'], authorityStart);
        return end < 0 ? url[authorityStart..] : url[authorityStart..end];
    }

    private static bool TrySplitHostAndPort(string authority, out string host, out string? port)
    {
        host = string.Empty;
        port = null;

        if (authority.StartsWith('['))
        {
            int closeBracket = authority.IndexOf(']');
            if (closeBracket <= 1)
            {
                return false;
            }

            host = authority[..(closeBracket + 1)];
            if (closeBracket == authority.Length - 1)
            {
                return true;
            }

            if (authority[closeBracket + 1] != ':')
            {
                return false;
            }

            port = authority[(closeBracket + 2)..];
            return port.Length > 0;
        }

        if (authority.Contains(']', StringComparison.Ordinal))
        {
            return false;
        }

        int colon = authority.IndexOf(':');
        if (colon < 0)
        {
            host = authority;
            return host.Length > 0;
        }

        if (authority.IndexOf(':', colon + 1) >= 0)
        {
            return false;
        }

        host = authority[..colon];
        port = authority[(colon + 1)..];
        return host.Length > 0 && port.Length > 0;
    }

    private bool TryValidatePort(string scheme, string? rawPort, out string? reason)
    {
        int port;
        if (rawPort is null)
        {
            port = scheme == "https" ? 443 : 80;
        }
        else
        {
            if (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port < 1
                || port > 65535)
            {
                reason = "port-invalid";
                return false;
            }
        }

        foreach (int allowed in _options.AllowedPorts)
        {
            if (allowed == port)
            {
                reason = null;
                return true;
            }
        }

        reason = "port-not-allowed";
        return false;
    }

    private SsrfUrlResult ValidateIpv6Literal(string rawHost)
    {
        string inner = rawHost[1..^1];
        if (!IPAddress.TryParse(inner, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return SsrfUrlResult.InvalidUrl("host-invalid");
        }

        SsrfDecision decision = _ipPolicy.Evaluate(ip);
        return decision.Allowed
            ? SsrfUrlResult.Success(new Uri("https://placeholder.invalid"))
            : SsrfUrlResult.SsrfBlocked(decision.Reason);
    }

    private SsrfUrlResult ValidateHostOrIpv4(string rawHost)
    {
        if (rawHost.EndsWith("..", StringComparison.Ordinal))
        {
            return SsrfUrlResult.InvalidUrl("host-invalid");
        }

        string host = rawHost.ToLowerInvariant();
        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        if (host.Length == 0)
        {
            return SsrfUrlResult.InvalidUrl("host-missing");
        }

        string asciiHost;
        try
        {
            asciiHost = Idn.GetAscii(host).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return SsrfUrlResult.InvalidUrl("host-invalid");
        }

        if (asciiHost == "localhost" || asciiHost.EndsWith(".localhost", StringComparison.Ordinal))
        {
            return SsrfUrlResult.SsrfBlocked("localhost-blocked");
        }

        if (IsStrictDottedQuad(asciiHost, out IPAddress? ipv4))
        {
            SsrfDecision decision = _ipPolicy.Evaluate(ipv4!);
            return decision.Allowed
                ? SsrfUrlResult.Success(new Uri("https://placeholder.invalid"))
                : SsrfUrlResult.SsrfBlocked(decision.Reason);
        }

        if (IsAmbiguousNumericHost(asciiHost))
        {
            return SsrfUrlResult.SsrfBlocked("ambiguous-numeric-host");
        }

        return SsrfUrlResult.Success(new Uri("https://placeholder.invalid"));
    }

    private static bool IsStrictDottedQuad(string host, out IPAddress? address)
    {
        address = null;
        string[] parts = host.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        foreach (string part in parts)
        {
            if (part.Length == 0 || part.Length > 3)
            {
                return false;
            }

            if (part.Length > 1 && part[0] == '0')
            {
                return false;
            }

            foreach (char c in part)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }
            }

            if (!byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }

        return IPAddress.TryParse(host, out address) && address.AddressFamily == AddressFamily.InterNetwork;
    }

    private static bool IsAmbiguousNumericHost(string host)
    {
        if (host.StartsWith("0x", StringComparison.Ordinal))
        {
            return true;
        }

        bool allDigitsOrDots = true;
        foreach (char c in host)
        {
            if ((c < '0' || c > '9') && c != '.')
            {
                allDigitsOrDots = false;
                break;
            }
        }

        if (allDigitsOrDots)
        {
            return true;
        }

        foreach (string label in host.Split('.'))
        {
            if (label.Length > 1 && label[0] == '0' && label[1] >= '0' && label[1] <= '9')
            {
                return true;
            }
        }

        return false;
    }
}
