using HookBastion.Core.Delivery;
using HookBastion.Data;
using HookBastion.Web.Api;
using Microsoft.EntityFrameworkCore;
using DeliveryEntity = HookBastion.Data.Entities.Delivery;

namespace HookBastion.Web.Application;

/// <summary>
/// Read queries and replay command for messages and deliveries.
/// </summary>
public sealed class DeliveryQueries(
    HookBastionDbContext db,
    TimeProvider timeProvider)
{
    /// <summary>
    /// Returns a published message without its body, together with its deliveries.
    /// </summary>
    public async Task<MessageResponse?> GetMessageAsync(Guid id, CancellationToken ct)
    {
        var message = await db.Messages
            .AsNoTracking()
            .Where(m => m.Id == id)
            .Select(m => new
            {
                m.Id,
                m.EventType,
                m.CreatedAt,
                m.IdempotencyKey,
            })
            .FirstOrDefaultAsync(ct);

        if (message is null)
        {
            return null;
        }

        List<DeliveryResponse> deliveries = await db.Deliveries
            .AsNoTracking()
            .Where(d => d.MessageId == id)
            .OrderBy(d => d.CreatedAt)
            .ThenBy(d => d.Id)
            .Select(d => new DeliveryResponse(
                d.Id,
                d.MessageId,
                d.EndpointId,
                message.EventType,
                d.Status.ToString(),
                d.AttemptCount,
                d.NextAttemptAt,
                d.LastOutcome.HasValue ? d.LastOutcome.Value.ToString() : null,
                d.LastError,
                d.ReplayCount,
                d.CreatedAt,
                d.CompletedAt))
            .ToListAsync(ct);

        return new MessageResponse(
            message.Id,
            message.EventType,
            message.CreatedAt,
            message.IdempotencyKey,
            deliveries);
    }

    /// <summary>
    /// Lists deliveries filtered by optional status and endpoint, ordered newest first.
    /// </summary>
    public async Task<PageResponse<DeliveryResponse>> ListDeliveriesAsync(
        IReadOnlyList<DeliveryStatus>? statuses,
        Guid? endpointId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        IQueryable<DeliveryEntity> query = db.Deliveries.AsNoTracking();

        if (statuses is { Count: > 0 })
        {
            query = query.Where(d => statuses.Contains(d.Status));
        }

        if (endpointId.HasValue)
        {
            query = query.Where(d => d.EndpointId == endpointId.Value);
        }

        int totalCount = await query.CountAsync(ct);
        long skip = (long)(page - 1) * pageSize;

        List<DeliveryResponse> items = skip > int.MaxValue
            ? []
            : await query
                .OrderByDescending(d => d.CreatedAt)
                .ThenBy(d => d.Id)
                .Skip((int)skip)
                .Take(pageSize)
                .Select(d => new DeliveryResponse(
                    d.Id,
                    d.MessageId,
                    d.EndpointId,
                    d.Message!.EventType,
                    d.Status.ToString(),
                    d.AttemptCount,
                    d.NextAttemptAt,
                    d.LastOutcome.HasValue ? d.LastOutcome.Value.ToString() : null,
                    d.LastError,
                    d.ReplayCount,
                    d.CreatedAt,
                    d.CompletedAt))
                .ToListAsync(ct);

        return new PageResponse<DeliveryResponse>(items, page, pageSize, totalCount);
    }

    /// <summary>
    /// Returns a single delivery with its attempt history ordered oldest first.
    /// </summary>
    public async Task<DeliveryDetailResponse?> GetDeliveryAsync(Guid id, CancellationToken ct)
    {
        DeliveryResponse? delivery = await db.Deliveries
            .AsNoTracking()
            .Where(d => d.Id == id)
            .Select(d => new DeliveryResponse(
                d.Id,
                d.MessageId,
                d.EndpointId,
                d.Message!.EventType,
                d.Status.ToString(),
                d.AttemptCount,
                d.NextAttemptAt,
                d.LastOutcome.HasValue ? d.LastOutcome.Value.ToString() : null,
                d.LastError,
                d.ReplayCount,
                d.CreatedAt,
                d.CompletedAt))
            .FirstOrDefaultAsync(ct);

        if (delivery is null)
        {
            return null;
        }

        List<DeliveryAttemptResponse> attempts = await db.DeliveryAttempts
            .AsNoTracking()
            .Where(a => a.DeliveryId == id)
            .OrderBy(a => a.AttemptNo)
            .Select(a => new DeliveryAttemptResponse(
                a.AttemptNo,
                a.StartedAt,
                a.DurationMs,
                a.Outcome.ToString(),
                a.HttpStatus,
                a.TargetHost,
                a.TargetPort,
                a.ResolvedIp,
                a.RedirectHops,
                a.ResponseSnippet,
                a.Error))
            .ToListAsync(ct);

        return new DeliveryDetailResponse(
            delivery.Id,
            delivery.MessageId,
            delivery.EndpointId,
            delivery.EventType,
            delivery.Status,
            delivery.AttemptCount,
            delivery.NextAttemptAt,
            delivery.LastOutcome,
            delivery.LastError,
            delivery.ReplayCount,
            delivery.CreatedAt,
            delivery.CompletedAt,
            attempts);
    }

    /// <summary>
    /// Replays a dead-lettered delivery if its endpoint is still active, returning 409 otherwise.
    /// </summary>
    public async Task<EndpointService.ServiceResult<DeliveryResponse>> ReplayAsync(Guid id, CancellationToken ct)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        HookBastion.Data.Entities.Endpoint? endpoint = await db.Endpoints
            .FromSql($"SELECT e.* FROM endpoints e INNER JOIN deliveries d ON d.endpoint_id = e.id WHERE d.id = {id} FOR SHARE OF e")
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        if (endpoint is null)
        {
            return new EndpointService.ServiceResult<DeliveryResponse>(null, StatusCodes.Status404NotFound, "not-found");
        }

        if (endpoint.DeletedAt is not null)
        {
            return new EndpointService.ServiceResult<DeliveryResponse>(null, StatusCodes.Status409Conflict, "invalid-state");
        }

        int updated = await db.Deliveries
            .Where(d => d.Id == id
                && d.Status == DeliveryStatus.DeadLettered
                && d.Endpoint!.DeletedAt == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.Status, DeliveryStatus.Pending)
                    .SetProperty(d => d.AttemptCount, 0)
                    .SetProperty(d => d.NextAttemptAt, now)
                    .SetProperty(d => d.ReplayCount, d => d.ReplayCount + 1)
                    .SetProperty(d => d.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(d => d.LockToken, (Guid?)null)
                    .SetProperty(d => d.LastError, (string?)null),
                ct);

        if (updated == 0)
        {
            return new EndpointService.ServiceResult<DeliveryResponse>(null, StatusCodes.Status409Conflict, "invalid-state");
        }

        await tx.CommitAsync(ct);

        DeliveryResponse? delivery = await db.Deliveries
            .AsNoTracking()
            .Where(d => d.Id == id)
            .Select(d => new DeliveryResponse(
                d.Id,
                d.MessageId,
                d.EndpointId,
                d.Message!.EventType,
                d.Status.ToString(),
                d.AttemptCount,
                d.NextAttemptAt,
                d.LastOutcome.HasValue ? d.LastOutcome.Value.ToString() : null,
                d.LastError,
                d.ReplayCount,
                d.CreatedAt,
                d.CompletedAt))
            .FirstOrDefaultAsync(ct);

        return new EndpointService.ServiceResult<DeliveryResponse>(delivery, StatusCodes.Status202Accepted);
    }
}
