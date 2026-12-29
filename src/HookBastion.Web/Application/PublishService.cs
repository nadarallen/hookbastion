using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HookBastion.Core.Delivery;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Api;
using HookBastion.Web.Observability;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using DeliveryEntity = HookBastion.Data.Entities.Delivery;

namespace HookBastion.Web.Application;

/// <summary>
/// Publishes webhook messages, enforces per-API-key idempotency, and fans out deliveries in one transaction.
/// </summary>
public sealed class PublishService(
    HookBastionDbContext db,
    TimeProvider timeProvider)
{
    private const string IdempotencyIndexName = "IX_messages_api_key_id_idempotency_key";

    /// <summary>
    /// Publishes an event and creates one pending delivery per enabled subscribed endpoint.
    /// </summary>
    public async Task<EndpointService.ServiceResult<PublishResultResponse>> PublishAsync(
        Guid apiKeyId,
        string? idempotencyKey,
        ReadOnlyMemory<byte> rawBody,
        string eventType,
        JsonElement payload,
        CancellationToken ct)
    {
        using Activity? activity = Telemetry.ActivitySource.StartActivity("message.publish");
        byte[] requestSha256 = SHA256.HashData(rawBody.Span);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (idempotencyKey is not null)
        {
            EndpointService.ServiceResult<PublishResultResponse>? existing = await TryGetIdempotentResultAsync(
                apiKeyId,
                idempotencyKey,
                requestSha256,
                ct);

            if (existing is not null)
            {
                return existing;
            }
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        byte[] envelopeBytes = BuildEnvelope(eventType, now, payload);

        List<Guid> endpointIds = await db.Endpoints
            .FromSql($"SELECT * FROM endpoints WHERE enabled AND deleted_at IS NULL AND event_types && ARRAY[{eventType}, '*']::text[] FOR SHARE")
            .OrderBy(e => e.Id)
            .Select(e => e.Id)
            .ToListAsync(ct);

        Guid messageId = Guid.CreateVersion7();
        Message message = new()
        {
            Id = messageId,
            EventType = eventType,
            Body = envelopeBytes,
            ApiKeyId = apiKeyId,
            IdempotencyKey = idempotencyKey,
            RequestSha256 = requestSha256,
            CreatedAt = now,
        };

        List<DeliveryEntity> deliveries = new(endpointIds.Count);
        foreach (Guid endpointId in endpointIds)
        {
            deliveries.Add(new DeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                MessageId = messageId,
                EndpointId = endpointId,
                Status = DeliveryStatus.Pending,
                AttemptCount = 0,
                NextAttemptAt = now,
                ReplayCount = 0,
                CreatedAt = now,
            });
        }

        db.Messages.Add(message);
        db.Deliveries.AddRange(deliveries);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (
            idempotencyKey is not null &&
            ex.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: IdempotencyIndexName,
            })
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();

            EndpointService.ServiceResult<PublishResultResponse>? winner = await TryGetIdempotentResultAsync(
                apiKeyId,
                idempotencyKey,
                requestSha256,
                ct);

            if (winner is not null)
            {
                return winner;
            }

            throw;
        }

        List<PublishDeliveryResponse> responseDeliveries = deliveries
            .Select(d => new PublishDeliveryResponse(d.Id, d.EndpointId))
            .ToList();

        return new EndpointService.ServiceResult<PublishResultResponse>(
            new PublishResultResponse(messageId, responseDeliveries),
            StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// Sends a <c>hookbastion.ping</c> test event to a single non-deleted endpoint.
    /// </summary>
    public async Task<EndpointService.ServiceResult<PublishResultResponse>> PingAsync(
        Guid endpointId,
        Guid apiKeyId,
        CancellationToken ct)
    {
        using Activity? activity = Telemetry.ActivitySource.StartActivity("message.publish");
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // The row lock keeps a concurrent delete waiting until the new delivery is visible to it.
        List<Guid> found = await db.Endpoints
            .FromSql($"SELECT * FROM endpoints WHERE id = {endpointId} AND deleted_at IS NULL FOR SHARE")
            .Select(e => e.Id)
            .ToListAsync(ct);

        if (found.Count == 0)
        {
            return new EndpointService.ServiceResult<PublishResultResponse>(
                null,
                StatusCodes.Status404NotFound,
                "not-found");
        }

        const string pingEventType = "hookbastion.ping";
        DateTimeOffset now = timeProvider.GetUtcNow();
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(new { endpointId });
        using JsonDocument payloadDoc = JsonDocument.Parse(payloadBytes);
        byte[] envelopeBytes = BuildEnvelope(pingEventType, now, payloadDoc.RootElement);
        byte[] requestSha256 = SHA256.HashData(payloadBytes);

        Guid messageId = Guid.CreateVersion7();
        Guid deliveryId = Guid.CreateVersion7();

        db.Messages.Add(new Message
        {
            Id = messageId,
            EventType = pingEventType,
            Body = envelopeBytes,
            ApiKeyId = apiKeyId,
            IdempotencyKey = null,
            RequestSha256 = requestSha256,
            CreatedAt = now,
        });

        db.Deliveries.Add(new DeliveryEntity
        {
            Id = deliveryId,
            MessageId = messageId,
            EndpointId = endpointId,
            Status = DeliveryStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = now,
            ReplayCount = 0,
            CreatedAt = now,
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new EndpointService.ServiceResult<PublishResultResponse>(
            new PublishResultResponse(messageId, [new PublishDeliveryResponse(deliveryId, endpointId)]),
            StatusCodes.Status202Accepted);
    }

    private async Task<EndpointService.ServiceResult<PublishResultResponse>?> TryGetIdempotentResultAsync(
        Guid apiKeyId,
        string idempotencyKey,
        byte[] requestSha256,
        CancellationToken ct)
    {
        Message? existing = await db.Messages
            .AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.ApiKeyId == apiKeyId && m.IdempotencyKey == idempotencyKey,
                ct);

        if (existing is null)
        {
            return null;
        }

        if (!existing.RequestSha256.AsSpan().SequenceEqual(requestSha256))
        {
            return new EndpointService.ServiceResult<PublishResultResponse>(
                null,
                StatusCodes.Status422UnprocessableEntity,
                "idempotency-key-reused");
        }

        List<PublishDeliveryResponse> deliveries = await db.Deliveries
            .AsNoTracking()
            .Where(d => d.MessageId == existing.Id)
            .OrderBy(d => d.EndpointId)
            .Select(d => new PublishDeliveryResponse(d.Id, d.EndpointId))
            .ToListAsync(ct);

        return new EndpointService.ServiceResult<PublishResultResponse>(
            new PublishResultResponse(existing.Id, deliveries),
            StatusCodes.Status200OK);
    }

    private static byte[] BuildEnvelope(string eventType, DateTimeOffset publishedAt, JsonElement payload)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", eventType);
            writer.WriteString("timestamp", publishedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WritePropertyName("data");
            writer.WriteRawValue(payload.GetRawText(), skipInputValidation: true);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}
