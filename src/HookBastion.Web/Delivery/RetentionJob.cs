using HookBastion.Core.Delivery;
using HookBastion.Data;
using HookBastion.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Configuration options for outbox retention.
/// </summary>
public sealed class RetentionOptions
{
    /// <summary>
    /// Gets or sets the number of days to retain completed deliveries and messages. Defaults to 7.
    /// </summary>
    public int Days { get; set; } = 7;

    /// <summary>
    /// Validates that retention settings are within allowed bounds.
    /// </summary>
    public void Validate()
    {
        if (Days < 1)
        {
            throw new InvalidOperationException("Retention:Days must be at least 1.");
        }
    }
}

/// <summary>
/// Purges completed deliveries (and their attempts) and orphaned messages older than <see cref="RetentionOptions.Days"/>.
/// </summary>
public sealed class RetentionJob(
    IServiceScopeFactory scopeFactory,
    RetentionOptions options,
    TimeProvider timeProvider)
{
    private const int BatchSize = 500;

    /// <summary>
    /// Deletes expired final-state deliveries and orphaned messages in batches.
    /// </summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        DateTimeOffset cutoff = timeProvider.GetUtcNow().AddDays(-options.Days);
        int totalDeleted = 0;

        while (!ct.IsCancellationRequested)
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();

            int deleted = await db.Deliveries
                .Where(d => (d.Status == DeliveryStatus.Succeeded
                        || d.Status == DeliveryStatus.DeadLettered
                        || d.Status == DeliveryStatus.Cancelled)
                    && d.CompletedAt != null
                    && d.CompletedAt < cutoff)
                .OrderBy(d => d.Id)
                .Take(BatchSize)
                .ExecuteDeleteAsync(ct);

            totalDeleted += deleted;
            if (deleted < BatchSize)
            {
                break;
            }
        }

        while (!ct.IsCancellationRequested)
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();

            int deleted = await db.Messages
                .Where(m => m.CreatedAt < cutoff && !db.Deliveries.Any(d => d.MessageId == m.Id))
                .OrderBy(m => m.Id)
                .Take(BatchSize)
                .ExecuteDeleteAsync(ct);

            totalDeleted += deleted;
            if (deleted < BatchSize)
            {
                break;
            }
        }

        return totalDeleted;
    }
}
