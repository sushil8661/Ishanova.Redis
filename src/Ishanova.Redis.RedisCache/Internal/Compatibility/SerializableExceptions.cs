#if NETFRAMEWORK
using System.Runtime.Serialization;

// .NET Framework serializes exceptions that cross AppDomain boundaries (classic ASP.NET, WCF, remoting). A
// non-serializable exception there turns into a SerializationException that hides the original failure, so on the
// net462 target every library exception supports binary serialization. Modern .NET deprecated this mechanism
// (SYSLIB0051), which is why it is compiled for .NET Framework only.
namespace Ishanova.Redis.RedisCache;

[Serializable]
public abstract partial class RedisCacheException
{
    private protected RedisCacheException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
    }
}

[Serializable]
public sealed partial class CacheConfigurationException
{
    private CacheConfigurationException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
    }
}

[Serializable]
public sealed partial class CacheFactoryTimeoutException
{
    private CacheFactoryTimeoutException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
        Timeout = (TimeSpan)info.GetValue(nameof(Timeout), typeof(TimeSpan))!;
    }

    /// <inheritdoc />
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(Timeout), Timeout);
    }
}

[Serializable]
public sealed partial class CacheInvalidationException
{
    private CacheInvalidationException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
        FailedTags = (string[]?)info.GetValue(nameof(FailedTags), typeof(string[])) ?? Array.Empty<string>();
        SucceededTags = (string[]?)info.GetValue(nameof(SucceededTags), typeof(string[])) ?? Array.Empty<string>();
    }

    /// <inheritdoc />
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(FailedTags), new List<string>(FailedTags).ToArray());
        info.AddValue(nameof(SucceededTags), new List<string>(SucceededTags).ToArray());
    }
}

[Serializable]
public sealed partial class CacheReentrancyException
{
    private CacheReentrancyException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
        Key = info.GetString(nameof(Key)) ?? string.Empty;
    }

    /// <inheritdoc />
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(Key), Key);
    }
}

[Serializable]
public sealed partial class CacheSourceOverloadedException
{
    private CacheSourceOverloadedException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
        WhileDegraded = info.GetBoolean(nameof(WhileDegraded));
        QueueTimeout = (TimeSpan)info.GetValue(nameof(QueueTimeout), typeof(TimeSpan))!;
    }

    /// <inheritdoc />
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(WhileDegraded), WhileDegraded);
        info.AddValue(nameof(QueueTimeout), QueueTimeout);
    }
}

[Serializable]
public sealed partial class CacheUnavailableException
{
    private CacheUnavailableException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
        IsOutcomeUnknown = info.GetBoolean(nameof(IsOutcomeUnknown));
        Reason = (CacheFailureReason)info.GetInt32(nameof(Reason));
    }

    /// <inheritdoc />
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(IsOutcomeUnknown), IsOutcomeUnknown);
        info.AddValue(nameof(Reason), (int)Reason);
    }
}

[Serializable]
public sealed partial class CacheWriteException
{
    private CacheWriteException(SerializationInfo info, StreamingContext context)
        : base(info, context)
    {
        WriteResult = (CacheWriteResult)info.GetValue(nameof(WriteResult), typeof(CacheWriteResult))!;
    }

    /// <inheritdoc />
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(WriteResult), WriteResult);
    }
}

/// <summary>Serializable so that <see cref="CacheWriteException"/> can carry it across AppDomains.</summary>
[Serializable]
public sealed partial class CacheWriteResult
{
}
#endif
