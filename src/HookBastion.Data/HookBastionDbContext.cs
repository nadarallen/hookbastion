using System.Text;
using HookBastion.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace HookBastion.Data;

/// <summary>
/// EF Core database context for the HookBastion data model.
/// </summary>
public sealed class HookBastionDbContext(DbContextOptions<HookBastionDbContext> options) : DbContext(options)
{
    /// <summary>API keys used to authenticate publish and admin requests.</summary>
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    /// <summary>Registered webhook subscriber endpoints.</summary>
    public DbSet<Endpoint> Endpoints => Set<Endpoint>();

    /// <summary>Published webhook messages.</summary>
    public DbSet<Message> Messages => Set<Message>();

    /// <summary>Per-endpoint delivery jobs for published messages.</summary>
    public DbSet<Delivery> Deliveries => Set<Delivery>();

    /// <summary>Individual HTTP delivery attempt logs.</summary>
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(HookBastionDbContext).Assembly);

        // PostgreSQL folds unquoted identifiers to lower case, so snake_case keeps queries readable.
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }
    }

    private static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch) && i > 0 && !char.IsUpper(name[i - 1]) && !char.IsDigit(name[i - 1]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(ch));
        }

        return builder.ToString();
    }
}
