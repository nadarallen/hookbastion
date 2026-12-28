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
