using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using HookBastion.Web.Application;
using HookBastion.Web.Auth;
using Microsoft.Extensions.Primitives;

namespace HookBastion.Web.Api;

/// <summary>
/// Minimal API routes for publishing webhook messages under <c>/api/v1/messages</c>.
/// </summary>
public static partial class MessagesApi
{
    private const int MaxBodyBytes = 256 * 1024;
    private const int MaxEventTypeLength = 100;
    private const int MaxPayloadDepth = 64;
    private const int MaxIdempotencyKeyLength = 255;

    [GeneratedRegex(@"^[a-z0-9]+([._-][a-z0-9]+)*\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex EventTypeRegex();

    /// <summary>
    /// Maps the <c>/api/v1/messages</c> endpoints.
    /// </summary>
    public static RouteGroupBuilder MapMessageRoutes(this RouteGroupBuilder apiGroup)
    {
        RouteGroupBuilder group = apiGroup.MapGroup("/messages");

        group.MapPost("/", PublishAsync)
            .RequireAuthorization(ScopePolicies.Publish)
            .RequireRateLimiting(RateLimiting.Publish)
            .Produces<PublishResultResponse>(StatusCodes.Status202Accepted)
            .Produces<PublishResultResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(ScopePolicies.Admin)
            .RequireRateLimiting(RateLimiting.Admin)
            .Produces<MessageResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> GetAsync(
        HttpContext context,
        Guid id,
        DeliveryQueries queries,
        CancellationToken ct)
    {
        MessageResponse? message = await queries.GetMessageAsync(id, ct);
        return message is null
            ? Problems.CreateProblemResult(context, StatusCodes.Status404NotFound, "not-found")
            : Results.Ok(message);
    }

    private static async Task<IResult> PublishAsync(
        HttpContext context,
        PublishService service,
        CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out MediaTypeHeaderValue? mediaType) ||
            !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return Problems.CreateProblemResult(context, StatusCodes.Status415UnsupportedMediaType, "unsupported-media-type");
        }

        (string? idempotencyKey, IResult? keyError) = ValidateIdempotencyKey(context);
        if (keyError is not null)
        {
            return keyError;
        }

        (byte[]? rawBody, IResult? readError) = await ReadRawBodyAsync(context, ct);
        if (readError is not null || rawBody is null)
        {
            return readError!;
        }

        JsonDocument? doc;
        try
        {
            doc = JsonDocument.Parse(
                rawBody,
                new JsonDocumentOptions
                {
                    MaxDepth = MaxPayloadDepth + 1,
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                });
        }
        catch (JsonException)
        {
            return Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload");
            }

            (string? eventType, JsonElement payload, IResult? parseError) = ParsePublishBody(context, doc.RootElement);
            if (parseError is not null || eventType is null)
            {
                return parseError!;
            }

            string? keyIdRaw = context.User.FindFirstValue(ApiKeyAuthenticationHandler.KeyUidClaim);
            if (!Guid.TryParse(keyIdRaw, out Guid apiKeyId))
            {
                return Problems.CreateProblemResult(context, StatusCodes.Status401Unauthorized, "unauthenticated");
            }

            EndpointService.ServiceResult<PublishResultResponse> result = await service.PublishAsync(
                apiKeyId,
                idempotencyKey,
                rawBody,
                eventType,
                payload,
                ct);

            if (!result.IsSuccess)
            {
                return Problems.CreateProblemResult(
                    context,
                    result.StatusCode,
                    result.ErrorCode,
                    result.Detail,
                    result.Errors);
            }

            return result.StatusCode == StatusCodes.Status200OK
                ? Results.Ok(result.Value)
                : Results.Json(result.Value, statusCode: StatusCodes.Status202Accepted);
        }
    }

