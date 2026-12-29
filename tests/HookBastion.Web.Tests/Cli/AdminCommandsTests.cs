using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Cli;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HookBastion.Web.Tests.Cli;

[Trait("Category", "Integration")]
public sealed class AdminCommandsTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public AdminCommandsTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task KeysCreate_PrintsOnce_StoresHashOnly()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:HookBastion"] = _postgres.ConnectionString,
            })
            .Build();
        FakeTimeProvider time = new(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await AdminCommands.RunAsync(
            ["keys", "create", "--name", "cli-test", "--scope", "publish,admin"],
            configuration,
            time,
            output,
            error);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, error.ToString());

        string printedKey = output.ToString().Trim();
        Assert.StartsWith("hb_", printedKey, StringComparison.Ordinal);
        string[] parts = printedKey.Split('_', 3);
        Assert.Equal(3, parts.Length);
        string keyId = parts[1];
        string secret = parts[2];

        DbContextOptions<HookBastionDbContext> options = new DbContextOptionsBuilder<HookBastionDbContext>()
            .UseNpgsql(_postgres.ConnectionString)
            .Options;
        await using HookBastionDbContext db = new(options);
        ApiKey stored = await db.ApiKeys.SingleAsync(
            k => k.KeyId == keyId,
            TestContext.Current.CancellationToken);

        Assert.Equal("cli-test", stored.Name);
        Assert.Equal(["publish", "admin"], stored.Scopes);
        Assert.Equal(32, stored.SecretSha256.Length);
        Assert.DoesNotContain(secret, stored.Name, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeysList_NoSecrets()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:HookBastion"] = _postgres.ConnectionString,
            })
            .Build();
        FakeTimeProvider time = new(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));

        using StringWriter createOutput = new();
        using StringWriter createError = new();
        int createExit = await AdminCommands.RunAsync(
            ["keys", "create", "--name", "list-test", "--scope", "publish"],
            configuration,
            time,
            createOutput,
            createError);
        Assert.Equal(0, createExit);

        string createdKey = createOutput.ToString().Trim();
        string[] parts = createdKey.Split('_', 3);
        string keyId = parts[1];
        string secret = parts[2];

        using StringWriter listOutput = new();
        using StringWriter listError = new();
        int listExit = await AdminCommands.RunAsync(
            ["keys", "list"],
            configuration,
            time,
            listOutput,
            listError);

        Assert.Equal(0, listExit);
        Assert.Equal(string.Empty, listError.ToString());
        string listing = listOutput.ToString();
        Assert.Contains(keyId, listing, StringComparison.Ordinal);
        Assert.Contains("list-test", listing, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, listing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeysRevoke_MarksTheKeyOnce_UnknownKeyFails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int created, string key, _) = await RunAsync(_postgres.ConnectionString, "keys", "create", "--name", "revoke-test", "--scope", "publish");
        Assert.Equal(0, created);
        string keyId = key.Trim().Split('_', 3)[1];

        (int revoked, _, _) = await RunAsync(_postgres.ConnectionString, "keys", "revoke", keyId);
        Assert.Equal(0, revoked);
        await using (HookBastionDbContext db = _postgres.CreateContext())
        {
            Assert.NotNull((await db.ApiKeys.SingleAsync(k => k.KeyId == keyId, ct)).RevokedAt);
        }

        (int unknown, _, string error) = await RunAsync(_postgres.ConnectionString, "keys", "revoke", "nosuchkey");
        Assert.NotEqual(0, unknown);
        Assert.NotEqual(string.Empty, error);
    }

    [Fact]
    public async Task Migrate_EmptyDatabase_CreatesTablesAndRunsTwice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = $"migrate_{Guid.CreateVersion7():N}";
        await using (HookBastionDbContext server = _postgres.CreateContext())
        {
            // The name is made of hex digits above; identifiers cannot be parameters.
#pragma warning disable EF1002
            await server.Database.ExecuteSqlRawAsync($"CREATE DATABASE {name}", ct);
#pragma warning restore EF1002
        }

        string connection = new Npgsql.NpgsqlConnectionStringBuilder(_postgres.ConnectionString) { Database = name }.ConnectionString;
        for (int run = 0; run < 2; run++)
        {
            (int exitCode, _, string error) = await RunAsync(connection, "migrate");
            Assert.Equal(0, exitCode);
            Assert.Equal(string.Empty, error);
        }

        await using HookBastionDbContext db = _postgres.CreateContext(connection);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
        Assert.False(await db.Endpoints.AnyAsync(ct));
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string connection, params string[] args)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:HookBastion"] = connection })
            .Build();
        FakeTimeProvider time = new(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));
        using StringWriter output = new();
        using StringWriter error = new();
        int exitCode = await AdminCommands.RunAsync(args, configuration, time, output, error);
        return (exitCode, output.ToString(), error.ToString());
    }
}
