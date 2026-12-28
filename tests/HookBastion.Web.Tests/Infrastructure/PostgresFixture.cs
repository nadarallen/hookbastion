using HookBastion.Data;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace HookBastion.Web.Tests.Infrastructure;

/// <summary>
/// One PostgreSQL container per test collection; the schema comes from the real migrations.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    /// <summary>Connection string for the running test database.</summary>
    public string ConnectionString => _container.GetConnectionString();

    /// <summary>Creates a new <see cref="HookBastionDbContext"/> pointed at the test database.</summary>
    public HookBastionDbContext CreateContext(string? connectionString = null) =>
        new(new DbContextOptionsBuilder<HookBastionDbContext>()
            .UseNpgsql(connectionString ?? ConnectionString)
            .Options);

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        await using var db = CreateContext();
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Truncates all tables between tests.</summary>
    public async Task ResetAsync()
    {
        await using var db = CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE delivery_attempts, deliveries, messages, endpoints, api_keys CASCADE",
            TestContext.Current.CancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

/// <summary>
/// xUnit collection definition sharing <see cref="PostgresFixture"/>.
/// </summary>
[CollectionDefinition(Name)]
public sealed class PostgresGroup : ICollectionFixture<PostgresFixture>
{
    /// <summary>Collection name.</summary>
    public const string Name = "postgres";
}
