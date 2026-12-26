using System.Net.Sockets;
using HookBastion.Core.Delivery;
using HookBastion.Core.Ssrf;
using Xunit;

namespace HookBastion.Core.Tests.Delivery;

public sealed class AttemptClassifierTests
{
    public static TheoryData<int?, Exception?, AttemptOutcome, bool> ClassificationCases() => new()
    {
        { 200, null, AttemptOutcome.Success, false },
        { 204, null, AttemptOutcome.Success, false },
        { 302, null, AttemptOutcome.RedirectRejected, false },
        { 307, null, AttemptOutcome.RedirectRejected, false },
        { 400, null, AttemptOutcome.HttpError, false },
        { 401, null, AttemptOutcome.HttpError, false },
        { 404, null, AttemptOutcome.HttpError, false },
        { 408, null, AttemptOutcome.HttpError, true },
        { 410, null, AttemptOutcome.HttpError, false },
        { 429, null, AttemptOutcome.HttpError, true },
        { 500, null, AttemptOutcome.HttpError, true },
        { 503, null, AttemptOutcome.HttpError, true },
        { 100, null, AttemptOutcome.HttpError, false },
        { null, new TaskCanceledException("Request timed out"), AttemptOutcome.Timeout, true },
        { null, new HttpRequestException("Timed out", new TimeoutException()), AttemptOutcome.Timeout, true },
        { null, new HttpRequestException("Refused", new SocketException((int)SocketError.ConnectionRefused)), AttemptOutcome.NetworkError, true },
        { null, new SsrfBlockedException("ipv4-loopback"), AttemptOutcome.SsrfBlocked, false },
        { null, new HttpRequestException("Connect blocked", new SsrfBlockedException("metadata")), AttemptOutcome.SsrfBlocked, false },
        { null, new InvalidOperationException("Unexpected"), AttemptOutcome.NetworkError, true },
    };

    [Theory]
    [MemberData(nameof(ClassificationCases))]
    public void Classify_AllOutcomes_MatchesPolicy(
        int? httpStatus,
        Exception? error,
        AttemptOutcome expectedOutcome,
        bool expectedRetryable)
    {
        (AttemptOutcome outcome, bool retryable) = AttemptClassifier.Classify(httpStatus, error);

        Assert.Equal(expectedOutcome, outcome);
        Assert.Equal(expectedRetryable, retryable);
    }

    [Fact]
    public void Classify_NullStatusAndNullError_Throws()
    {
        Assert.Throws<ArgumentException>(() => AttemptClassifier.Classify(null, null));
    }
}
