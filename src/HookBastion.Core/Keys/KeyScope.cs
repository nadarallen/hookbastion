namespace HookBastion.Core.Keys;

/// <summary>
/// Permissions granted to an API key.
/// </summary>
[Flags]
public enum KeyScope
{
    /// <summary>
    /// No permissions.
    /// </summary>
    None = 0,

    /// <summary>
    /// Allows publishing webhook messages.
    /// </summary>
    Publish = 1,

    /// <summary>
    /// Allows administrative operations such as managing endpoints and API keys.
    /// </summary>
    Admin = 2,
}

/// <summary>
/// Parses and formats <see cref="KeyScope"/> values using their canonical lowercase names.
/// </summary>
public static class KeyScopeFormat
{
    private const string PublishName = "publish";
    private const string AdminName = "admin";

    /// <summary>
    /// Parses a single canonical lowercase scope name.
    /// </summary>
    /// <remarks>
    /// Rejects numeric strings, empty strings, and non-lowercase names to prevent ambiguous inputs.
    /// </remarks>
    public static KeyScope Parse(string? value)
    {
        return value switch
        {
            PublishName => KeyScope.Publish,
            AdminName => KeyScope.Admin,
            _ => throw new ArgumentException($"Unknown key scope '{value}'.", nameof(value)),
        };
    }

    /// <summary>
    /// Formats a <see cref="KeyScope"/> value into its canonical lowercase names.
    /// </summary>
    public static IReadOnlyList<string> ToNames(KeyScope scope)
    {
        if ((scope & ~(KeyScope.Publish | KeyScope.Admin)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown key scope flag.");
        }

        var names = new List<string>(2);
        if (scope.HasFlag(KeyScope.Publish))
        {
            names.Add(PublishName);
        }

        if (scope.HasFlag(KeyScope.Admin))
        {
            names.Add(AdminName);
        }

        return names;
    }

    /// <summary>
    /// Formats a <see cref="KeyScope"/> value as a comma-separated string of canonical lowercase names.
    /// </summary>
    public static string Format(KeyScope scope)
    {
        var names = ToNames(scope);
        return names.Count == 0
            ? throw new ArgumentException("Scope must include at least one permission.", nameof(scope))
            : string.Join(',', names);
    }
}
