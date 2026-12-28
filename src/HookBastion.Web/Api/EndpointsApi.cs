using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using HookBastion.Web.Application;
using HookBastion.Web.Auth;

namespace HookBastion.Web.Api;

/// <summary>
/// Minimal API routes for managing webhook endpoints under <c>/api/v1/endpoints</c>.
/// </summary>
public static class EndpointsApi
{
    private const int MaxBodyBytes = 256 * 1024;

    /// <summary>
    /// Maps the <c>/api/v1/endpoints</c> CRUD endpoints.
    /// </summary>
    public static RouteGroupBuilder MapEndpointRoutes(this RouteGroupBuilder apiGroup)
    {
        RouteGroupBuilder group = apiGroup.MapGroup("/endpoints")
            .RequireAuthorization(ScopePolicies.Admin)
            .RequireRateLimiting(RateLimiting.Admin);

        group.MapPost("/", CreateAsync)
            .Produces<EndpointCreatedResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);
        group.MapGet("/", ListAsync)
            .Produces<PageResponse<EndpointResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);
        group.MapGet("/{id:guid}", GetAsync)
            .Produces<EndpointResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPatch("/{id:guid}", PatchAsync)
            .Produces<EndpointResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/{id:guid}", DeleteAsync)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/{id:guid}/test", PingAsync)
            .Produces<PublishResultResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext context,
        EndpointService service,
        CancellationToken ct)
    {
        (JsonDocument? doc, IResult? error) = await ReadJsonBodyAsync(context, ct);
        if (error is not null || doc is null)
        {
            return error!;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload");
            }

            (EndpointPatchFields? fields, IResult? parseError) = ParseEndpointObject(context, doc.RootElement, isPatch: false);
            if (parseError is not null || fields is null)
            {
                return parseError!;
            }

            EndpointCreateRequest request = new(
                fields.Url,
                fields.EventTypes,
                fields.Description,
                fields.Enabled);

            var result = await service.CreateAsync(request, ct);
            if (!result.IsSuccess)
            {
                return Problems.CreateProblemResult(
                    context,
                    result.StatusCode,
                    result.ErrorCode,
                    result.Detail,
                    result.Errors);
            }

            return Results.Created($"/api/v1/endpoints/{result.Value!.Id}", result.Value);
        }
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        EndpointService service,
        string? page = null,
        string? pageSize = null,
        CancellationToken ct = default)
    {
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        int parsedPage = 1;
        if (page is not null && (!int.TryParse(page, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsedPage) || parsedPage < 1))
        {
            errors["page"] = ["Page must be an integer of at least 1."];
        }
        else if (parsedPage < 1)
        {
            errors["page"] = ["Page must be at least 1."];
        }

        int parsedPageSize = 50;
        if (pageSize is not null && (!int.TryParse(pageSize, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsedPageSize) || parsedPageSize < 1 || parsedPageSize > 200))
        {
            errors["pageSize"] = ["PageSize must be an integer between 1 and 200."];
        }
        else if (parsedPageSize < 1 || parsedPageSize > 200)
        {
            errors["pageSize"] = ["PageSize must be between 1 and 200."];
        }

        if (errors.Count > 0)
        {
            return Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: errors);
        }

        PageResponse<EndpointResponse> result = await service.ListAsync(parsedPage, parsedPageSize, ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        HttpContext context,
        EndpointService service,
        CancellationToken ct)
    {
        var result = await service.GetAsync(id, ct);
        return result.IsSuccess
            ? Results.Ok(result.Value)
            : Problems.CreateProblemResult(context, result.StatusCode, result.ErrorCode, result.Detail);
    }

    private static async Task<IResult> PatchAsync(
        Guid id,
        HttpContext context,
        EndpointService service,
        CancellationToken ct)
    {
        (JsonDocument? doc, IResult? error) = await ReadJsonBodyAsync(context, ct);
        if (error is not null || doc is null)
        {
            return error!;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload");
            }

            (EndpointPatchFields? fields, IResult? parseError) = ParseEndpointObject(context, doc.RootElement, isPatch: true);
            if (parseError is not null || fields is null)
            {
                return parseError!;
            }

            var result = await service.PatchAsync(
                id,
                fields.Url,
                fields.EventTypes,
                fields.HasDescription,
                fields.Description,
                fields.Enabled,
                ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Problems.CreateProblemResult(
                    context,
                    result.StatusCode,
                    result.ErrorCode,
                    result.Detail,
                    result.Errors);
        }
    }

    private sealed record EndpointPatchFields(
        string? Url,
        IReadOnlyList<string>? EventTypes,
        bool HasDescription,
        string? Description,
        bool? Enabled);

    private static (EndpointPatchFields? Fields, IResult? Error) ParseEndpointObject(
        HttpContext context,
        JsonElement root,
        bool isPatch)
    {
        string? url = null;
        IReadOnlyList<string>? eventTypes = null;
        bool hasDescription = false;
        string? description = null;
        bool? enabled = null;
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        try
        {
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                string name = prop.Name;
                if (prop.Value.ValueKind == JsonValueKind.Null)
                {
                    if (isPatch || name is "url" or "eventTypes")
                    {
                        errors[name] = ["Field cannot be null."];
                    }

                    continue;
                }

                switch (name)
                {
                    case "url":
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            errors["url"] = ["url must be a non-empty string."];
                        }
                        else
                        {
                            string? val = prop.Value.GetString();
                            if (string.IsNullOrWhiteSpace(val))
                            {
                                errors["url"] = ["url must be a non-empty string."];
                            }
                            else
                            {
                                url = val;
                            }
                        }

                        break;

                    case "eventTypes":
                        if (prop.Value.ValueKind != JsonValueKind.Array)
                        {
                            errors["eventTypes"] = ["eventTypes must be an array of strings."];
                        }
                        else
                        {
                            List<string> list = [];
                            bool invalidItem = false;
                            foreach (JsonElement item in prop.Value.EnumerateArray())
                            {
                                if (item.ValueKind != JsonValueKind.String)
                                {
                                    invalidItem = true;
                                    break;
                                }

                                list.Add(item.GetString()!);
                            }

                            if (invalidItem)
                            {
                                errors["eventTypes"] = ["Each event type must be a string."];
                            }
                            else
                            {
                                eventTypes = list;
                            }
                        }

                        break;

                    case "description":
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            errors["description"] = ["description must be a string."];
                        }
                        else
                        {
                            hasDescription = true;
                            description = prop.Value.GetString();
                        }

                        break;

                    case "enabled":
                        if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            errors["enabled"] = ["enabled must be a boolean."];
                        }
                        else
                        {
                            enabled = prop.Value.GetBoolean();
                        }

                        break;

                    default:
                        errors[name] = ["Unknown field."];
                        break;
                }
            }
        }
        catch (InvalidOperationException)
        {
            return (null, Problems.CreateProblemResult(context, StatusCodes.Status400BadRequest, "invalid-payload"));
        }

        if (errors.Count > 0)
        {
            return (null, Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: errors));
        }

        return (new EndpointPatchFields(url, eventTypes, hasDescription, description, enabled), null);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        HttpContext context,
        EndpointService service,
        CancellationToken ct)
    {
        var result = await service.DeleteAsync(id, ct);
        return result.IsSuccess
            ? Results.NoContent()
            : Problems.CreateProblemResult(context, result.StatusCode, result.ErrorCode, result.Detail);
    }

    private static async Task<IResult> PingAsync(
        Guid id,
        HttpContext context,
        PublishService publishService,
        CancellationToken ct)
    {
        string? keyIdRaw = context.User.FindFirstValue(ApiKeyAuthenticationHandler.KeyUidClaim);
        if (!Guid.TryParse(keyIdRaw, out Guid apiKeyId))
        {
            return Problems.CreateProblemResult(context, StatusCodes.Status401Unauthorized, "unauthenticated");
        }

        EndpointService.ServiceResult<PublishResultResponse> result = await publishService.PingAsync(id, apiKeyId, ct);
        if (!result.IsSuccess)
        {
            return Problems.CreateProblemResult(context, result.StatusCode, result.ErrorCode, result.Detail);
        }

        return Results.Json(result.Value, statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<(JsonDocument? Document, IResult? Error)> ReadJsonBodyAsync(
        HttpContext context,
        CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out MediaTypeHeaderValue? mediaType) ||
            !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, Problems.CreateProblemResult(
                context,
                StatusCodes.Status415UnsupportedMediaType,
                "unsupported-media-type"));
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            return (null, Problems.CreateProblemResult(
                context,
                StatusCodes.Status413PayloadTooLarge,
                "payload-too-large"));
        }

        using MemoryStream buffer = new();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int totalRead = 0;
            while (true)
            {
                int read = await context.Request.Body.ReadAsync(chunk, ct);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxBodyBytes)
                {
                    return (null, Problems.CreateProblemResult(
                        context,
                        StatusCodes.Status413PayloadTooLarge,
                        "payload-too-large"));
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        try
        {
            JsonDocument doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
            return (doc, null);
        }
        catch (JsonException)
        {
            return (null, Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "invalid-payload"));
        }
    }
}
