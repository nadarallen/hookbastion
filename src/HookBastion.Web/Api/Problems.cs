using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace HookBastion.Web.Api;

/// <summary>
/// Configures RFC 9457 Problem Details responses with stable type URIs and trace identifiers.
/// </summary>
public static class Problems
{
    private const string ProblemTypePrefix = "https://hookbastion.dev/problems/";

    /// <summary>
    /// Populates the problem <c>type</c> URI and <c>traceId</c> extension on every problem response.
    /// </summary>
    public static void Configure(ProblemDetailsOptions options)
    {
        options.CustomizeProblemDetails = context =>
            Populate(context.ProblemDetails, context.HttpContext);
    }

    /// <summary>
    /// Creates an <see cref="IResult"/> that always writes <c>application/problem+json</c> regardless of the <c>Accept</c> header.
    /// </summary>
    public static IResult CreateProblemResult(
        HttpContext context,
        int statusCode,
        string? code = null,
        string? detail = null,
        IDictionary<string, string[]>? errors = null)
    {
        ProblemDetails problemDetails = new()
        {
            Status = statusCode,
            Type = code is null ? null : $"{ProblemTypePrefix}{code}",
            Detail = detail,
        };
        if (errors is not null)
        {
            problemDetails.Extensions["errors"] = errors;
        }

        Populate(problemDetails, context);
        return Results.Json(problemDetails, statusCode: statusCode, contentType: "application/problem+json");
    }

    private static void Populate(ProblemDetails problemDetails, HttpContext httpContext)
    {
        int statusCode = problemDetails.Status ?? httpContext.Response.StatusCode;
        string? existingType = problemDetails.Type;
        if (string.IsNullOrEmpty(existingType) ||
            !existingType.StartsWith(ProblemTypePrefix, StringComparison.Ordinal))
        {
            problemDetails.Type = $"{ProblemTypePrefix}{MapStatusCode(statusCode)}";
        }

        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            problemDetails.Detail = null;
        }

        problemDetails.Extensions["traceId"] =
            Activity.Current?.Id ?? httpContext.TraceIdentifier;
    }

    private static string MapStatusCode(int statusCode) => statusCode switch
    {
        StatusCodes.Status401Unauthorized => "unauthenticated",
        StatusCodes.Status403Forbidden => "forbidden",
        StatusCodes.Status404NotFound => "not-found",
        StatusCodes.Status413PayloadTooLarge => "payload-too-large",
        StatusCodes.Status415UnsupportedMediaType => "unsupported-media-type",
        StatusCodes.Status429TooManyRequests => "rate-limited",
        StatusCodes.Status500InternalServerError => "internal",
        >= 400 and < 500 => "validation-failed",
        _ => "internal"
    };
}
