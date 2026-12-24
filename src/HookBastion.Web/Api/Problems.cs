using System.Diagnostics;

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
        {
            int statusCode = context.ProblemDetails.Status ?? context.HttpContext.Response.StatusCode;
            context.ProblemDetails.Type = $"{ProblemTypePrefix}{statusCode}";
            context.ProblemDetails.Extensions["traceId"] =
                Activity.Current?.Id ?? context.HttpContext.TraceIdentifier;
        };
    }
}
