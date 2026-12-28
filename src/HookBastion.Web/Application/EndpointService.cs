using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HookBastion.Core.Delivery;
using HookBastion.Core.Signing;
using HookBastion.Core.Ssrf;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Api;
using HookBastion.Web.Delivery;
using Microsoft.EntityFrameworkCore;

namespace HookBastion.Web.Application;

/// <summary>
/// Application service managing webhook endpoint registration, updates, queries, and soft deletion.
/// </summary>
public sealed partial class EndpointService(
    HookBastionDbContext db,
    SecretProtector protector,
    UrlPolicy urlPolicy,
    IpPolicy ipPolicy,
    IDnsResolver dnsResolver,
    TimeProvider timeProvider)
{
    private const int MaxEndpoints = 100;
    private const int MaxEventTypes = 20;
    private const int MaxEventTypeLength = 100;
    private const int MaxDescriptionLength = 200;
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(2);

    [GeneratedRegex(@"^[a-z0-9]+([._-][a-z0-9]+)*\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex EventTypeRegex();

    /// <summary>
    /// Represents the outcome of an endpoint operation, either a value or an HTTP problem.
    /// </summary>
    public sealed record ServiceResult<T>(
        T? Value,
        int StatusCode,
        string? ErrorCode = null,
        string? Detail = null,
        IDictionary<string, string[]>? Errors = null)
    {
        /// <summary>Gets a value indicating whether the operation succeeded.</summary>
        public bool IsSuccess => ErrorCode is null;
    }

    private static ServiceResult<T> Ok<T>(T value, int statusCode = StatusCodes.Status200OK) =>
        new(value, statusCode);

    private static ServiceResult<T> Fail<T>(
        int statusCode,
        string code,
        string? detail = null,
        IDictionary<string, string[]>? errors = null) =>
        new(default, statusCode, code, detail, errors);

    /// <summary>
    /// Validates and registers a new webhook endpoint, returning its generated signing secret once.
    /// </summary>
    public async Task<ServiceResult<EndpointCreatedResponse>> CreateAsync(
        EndpointCreateRequest request,
        CancellationToken ct)
    {
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(request.Url))
        {
            errors["url"] = ["The url field is required."];
        }

        string[]? normalizedEventTypes = ValidateEventTypes(request.EventTypes, errors);

        ValidateDescription(request.Description, errors);

        if (errors.Count > 0)
        {
            return Fail<EndpointCreatedResponse>(
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: errors);
        }

        ServiceResult<string>? urlError = await ValidateUrlAndDnsAsync<string>(request.Url!, ct);
        if (urlError is not null)
        {
            return Fail<EndpointCreatedResponse>(
                urlError.StatusCode,
                urlError.ErrorCode!,
                urlError.Detail);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        string plaintextSecret = EndpointSecret.Generate();
        string protectedSecret = protector.Protect(plaintextSecret);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Serialize concurrent registrations so the 100-endpoint cap holds under parallel requests.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1001)", ct);

        int activeCount = await db.Endpoints.CountAsync(e => e.DeletedAt == null, ct);
        if (activeCount >= MaxEndpoints)
        {
            return Fail<EndpointCreatedResponse>(
                StatusCodes.Status409Conflict,
                "limit-reached",
                $"Maximum of {MaxEndpoints} endpoints reached.");
        }

        HookBastion.Data.Entities.Endpoint entity = new()
        {
            Id = Guid.CreateVersion7(),
            Url = request.Url!,
            Description = request.Description,
            EventTypes = normalizedEventTypes!,
            Enabled = request.Enabled ?? true,
            SecretProtected = protectedSecret,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Endpoints.Add(entity);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return Ok(
        new EndpointCreatedResponse(
            entity.Id,
            entity.Url,
            entity.EventTypes,
            entity.Description,
            entity.Enabled,
            entity.CreatedAt,
            entity.UpdatedAt,
            plaintextSecret),
        StatusCodes.Status201Created);
    }

    /// <summary>
    /// Returns a paginated list of non-deleted endpoints ordered by creation time and ID.
    /// </summary>
    public async Task<PageResponse<EndpointResponse>> ListAsync(int page, int pageSize, CancellationToken ct)
    {
        IQueryable<HookBastion.Data.Entities.Endpoint> query = db.Endpoints
            .AsNoTracking()
            .Where(e => e.DeletedAt == null)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id);

        int totalCount = await query.CountAsync(ct);
        long skip = (long)(page - 1) * pageSize;
        List<EndpointResponse> items = skip > int.MaxValue
            ? []
            : await query
                .Skip((int)skip)
                .Take(pageSize)
                .Select(e => new EndpointResponse(
                    e.Id,
                    e.Url,
                    e.EventTypes,
                    e.Description,
                    e.Enabled,
                    e.CreatedAt,
                    e.UpdatedAt))
                .ToListAsync(ct);

        return new PageResponse<EndpointResponse>(items, page, pageSize, totalCount);
    }

    /// <summary>
    /// Returns a single non-deleted endpoint by ID, or 404 if not found or deleted.
    /// </summary>
    public async Task<ServiceResult<EndpointResponse>> GetAsync(Guid id, CancellationToken ct)
    {
        EndpointResponse? endpoint = await db.Endpoints
            .AsNoTracking()
            .Where(e => e.Id == id && e.DeletedAt == null)
            .Select(e => new EndpointResponse(
                e.Id,
                e.Url,
                e.EventTypes,
                e.Description,
                e.Enabled,
                e.CreatedAt,
                e.UpdatedAt))
            .FirstOrDefaultAsync(ct);

        return endpoint is null
            ? Fail<EndpointResponse>(StatusCodes.Status404NotFound, "not-found")
            : Ok(endpoint);
    }

    /// <summary>
    /// Partially updates a non-deleted endpoint. Re-runs SSRF checks if the URL changes.
    /// </summary>
    public async Task<ServiceResult<EndpointResponse>> PatchAsync(
        Guid id,
        string? url,
        IReadOnlyList<string>? eventTypes,
        bool hasDescription,
        string? description,
        bool? enabled,
        CancellationToken ct)
    {
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        string[]? normalizedEventTypes = null;
        if (eventTypes is not null)
        {
            normalizedEventTypes = ValidateEventTypes(eventTypes, errors);
        }

        if (hasDescription)
        {
            ValidateDescription(description, errors);
        }

        if (errors.Count > 0)
        {
            return Fail<EndpointResponse>(
                StatusCodes.Status400BadRequest,
                "validation-failed",
                errors: errors);
        }

        if (url is not null)
        {
            ServiceResult<string>? urlError = await ValidateUrlAndDnsAsync<string>(url, ct);
            if (urlError is not null)
            {
                return Fail<EndpointResponse>(
                    urlError.StatusCode,
                    urlError.ErrorCode!,
                    urlError.Detail);
            }
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        HookBastion.Data.Entities.Endpoint? entity = await db.Endpoints
            .FromSql($"SELECT * FROM endpoints WHERE id = {id} AND deleted_at IS NULL FOR UPDATE")
            .FirstOrDefaultAsync(ct);

        if (entity is null)
        {
            return Fail<EndpointResponse>(StatusCodes.Status404NotFound, "not-found");
        }

        if (url is null && normalizedEventTypes is null && !hasDescription && !enabled.HasValue)
        {
            return Ok(ToResponse(entity));
        }

        if (url is not null)
        {
            entity.Url = url;
        }

        if (normalizedEventTypes is not null)
        {
            entity.EventTypes = normalizedEventTypes;
        }

        if (hasDescription)
        {
            entity.Description = description;
        }

        if (enabled.HasValue)
        {
            entity.Enabled = enabled.Value;
        }

        entity.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return Ok(ToResponse(entity));
    }

    /// <summary>
    /// Soft-deletes an endpoint and cancels its pending or in-flight deliveries in the same transaction.
    /// </summary>
    public async Task<ServiceResult<bool>> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        HookBastion.Data.Entities.Endpoint? entity = await db.Endpoints
            .FromSql($"SELECT * FROM endpoints WHERE id = {id} AND deleted_at IS NULL FOR UPDATE")
            .FirstOrDefaultAsync(ct);

        if (entity is null)
        {
            return Fail<bool>(StatusCodes.Status404NotFound, "not-found");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        entity.DeletedAt = now;
        entity.UpdatedAt = now;

        await db.Deliveries
            .Where(d => d.EndpointId == id &&
                        (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.InFlight))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.Status, DeliveryStatus.Cancelled)
                    .SetProperty(d => d.CompletedAt, now)
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(d => d.LockToken, (Guid?)null),
                ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return Ok(true, StatusCodes.Status204NoContent);
    }

    private async Task<ServiceResult<T>?> ValidateUrlAndDnsAsync<T>(string url, CancellationToken ct)
    {
        SsrfUrlResult urlResult = urlPolicy.Check(url);
        if (!urlResult.Ok)
        {
            return Fail<T>(
                StatusCodes.Status400BadRequest,
                urlResult.ErrorCode!,
                urlResult.Reason);
        }

        Uri uri = urlResult.Uri!;
        string host = uri.DnsSafeHost;

        // IP literals were already evaluated by UrlPolicy and must not be sent to DNS.
        if (IPAddress.TryParse(host, out _))
        {
            return null;
        }

        if (host.Length > 255)
        {
            return Fail<T>(
                StatusCodes.Status400BadRequest,
                "invalid-url",
                "host-too-long");
        }

        using CancellationTokenSource timeoutCts = new(DnsTimeout, timeProvider);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await dnsResolver.ResolveAsync(host, linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Best-effort DNS timed out; delivery-time ConnectCallback will enforce IpPolicy.
            return null;
        }
        catch (SocketException)
        {
            // Unresolvable host at registration time is accepted; delivery-time ConnectCallback will re-check.
            return null;
        }

        if (addresses.Count == 0)
        {
            return null;
        }

        SsrfDecision decision = ipPolicy.EvaluateAll(addresses);
        if (!decision.Allowed)
        {
            return Fail<T>(
                StatusCodes.Status400BadRequest,
                "ssrf-blocked",
                decision.Reason);
        }

        return null;
    }

    private static void ValidateDescription(string? description, Dictionary<string, string[]> errors)
    {
        if (description is null)
        {
            return;
        }

        if (description.Length > MaxDescriptionLength)
        {
            errors["description"] = [$"Description must be at most {MaxDescriptionLength} characters."];
            return;
        }

        foreach (char c in description)
        {
            if (char.IsControl(c) && c is not ('\t' or '\n' or '\r'))
            {
                errors["description"] = ["Description contains invalid control characters."];
                return;
            }
        }
    }

    private static string[]? ValidateEventTypes(
        IReadOnlyList<string>? eventTypes,
        Dictionary<string, string[]> errors)
    {
        if (eventTypes is null || eventTypes.Count == 0)
        {
            errors["eventTypes"] = ["At least one event type is required."];
            return null;
        }

        if (eventTypes.Count > MaxEventTypes)
        {
            errors["eventTypes"] = [$"At most {MaxEventTypes} event types are allowed."];
            return null;
        }

        List<string> deduplicated = new(eventTypes.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);

        for (int i = 0; i < eventTypes.Count; i++)
        {
            string? item = eventTypes[i];
            if (!IsValidEventType(item))
            {
                errors["eventTypes"] = ["Each event type must be '*' or match ^[a-z0-9]+([._-][a-z0-9]+)*$ (max 100 chars)."];
                return null;
            }

            if (seen.Add(item!))
            {
                deduplicated.Add(item!);
            }
        }

        return [.. deduplicated];
    }

    private static bool IsValidEventType(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (value == "*")
        {
            return true;
        }

        return value.Length <= MaxEventTypeLength && EventTypeRegex().IsMatch(value);
    }

    private static EndpointResponse ToResponse(HookBastion.Data.Entities.Endpoint entity) =>
        new(
            entity.Id,
            entity.Url,
            entity.EventTypes,
            entity.Description,
            entity.Enabled,
            entity.CreatedAt,
            entity.UpdatedAt);
}
