using System.Data.Common;
using System.Globalization;
using HookBastion.Core.Keys;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Application;
using Microsoft.EntityFrameworkCore;

namespace HookBastion.Web.Cli;

/// <summary>
/// The <c>migrate</c> and <c>keys</c> admin commands (API_CONTRACTS §6, FR-012).
/// Exit codes: 0 success, 1 failure, 2 usage error.
/// </summary>
public static class AdminCommands
{
    private const int Success = 0;
    private const int Failure = 1;
    private const int UsageError = 2;

    private const string Usage = """
        usage:
          migrate
          keys create --name <name> --scope <publish|admin>[,...]
          keys list
          keys revoke <keyId>
        """;

    /// <summary>A first argument that is not a <c>--setting</c> means an admin command, not the web server.</summary>
    public static bool IsAdminInvocation(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Length > 0 && !args[0].StartsWith('-');
    }

    /// <summary>Runs one command using the host's usual configuration sources.</summary>
    public static Task<int> RunAsync(string[] args) =>
        RunAsync(args, WebApplication.CreateBuilder().Configuration, TimeProvider.System, Console.Out, Console.Error);

    /// <summary>Runs one command; output streams and configuration are injected for tests.</summary>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, TimeProvider time, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        Func<IServiceProvider, TextWriter, TextWriter, Task<int>>? command = Parse(args);
        if (command is null)
        {
            await error.WriteLineAsync(Usage);
            return UsageError;
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(DataServiceCollectionExtensions.ConnectionStringName)))
        {
            await error.WriteLineAsync("error: ConnectionStrings__HookBastion is not set.");
            return Failure;
        }

        ServiceCollection services = new();
        services.AddSingleton(configuration);
        services.AddSingleton(time);
        services.AddHookBastionData();
        services.AddScoped<KeyService>();

        try
        {
            await using ServiceProvider provider = services.BuildServiceProvider();
            await using AsyncServiceScope scope = provider.CreateAsyncScope();
            return await command(scope.ServiceProvider, output, error);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // Only the type: exception messages can repeat connection details.
            await error.WriteLineAsync($"error: database operation failed ({ex.GetType().Name}).");
            return Failure;
        }
    }

    private static Func<IServiceProvider, TextWriter, TextWriter, Task<int>>? Parse(string[] args) => args switch
    {
        ["migrate"] => MigrateAsync,
        ["keys", "list"] => ListAsync,
        ["keys", "revoke", var keyId] => (services, _, error) => RevokeAsync(services, keyId, error),
        ["keys", "create", .. var options] => ParseCreate(options),
        _ => null,
    };

    private static Func<IServiceProvider, TextWriter, TextWriter, Task<int>>? ParseCreate(string[] options)
    {
        (string? name, string? rawScopes) = options switch
        {
            ["--name", var n, "--scope", var s] => (n, s),
            ["--scope", var s, "--name", var n] => (n, s),
            _ => (null, null),
        };
        if (!KeyService.IsValidName(name) || string.IsNullOrWhiteSpace(rawScopes))
        {
            return null;
        }

        KeyScope scopes = KeyScope.None;
        try
        {
            foreach (string part in rawScopes.Split(','))
            {
                scopes |= KeyScopeFormat.Parse(part);
            }
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (scopes == KeyScope.None)
        {
            return null;
        }

        return async (services, output, _) =>
        {
            await output.WriteLineAsync(await services.GetRequiredService<KeyService>().CreateAsync(name, scopes));
            return Success;
        };
    }

    private static async Task<int> MigrateAsync(IServiceProvider services, TextWriter output, TextWriter error)
    {
        await services.GetRequiredService<HookBastionDbContext>().Database.MigrateAsync();
        await output.WriteLineAsync("Database is up to date.");
        return Success;
    }

    private static async Task<int> ListAsync(IServiceProvider services, TextWriter output, TextWriter error)
    {
        await output.WriteLineAsync("keyId\tname\tscopes\tcreatedAt\tlastUsedAt\trevokedAt");
        foreach (ApiKey key in await services.GetRequiredService<KeyService>().ListAsync())
        {
            await output.WriteLineAsync(string.Join('\t',
                key.KeyId, key.Name, string.Join(',', key.Scopes),
                Format(key.CreatedAt), Format(key.LastUsedAt), Format(key.RevokedAt)));
        }

        return Success;
    }

    private static async Task<int> RevokeAsync(IServiceProvider services, string keyId, TextWriter error)
    {
        if (await services.GetRequiredService<KeyService>().RevokeAsync(keyId))
        {
            return Success;
        }

        await error.WriteLineAsync("error: unknown key ID.");
        return Failure;
    }

    private static string Format(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "-";
}