    private static (string? Key, IResult? Error) ValidateIdempotencyKey(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out StringValues values))
        {
            return (null, null);
        }

        if (values.Count != 1)
        {
            return (null, Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["idempotencyKey"] = ["Idempotency-Key must be a single header."],
                }));
        }

        string? key = values[0];
        if (string.IsNullOrEmpty(key) || key.Length > MaxIdempotencyKeyLength || !IsPrintableAscii(key))
        {
            return (null, Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["idempotencyKey"] = ["Idempotency-Key must be 1 to 255 printable ASCII characters."],
                }));
        }

        return (key, null);
    }

    private static bool IsPrintableAscii(string value)
    {
        foreach (char c in value)
        {
            if (c is < '\x20' or > '\x7E')
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<(byte[]? Body, IResult? Error)> ReadRawBodyAsync(
        HttpContext context,
        CancellationToken ct)
    {
        if (context.Request.ContentLength is > MaxBodyBytes)
        {
            return (null, Problems.CreateProblemResult(context, StatusCodes.Status413PayloadTooLarge, "payload-too-large"));
        }

        ArrayBufferWriter<byte> buffer = new();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int totalRead = 0;
            while (true)
            {
                int remaining = MaxBodyBytes + 1 - totalRead;
                int toRead = Math.Min(chunk.Length, remaining);
                int read = await context.Request.Body.ReadAsync(chunk.AsMemory(0, toRead), ct);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxBodyBytes)
                {
                    return (null, Problems.CreateProblemResult(context, StatusCodes.Status413PayloadTooLarge, "payload-too-large"));
                }

                buffer.Write(chunk.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        if (buffer.WrittenCount == 0 || !Utf8.IsValid(buffer.WrittenSpan))
        {
            return (null, Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload"));
        }

        return (buffer.WrittenSpan.ToArray(), null);
    }

    private static (string? EventType, JsonElement Payload, IResult? Error) ParsePublishBody(
        HttpContext context,
        JsonElement root)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        string? eventType = null;
        bool hasEventType = false;
        JsonElement payload = default;
        bool hasPayload = false;

        try
        {
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!seen.Add(prop.Name))
                {
                    return (null, default, Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload"));
                }

                switch (prop.Name)
                {
                    case "eventType":
                        hasEventType = true;
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            errors["eventType"] = ["eventType must be a string."];
                        }
                        else
                        {
                            eventType = prop.Value.GetString();
                        }

                        break;

                    case "payload":
                        hasPayload = true;
                        if (prop.Value.ValueKind != JsonValueKind.Object)
                        {
                            return (null, default, Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload"));
                        }

                        if (ExceedsDepth(prop.Value, MaxPayloadDepth))
                        {
                            return (null, default, Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload"));
                        }

                        payload = prop.Value;
                        break;

                    default:
                        errors[prop.Name] = ["Unknown field."];
                        break;
                }
            }
        }
        catch (InvalidOperationException)
        {
            return (null, default, Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload"));
        }

        if (!hasEventType)
        {
            errors["eventType"] = ["eventType is required."];
        }
        else if (eventType is not null && !IsValidPublishEventType(eventType))
        {
            errors["eventType"] = ["eventType must be 1 to 100 characters matching ^[a-z0-9]+([._-][a-z0-9]+)* and must not start with 'hookbastion.'."];
        }

        if (!hasPayload)
        {
            errors["payload"] = ["payload is required."];
        }

        if (errors.Count > 0)
        {
            return (null, default, Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: errors));
        }

        return (eventType, payload, null);
    }

    private static bool IsValidPublishEventType(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxEventTypeLength)
        {
            return false;
        }

        if (value.StartsWith("hookbastion.", StringComparison.Ordinal))
        {
            return false;
        }

        return EventTypeRegex().IsMatch(value);
    }

    private static bool ExceedsDepth(JsonElement element, int maxDepth)
    {
        if (maxDepth < 1)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (ExceedsDepth(prop.Value, maxDepth - 1))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (ExceedsDepth(item, maxDepth - 1))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
