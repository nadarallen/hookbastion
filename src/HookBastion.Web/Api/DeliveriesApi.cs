using System.Globalization;
using HookBastion.Core.Delivery;
using HookBastion.Web.Application;
using HookBastion.Web.Auth;

namespace HookBastion.Web.Api;

/// <summary>
/// Minimal API routes for querying and replaying webhook deliveries under <c>/api/v1/deliveries</c>.
/// </summary>
public static class DeliveriesApi
{
    /// <summary>
    /// Maps the <c>/api/v1/deliveries</c> endpoints.
    /// </summary>
    public static RouteGroupBuilder MapDeliveryRoutes(this RouteGroupBuilder apiGroup)
    {
        RouteGroupBuilder group = apiGroup.MapGroup("/deliveries")
            .RequireAuthorization(ScopePolicies.Admin)
            .RequireRateLimiting(RateLimiting.Admin);

        group.MapGet("/", ListAsync)
            .Produces<PageResponse<DeliveryResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapGet("/{id:guid}", GetAsync)
            .Produces<DeliveryDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/replay", ReplayAsync)
            .Produces<DeliveryResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return group;
    }

    private static bool TryParseExactDeliveryStatus(string rawStatus, out DeliveryStatus status)
    {
        switch (rawStatus)
        {
            case nameof(DeliveryStatus.Pending):
                status = DeliveryStatus.Pending;
                return true;
            case nameof(DeliveryStatus.InFlight):
                status = DeliveryStatus.InFlight;
                return true;
            case nameof(DeliveryStatus.Succeeded):
                status = DeliveryStatus.Succeeded;
                return true;
            case nameof(DeliveryStatus.DeadLettered):
                status = DeliveryStatus.DeadLettered;
                return true;
            case nameof(DeliveryStatus.Cancelled):
                status = DeliveryStatus.Cancelled;
                return true;
            default:
                status = default;
                return false;
        }
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        DeliveryQueries queries,
        string[]? status = null,
        string? endpointId = null,
        string? page = null,
        string? pageSize = null,
        CancellationToken ct = default)
    {
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        List<DeliveryStatus>? parsedStatuses = null;
        if (status is { Length: > 0 })
        {
            parsedStatuses = new List<DeliveryStatus>(status.Length);
            foreach (string rawStatus in status)
            {
                if (!TryParseExactDeliveryStatus(rawStatus, out DeliveryStatus parsed))
                {
                    errors["status"] = ["Status must be one of Pending, InFlight, Succeeded, DeadLettered, or Cancelled."];
                    break;
                }

                parsedStatuses.Add(parsed);
            }
        }

        Guid? parsedEndpointId = null;
        if (endpointId is not null)
        {
            if (!Guid.TryParse(endpointId, out Guid parsedGuid))
            {
                errors["endpointId"] = ["EndpointId must be a valid UUID."];
            }
            else
            {
                parsedEndpointId = parsedGuid;
            }
        }

        int parsedPage = 1;
        if (page is not null && (!int.TryParse(page, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPage) || parsedPage < 1))
        {
            errors["page"] = ["Page must be an integer of at least 1."];
        }

        int parsedPageSize = 50;
        if (pageSize is not null && (!int.TryParse(pageSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPageSize) || parsedPageSize < 1 || parsedPageSize > 200))
        {
            errors["pageSize"] = ["PageSize must be an integer between 1 and 200."];
        }

        if (errors.Count > 0)
        {
            return Problems.CreateProblemResult(
                context,
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: errors);
        }

        PageResponse<DeliveryResponse> result = await queries.ListDeliveriesAsync(
            parsedStatuses,
            parsedEndpointId,
            parsedPage,
            parsedPageSize,
            ct);

        return Results.Ok(result);
    }

    private static async Task<IResult> GetAsync(
        HttpContext context,
        Guid id,
        DeliveryQueries queries,
        CancellationToken ct)
    {
        DeliveryDetailResponse? delivery = await queries.GetDeliveryAsync(id, ct);
        return delivery is null
            ? Problems.CreateProblemResult(context, StatusCodes.Status404NotFound, "not-found")
            : Results.Ok(delivery);
    }

    private static async Task<IResult> ReplayAsync(
        HttpContext context,
        Guid id,
        DeliveryQueries queries,
        CancellationToken ct)
    {
        EndpointService.ServiceResult<DeliveryResponse> result = await queries.ReplayAsync(id, ct);
        if (!result.IsSuccess)
        {
            return Problems.CreateProblemResult(
                context,
                result.StatusCode,
                result.ErrorCode,
                result.Detail,
                result.Errors);
        }

        return Results.Json(result.Value, statusCode: StatusCodes.Status202Accepted);
    }
}
