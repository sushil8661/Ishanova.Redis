namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>Argument validation that maps to the inbox throw helpers where they exist.</summary>
internal static class Guard
{
    public static void NotNull(object? value, string parameterName)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(value, parameterName);
#else
        if (value is null)
        {
            throw new ArgumentNullException(parameterName);
        }
#endif
    }

    public static void NotNullOrWhiteSpace(string? value, string parameterName)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
#else
        if (value is null)
        {
            throw new ArgumentNullException(parameterName);
        }

        if (value.Trim().Length == 0)
        {
            throw new ArgumentException("The value cannot be empty or whitespace.", parameterName);
        }
#endif
    }

    // UTF-8 replacement fallback aliases distinct malformed tenant IDs with each other and U+FFFD.
    private static readonly System.Text.UTF8Encoding s_strictUtf8 = new(false, true);

    public static void Tenant(string value, string parameterName)
    {
        NotNullOrWhiteSpace(value, parameterName);
        _ = s_strictUtf8.GetByteCount(value);
    }

    public static void NotDisposed(bool disposed, object instance)
    {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(disposed, instance);
#else
        if (disposed)
        {
            throw new ObjectDisposedException(instance.GetType().FullName);
        }
#endif
    }
}
