using System.Net;
using HookBastion.Core.Delivery;
using HookBastion.Data.Entities;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace HookBastion.Web.Tests.Data;

[Collection(PostgresGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DatabaseTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await postgres.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Migrations_ApplyToEmptyDatabase_Succeed()
    {
        var connection = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "empty_migration" };
        await using var db = postgres.CreateContext(connection.ConnectionString);
        await db.Database.EnsureDeletedAsync(Ct);

        await db.Database.MigrateAsync(Ct);

        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(0, await db.Deliveries.CountAsync(Ct));
        await db.Database.EnsureDeletedAsync(Ct);
    }

    [Fact]
    public async Task Deliveries_DuplicateMessageEndpoint_Violates()
    {
        await using var db = postgres.CreateContext();
        ApiKey key = NewApiKey();
        Endpoint endpoint = NewEndpoint();
        Message message = NewMessage(key.Id, idempotencyKey: null);
        db.AddRange(key, endpoint, message);
        await db.SaveChangesAsync(Ct);

        db.AddRange(
            NewDelivery(message.Id, endpoint.Id),
            NewDelivery(message.Id, endpoint.Id));

        DbUpdateException ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        PostgresException pgEx = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, pgEx.SqlState);
    }

    [Fact]
    public async Task Messages_SameIdempotencyKeySameApiKey_Violates()
    {
        await using var db = postgres.CreateContext();
        ApiKey key = NewApiKey();
        db.Add(key);
        await db.SaveChangesAsync(Ct);

        db.AddRange(
            NewMessage(key.Id, idempotencyKey: "idem-1"),
            NewMessage(key.Id, idempotencyKey: "idem-1"));

        DbUpdateException ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        PostgresException pgEx = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, pgEx.SqlState);
    }

    [Fact]
    public async Task Messages_NullIdempotencyKeys_DoNotConflict()
    {
        await using var db = postgres.CreateContext();
        ApiKey key = NewApiKey();
        db.Add(key);
        await db.SaveChangesAsync(Ct);

        db.AddRange(
            NewMessage(key.Id, idempotencyKey: null),
            NewMessage(key.Id, idempotencyKey: null));

        await db.SaveChangesAsync(Ct);
        Assert.Equal(2, await db.Messages.CountAsync(Ct));
    }

    [Fact]
    public async Task Ready_DatabaseDown_503()
    {
        using var factory = new HookBastionFactory("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=2");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync(Ct));
    }

    private static ApiKey NewApiKey() => new()
    {
        Id = Guid.CreateVersion7(),
        KeyId = Guid.CreateVersion7().ToString("N")[..8],
        Name = "test-key",
        SecretSha256 = new byte[32],
        Scopes = ["publish"],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static Endpoint NewEndpoint() => new()
    {
        Id = Guid.CreateVersion7(),
        Url = "https://example.com/webhook",
        EventTypes = ["order.created"],
        Enabled = true,
        SecretProtected = "protected-placeholder",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static Message NewMessage(Guid apiKeyId, string? idempotencyKey) => new()
    {
        Id = Guid.CreateVersion7(),
        EventType = "order.created",
        Body = "{}"u8.ToArray(),
        ApiKeyId = apiKeyId,
        IdempotencyKey = idempotencyKey,
        RequestSha256 = new byte[32],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static HookBastion.Data.Entities.Delivery NewDelivery(Guid messageId, Guid endpointId) => new()
    {
        Id = Guid.CreateVersion7(),
        MessageId = messageId,
        EndpointId = endpointId,
        Status = DeliveryStatus.Pending,
        AttemptCount = 0,
        NextAttemptAt = DateTimeOffset.UtcNow,
        ReplayCount = 0,
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
