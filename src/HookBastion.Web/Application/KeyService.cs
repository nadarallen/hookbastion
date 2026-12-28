using System.Diagnostics.CodeAnalysis;
using HookBastion.Core.Keys;
using HookBastion.Data;
using HookBastion.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace HookBastion.Web.Application;

/// <summary>
/// Creates, lists, revokes, and validates API keys (FR-012, SEC-008).
/// </summary>
public sealed class KeyService(HookBastionDbContext db, TimeProvider time)
{
    /// <summary>Longest accepted key name.</summary>
    public const int MaxNameLength = 100;

    // Compared against when the key ID is unknown, so that path does the same work as a wrong secret.
    private static readonly byte[] DummyHash = new byte[32];
    private static readonly TimeSpan LastUsedThrottle = TimeSpan.FromMinutes(1);

    /// <summary>True when the name is non-empty, within length limits, and has no control characters.</summary>
    public static bool IsValidName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Length <= MaxNameLength
        && !name.Any(char.IsControl);

    /// <summary>
    /// Stores a new key and returns the full secret. This is the only time it exists outside the caller.
    /// </summary>
    public async Task<string> CreateAsync(string name, KeyScope scopes, CancellationToken cancellationToken = default)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException("Invalid key name.", nameof(name));
        }

        IReadOnlyList<string> scopeNames = KeyScopeFormat.ToNames(scopes);
        if (scopeNames.Count == 0)
        {
            throw new ArgumentException("At least one scope is required.", nameof(scopes));
        }

        GeneratedApiKey generated = ApiKeyFormat.Generate();
        DateTimeOffset now = time.GetUtcNow();
        db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.CreateVersion7(now),
            KeyId = generated.KeyId,
            Name = name,
            SecretSha256 = generated.SecretHash,
            Scopes = [.. scopeNames],
            CreatedAt = now,
        });
        await db.SaveChangesAsync(cancellationToken);
        return generated.FullKey;
    }

    /// <summary>All keys, oldest first.</summary>
    public Task<List<ApiKey>> ListAsync(CancellationToken cancellationToken = default) =>
        db.ApiKeys.AsNoTracking().OrderBy(k => k.CreatedAt).ThenBy(k => k.KeyId).ToListAsync(cancellationToken);

    /// <summary>Revokes a key; returns false when the key ID is unknown.</summary>
    public async Task<bool> RevokeAsync(string keyId, CancellationToken cancellationToken = default)
    {
        ApiKey? key = await db.ApiKeys.SingleOrDefaultAsync(k => k.KeyId == keyId, cancellationToken);
        if (key is null)
        {
            return false;
        }

        key.RevokedAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Parses, verifies, and checks revocation for a raw API key, updating <c>LastUsedAt</c> at most once a minute.
    /// </summary>
    public async Task<ValidatedKey?> ValidateAsync(string? rawKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawKey) || !ApiKeyFormat.TryParse(rawKey.Trim(), out string keyId, out byte[] hash))
        {
            return null;
        }

        ApiKey? key = await db.ApiKeys.AsNoTracking()
            .SingleOrDefaultAsync(k => k.KeyId == keyId, cancellationToken);
        bool matches = ApiKeyFormat.Verify(key?.SecretSha256 ?? DummyHash, hash);
        if (key is null || !matches || key.RevokedAt is not null)
        {
            return null;
        }

        DateTimeOffset now = time.GetUtcNow();
        DateTimeOffset staleBefore = now - LastUsedThrottle;
        if (key.LastUsedAt is null || key.LastUsedAt <= staleBefore)
        {
            await db.ApiKeys
                .Where(k => k.Id == key.Id && (k.LastUsedAt == null || k.LastUsedAt <= staleBefore))
                .ExecuteUpdateAsync(set => set.SetProperty(k => k.LastUsedAt, now), cancellationToken);
        }

        return new ValidatedKey(key.Id, key.KeyId, key.Scopes);
    }
}

/// <summary>
/// Verified API key identity and scopes.
/// </summary>
public sealed record ValidatedKey(Guid Id, string KeyId, IReadOnlyList<string> Scopes);
