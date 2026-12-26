using HookBastion.Core.Ssrf;

namespace HookBastion.Core.Delivery;

/// <summary>
/// Classifies the outcome of a webhook delivery attempt and determines whether it is retryable.
/// </summary>
public static class AttemptClassifier
{
    /// <summary>
    /// Classifies an attempt from its HTTP status code or thrown exception.
    /// Real shutdown cancellation must be filtered by the caller before calling this method.
    /// </summary>
    /// <param name="httpStatus">The HTTP status code received, if any.</param>
    /// <param name="error">The exception thrown during the attempt, if any.</param>
    /// <returns>The classified <see cref="AttemptOutcome"/> and whether the attempt should be retried.</returns>
    public static (AttemptOutcome Outcome, bool Retryable) Classify(int? httpStatus, Exception? error)
    {
        if (httpStatus is null && error is null)
        {
            throw new ArgumentException("Either httpStatus or error must be provided.");
        }

        if (error is not null)
        {
            return ClassifyException(error);
        }

        int status = httpStatus!.Value;

        if (status is >= 200 and <= 299)
        {
            return (AttemptOutcome.Success, false);
        }

        if (status is >= 300 and <= 399)
        {
            return (AttemptOutcome.RedirectRejected, false);
        }

        if (status is 408 or 429 or (>= 500 and <= 599))
        {
            return (AttemptOutcome.HttpError, true);
        }

        return (AttemptOutcome.HttpError, false);
    }

    private static (AttemptOutcome Outcome, bool Retryable) ClassifyException(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SsrfBlockedException)
            {
                return (AttemptOutcome.SsrfBlocked, false);
            }

            if (current is TaskCanceledException or TimeoutException)
            {
                return (AttemptOutcome.Timeout, true);
            }
        }

        return (AttemptOutcome.NetworkError, true);
    }
}
