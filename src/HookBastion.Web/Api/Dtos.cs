namespace HookBastion.Web.Api;

/// <summary>
/// Request body for <c>POST /api/v1/endpoints</c>.
/// </summary>
public sealed record EndpointCreateRequest(
    string? Url,
    IReadOnlyList<string>? EventTypes,
    string? Description,
    bool? Enabled);

/// <summary>
/// Public representation of a registered webhook endpoint (never includes the signing secret).
/// </summary>
public sealed record EndpointResponse(
    Guid Id,
    string Url,
    IReadOnlyList<string> EventTypes,
    string? Description,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Response returned once when a webhook endpoint is created, including its plaintext signing secret.
/// </summary>
public sealed record EndpointCreatedResponse(
    Guid Id,
    string Url,
    IReadOnlyList<string> EventTypes,
    string? Description,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Secret);

/// <summary>
/// Paginated list response.
/// </summary>
public sealed record PageResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount);

/// <summary>
/// Delivery summary returned inside <see cref="PublishResultResponse"/>.
/// </summary>
public sealed record PublishDeliveryResponse(
    Guid Id,
    Guid EndpointId);

/// <summary>
/// Response body for <c>POST /api/v1/messages</c>.
/// </summary>
public sealed record PublishResultResponse(
    Guid MessageId,
    IReadOnlyList<PublishDeliveryResponse> Deliveries);

/// <summary>
/// Public representation of a webhook delivery.
/// </summary>
public sealed record DeliveryResponse(
    Guid Id,
    Guid MessageId,
    Guid EndpointId,
    string EventType,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    string? LastOutcome,
    string? LastError,
    int ReplayCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

/// <summary>
/// Single delivery attempt record returned inside <see cref="DeliveryDetailResponse"/>.
/// </summary>
public sealed record DeliveryAttemptResponse(
    int AttemptNo,
    DateTimeOffset StartedAt,
    int DurationMs,
    string Outcome,
    int? HttpStatus,
    string TargetHost,
    int TargetPort,
    string? ResolvedIp,
    int RedirectHops,
    string? ResponseSnippet,
    string? Error);

/// <summary>
/// Detailed representation of a webhook delivery including its attempt history (oldest first).
/// </summary>
public sealed record DeliveryDetailResponse(
    Guid Id,
    Guid MessageId,
    Guid EndpointId,
    string EventType,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    string? LastOutcome,
    string? LastError,
    int ReplayCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<DeliveryAttemptResponse> Attempts);

/// <summary>
/// Public representation of a published message (never includes the request body).
/// </summary>
public sealed record MessageResponse(
    Guid Id,
    string EventType,
    DateTimeOffset CreatedAt,
    string? IdempotencyKey,
    IReadOnlyList<DeliveryResponse> Deliveries);
