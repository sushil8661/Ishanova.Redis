using System.Buffers.Binary;
using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Serialization;

/// <summary>
/// Fingerprints that turn type or serializer mismatches into cache misses instead of wrongly decoded data (§7.2).
/// </summary>
internal static class Fingerprint
{
    public static uint Of(string text)
    {
        var hash = Hashing.Sha256(Encoding.UTF8.GetBytes(text));
        return BinaryPrimitives.ReadUInt32LittleEndian(hash);
    }

    /// <summary>
    /// A framework-neutral type name. <see cref="Type.FullName"/> embeds assembly-qualified generic arguments
    /// (mscorlib vs System.Private.CoreLib), which would make .NET Framework and .NET 10 applications disagree
    /// about the same type in a shared scope.
    /// </summary>
    public static string StableTypeName(Type type)
    {
        if (type.IsArray)
        {
            var rank = type.GetArrayRank();
            return StableTypeName(type.GetElementType()!) + "[" + new string(',', rank - 1) + "]";
        }

        if (!type.IsGenericType)
        {
            return type.FullName ?? type.Name;
        }

        var definition = type.GetGenericTypeDefinition();
        var builder = new StringBuilder(definition.FullName ?? definition.Name);
        builder.Append('[');
        var arguments = type.GetGenericArguments();
        for (var i = 0; i < arguments.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(StableTypeName(arguments[i]));
        }

        return builder.Append(']').ToString();
    }
}

/// <summary>Caches the fingerprint of <typeparamref name="T"/> once per type.</summary>
internal static class TypeFingerprint<T>
{
    public static readonly uint Value = Fingerprint.Of(Fingerprint.StableTypeName(typeof(T)));
}
