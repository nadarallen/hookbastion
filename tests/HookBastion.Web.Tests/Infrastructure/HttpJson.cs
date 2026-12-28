using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace HookBastion.Web.Tests.Infrastructure;

public static class HttpJson
{
    public static async Task<JsonNode> ReadNodeAsync(this HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;

    /// <summary>Asserts status, media type and problem <c>type</c> URI, and returns the body.</summary>
    public static async Task<JsonNode> AssertProblemAsync(this HttpResponseMessage response, HttpStatusCode status, string code)
    {
        string text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(status == response.StatusCode, $"Expected {(int)status} {code}, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        JsonNode body = JsonNode.Parse(text)!;
        Assert.Equal("https://hookbastion.dev/problems/" + code, (string?)body["type"]);
        Assert.False(string.IsNullOrEmpty((string?)body["traceId"]));
        return body;
    }
}
