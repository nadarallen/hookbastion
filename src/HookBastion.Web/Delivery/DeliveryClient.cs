using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using HookBastion.Core.Delivery;
using HookBastion.Core.Signing;
using HookBastion.Core.Ssrf;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Result of a single webhook delivery attempt produced by <see cref="DeliveryClient"/>.
/// </summary>
public sealed record DeliveryAttemptResult(
    AttemptOutcome Outcome,
    bool Retryable,
    int? HttpStatus,
    string TargetHost,
    int TargetPort,
    string? ResolvedIp,
    int RedirectHops,
    int DurationMs,
    string? ResponseSnippet,
    string? Error,
    string? RetryAfterHeader,
    string? SsrfReason);

/// <summary>
/// Sends signed webhook HTTP POST requests with SSRF-pinned connections, manual redirect
/// validation, response size caps, and sanitised attempt diagnostics.
/// </summary>
public sealed class DeliveryClient(
    IHttpClientFactory httpClientFactory,
    UrlPolicy urlPolicy,
    SsrfOptions ssrfOptions,
    DeliveryOptions deliveryOptions,
    TimeProvider timeProvider,
    ILogger<DeliveryClient> logger)
{
    /// <summary>
    /// Named <see cref="HttpClient"/> configured with <see cref="PinnedConnectionFactory"/>.
    /// </summary>
    public const string HttpClientName = "HookBastionDelivery";

    private const int MaxBodyReadBytes = 4096;
    private const int MaxSnippetUtf8Bytes = 1024;

    private static readonly string UserAgentValue =
        $"hookbastion/{typeof(DeliveryClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";

    private static readonly Action<ILogger, string, int, AttemptOutcome, int?, Exception?> LogAttemptCompleted =
        LoggerMessage.Define<string, int, AttemptOutcome, int?>(
            LogLevel.Information,
            new EventId(100, "DeliveryAttemptCompleted"),
            "Webhook delivery attempt to {TargetHost}:{TargetPort} finished with {Outcome} (status {HttpStatus}).");

    /// <summary>
    /// Signs and sends a webhook payload to <paramref name="endpointUrl"/>, following at most
    /// <see cref="SsrfOptions.MaxRedirects"/> 307/308 redirects.
    /// </summary>
    public async Task<DeliveryAttemptResult> SendAsync(
        string endpointUrl,
        byte[] secretBytes,
        string messageId,
        byte[] bodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(secretBytes);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        ArgumentNullException.ThrowIfNull(bodyBytes);

        long timestamp = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        string signature = WebhookSigner.Sign(secretBytes, messageId, timestamp, bodyBytes);

        Stopwatch stopwatch = Stopwatch.StartNew();
        using CancellationTokenSource timeoutCts = new(deliveryOptions.AttemptTimeout);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        CancellationToken attemptCt = linkedCts.Token;

        string currentUrl = endpointUrl;
        string targetHost = string.Empty;
        int targetPort = 0;
        string? resolvedIp = null;
        int hops = 0;

        try
        {
            HttpClient client = httpClientFactory.CreateClient(HttpClientName);

            for (hops = 0; hops <= ssrfOptions.MaxRedirects; hops++)
            {
                SsrfUrlResult urlDecision = urlPolicy.Check(currentUrl);
                if (!urlDecision.Ok)
                {
                    (targetHost, targetPort) = TryExtractHostPort(currentUrl, targetHost, targetPort);
                    return Complete(
                        AttemptOutcome.SsrfBlocked,
                        retryable: false,
                        httpStatus: null,
                        targetHost,
                        targetPort,
                        resolvedIp,
                        hops,
                        stopwatch,
                        responseSnippet: null,
                        error: $"Request blocked by SSRF policy ({urlDecision.Reason}).",
                        retryAfterHeader: null,
                        ssrfReason: urlDecision.Reason);
                }

                Uri uri = urlDecision.Uri!;
                targetHost = uri.DnsSafeHost;
                targetPort = uri.Port;
                resolvedIp = null;

                using HttpRequestMessage request = BuildRequest(uri, messageId, timestamp, signature, bodyBytes);
                using HttpResponseMessage response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    attemptCt);

                if (request.Options.TryGetValue(PinnedConnectionFactory.ResolvedIpOptionKey, out IPAddress? ip))
                {
                    resolvedIp = ip.ToString();
                }

                int status = (int)response.StatusCode;

                if (status is 307 or 308)
                {
                    if (hops == ssrfOptions.MaxRedirects)
                    {
                        return Complete(
                            AttemptOutcome.RedirectRejected,
                            retryable: false,
                            httpStatus: status,
                            targetHost,
                            targetPort,
                            resolvedIp,
                            hops,
                            stopwatch,
                            responseSnippet: null,
                            error: "Maximum redirect hops exceeded.",
                            retryAfterHeader: null,
                            ssrfReason: null);
                    }

                    Uri? location = response.Headers.Location;
                    if (location is null)
                    {
                        return Complete(
                            AttemptOutcome.RedirectRejected,
                            retryable: false,
                            httpStatus: status,
                            targetHost,
                            targetPort,
                            resolvedIp,
                            hops,
                            stopwatch,
                            responseSnippet: null,
                            error: "Redirect response missing Location header.",
                            retryAfterHeader: null,
                            ssrfReason: null);
                    }

                    try
                    {
                        currentUrl = ResolveRedirect(uri, location.OriginalString);
                    }
                    catch (UriFormatException)
                    {
                        return Complete(
                            AttemptOutcome.RedirectRejected,
                            retryable: false,
                            httpStatus: status,
                            targetHost,
                            targetPort,
                            resolvedIp,
                            hops,
                            stopwatch,
                            responseSnippet: null,
                            error: "Redirect Location header is invalid.",
                            retryAfterHeader: null,
                            ssrfReason: null);
                    }

                    continue;
                }

                (AttemptOutcome outcome, bool retryable) = AttemptClassifier.Classify(status, null);
                string? retryAfter = response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values)
                    ? values.FirstOrDefault()
                    : null;

                string? snippet = await ReadSnippetSafeAsync(response.Content, attemptCt);
                string? error = outcome == AttemptOutcome.Success ? null : $"Subscriber returned HTTP {status}.";

                return Complete(
                    outcome,
                    retryable,
                    status,
                    targetHost,
                    targetPort,
                    resolvedIp,
                    hops,
                    stopwatch,
                    snippet,
                    error,
                    retryAfter,
                    ssrfReason: null);
            }

            return Complete(
                AttemptOutcome.RedirectRejected,
                retryable: false,
                httpStatus: null,
                targetHost,
                targetPort,
                resolvedIp,
                hops,
                stopwatch,
                responseSnippet: null,
                error: "Maximum redirect hops exceeded.",
                retryAfterHeader: null,
                ssrfReason: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Complete(
                AttemptOutcome.Timeout,
                retryable: true,
                httpStatus: null,
                targetHost,
                targetPort,
                resolvedIp,
                hops,
                stopwatch,
                responseSnippet: null,
                error: "Delivery attempt timed out.",
                retryAfterHeader: null,
                ssrfReason: null);
        }
        catch (Exception ex)
        {
            (AttemptOutcome outcome, bool retryable) = AttemptClassifier.Classify(null, ex);
            string? ssrfReason = FindSsrfReason(ex);
            string error = FormatSafeError(outcome, ex, ssrfReason);

            return Complete(
                outcome,
                retryable,
                httpStatus: null,
                targetHost,
                targetPort,
                resolvedIp,
                hops,
                stopwatch,
                responseSnippet: null,
                error,
                retryAfterHeader: null,
                ssrfReason);
        }
    }

    private DeliveryAttemptResult Complete(
        AttemptOutcome outcome,
        bool retryable,
        int? httpStatus,
        string targetHost,
        int targetPort,
        string? resolvedIp,
        int redirectHops,
        Stopwatch stopwatch,
        string? responseSnippet,
        string? error,
        string? retryAfterHeader,
        string? ssrfReason)
    {
        LogAttemptCompleted(logger, targetHost, targetPort, outcome, httpStatus, null);
        return new DeliveryAttemptResult(
            outcome,
            retryable,
            httpStatus,
            targetHost,
            targetPort,
            resolvedIp,
            redirectHops,
            (int)stopwatch.ElapsedMilliseconds,
            responseSnippet,
            error,
            retryAfterHeader,
            ssrfReason);
    }

    private static HttpRequestMessage BuildRequest(
        Uri uri,
        string messageId,
        long timestamp,
        string signature,
        byte[] bodyBytes)
    {
        HttpRequestMessage request = new(HttpMethod.Post, uri);
        // A pooled connection would skip ConnectCallback, so the address would not be checked again and resolvedIp would be missing.
        request.Headers.ConnectionClose = true;
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);
        request.Headers.TryAddWithoutValidation("webhook-id", messageId);
        request.Headers.TryAddWithoutValidation("webhook-timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("webhook-signature", signature);
        request.Content = new ByteArrayContent(bodyBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return request;
    }

    private static async Task<string?> ReadSnippetSafeAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            await using Stream stream = await content.ReadAsStreamAsync(ct);
            byte[] buffer = new byte[MaxBodyReadBytes];
            int totalRead = 0;

            while (totalRead < MaxBodyReadBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(totalRead, MaxBodyReadBytes - totalRead), ct);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead == 0)
            {
                return null;
            }

            return SanitiseSnippet(buffer.AsSpan(0, totalRead));
        }
        catch
        {
            return null;
        }
    }

    private static string SanitiseSnippet(ReadOnlySpan<byte> rawBytes)
    {
        string decoded = Encoding.UTF8.GetString(rawBytes);
        StringBuilder sb = new(decoded.Length);

        foreach (Rune rune in decoded.EnumerateRunes())
        {
            int val = rune.Value;
            if (val < 0x20
                || val == 0x7F
                || (val >= 0x80 && val <= 0x9F)
                || val == 0x061C
                || val == 0x200E
                || val == 0x200F
                || (val >= 0x202A && val <= 0x202E)
                || (val >= 0x2066 && val <= 0x2069))
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(rune);
            }
        }

        string sanitised = sb.ToString();
        if (Encoding.UTF8.GetByteCount(sanitised) <= MaxSnippetUtf8Bytes)
        {
            return sanitised;
        }

        int byteCount = 0;
        int charLength = 0;
        foreach (Rune rune in sanitised.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (byteCount + runeBytes > MaxSnippetUtf8Bytes)
            {
                break;
            }

            byteCount += runeBytes;
            charLength += rune.Utf16SequenceLength;
        }

        return sanitised[..charLength];
    }

    /// <summary>
    /// Keeps the host exactly as the receiver wrote it: <see cref="Uri.AbsoluteUri"/> would turn
    /// <c>0x5db8d822</c> into a plain address before <see cref="UrlPolicy"/> can refuse it.
    /// </summary>
    private static string ResolveRedirect(Uri current, string location)
    {
        if (location.StartsWith("//", StringComparison.Ordinal))
        {
            return $"{current.Scheme}:{location}";
        }

        bool hasOwnHost = location.Contains('\\', StringComparison.Ordinal)
            || (location.Length > 0 && location[0] != '/' && Uri.TryCreate(location, UriKind.Absolute, out _));
        return hasOwnHost ? location : new Uri(current, location).AbsoluteUri;
    }

    private static (string Host, int Port) TryExtractHostPort(string url, string fallbackHost, int fallbackPort)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return (uri.DnsSafeHost, uri.Port);
        }

        return (fallbackHost, fallbackPort);
    }

    private static string? FindSsrfReason(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SsrfBlockedException ssrf)
            {
                return ssrf.Reason;
            }
        }

        return null;
    }

    private static string FormatSafeError(AttemptOutcome outcome, Exception ex, string? ssrfReason)
    {
        if (outcome == AttemptOutcome.SsrfBlocked)
        {
            return ssrfReason is not null
                ? $"Request blocked by SSRF policy ({ssrfReason})."
                : "Request blocked by SSRF policy.";
        }

        if (outcome == AttemptOutcome.Timeout)
        {
            return "Delivery attempt timed out.";
        }

        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SocketException socketEx)
            {
                return $"Network error ({socketEx.SocketErrorCode}).";
            }
        }

        return "Network error during delivery.";
    }
}
