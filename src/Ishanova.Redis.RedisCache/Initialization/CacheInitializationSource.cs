using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Ishanova.Redis.RedisCache;

/// <summary>One record of an initial load: a key, its value and optional per-record options (for example its group).</summary>
/// <typeparam name="T">The value type.</typeparam>
public readonly record struct CacheInitializationRecord<T>(string Key, T Value, CacheEntryOptions? Options = null);

/// <summary>
/// The data of an initial load. Create one with the factory methods of <see cref="CacheInitializationSource"/>; every
/// source is read once, as a stream, so records are never all held in memory by the cache.
/// </summary>
/// <typeparam name="T">The value type.</typeparam>
public sealed class CacheInitializationSource<T>
{
    private readonly Func<CancellationToken, IAsyncEnumerable<CacheInitializationRecord<T>>> _records;

    internal CacheInitializationSource(Func<CancellationToken, IAsyncEnumerable<CacheInitializationRecord<T>>> records)
    {
        _records = records;
    }

    internal IAsyncEnumerable<CacheInitializationRecord<T>> ReadAsync(CancellationToken cancellationToken) => _records(cancellationToken);
}

/// <summary>Factory methods for <see cref="CacheInitializationSource{T}"/>.</summary>
public static class CacheInitializationSource
{
    /// <summary>Records from an in-memory or lazily evaluated collection.</summary>
    /// <param name="items">The items.</param>
    /// <param name="keySelector">The cache key of an item.</param>
    /// <param name="optionsSelector">Per-item options, for example <c>item =&gt; new CacheEntryOptions { Group = "region:" + item.Region }</c>; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromItems<T>(IEnumerable<T> items, Func<T, string> keySelector, Func<T, CacheEntryOptions?>? optionsSelector = null)
    {
        ThrowIfNull(items, nameof(items));
        ThrowIfNull(keySelector, nameof(keySelector));
        return new CacheInitializationSource<T>(token => FromEnumerable(items, item => new CacheInitializationRecord<T>(keySelector(item), item, optionsSelector?.Invoke(item)), token));
    }

    /// <summary>Records from key/value pairs, such as a <see cref="Dictionary{TKey, TValue}"/>.</summary>
    /// <param name="entries">The keys and values.</param>
    /// <param name="options">Options for every entry; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromDictionary<T>(IEnumerable<KeyValuePair<string, T>> entries, CacheEntryOptions? options = null)
    {
        ThrowIfNull(entries, nameof(entries));
        return new CacheInitializationSource<T>(token => FromEnumerable(entries, entry => new CacheInitializationRecord<T>(entry.Key, entry.Value, options), token));
    }

    /// <summary>Ready-made records.</summary>
    /// <param name="records">The records.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromRecords<T>(IEnumerable<CacheInitializationRecord<T>> records)
    {
        ThrowIfNull(records, nameof(records));
        return new CacheInitializationSource<T>(token => FromEnumerable(records, record => record, token));
    }

    /// <summary>Records from an asynchronous stream, such as a database reader or a paged API.</summary>
    /// <param name="items">The stream; enumerated once, with the load's cancellation token.</param>
    /// <param name="keySelector">The cache key of an item.</param>
    /// <param name="optionsSelector">Per-item options; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromAsyncEnumerable<T>(IAsyncEnumerable<T> items, Func<T, string> keySelector, Func<T, CacheEntryOptions?>? optionsSelector = null)
    {
        ThrowIfNull(items, nameof(items));
        ThrowIfNull(keySelector, nameof(keySelector));
        return new CacheInitializationSource<T>(token => Select(items, item => new CacheInitializationRecord<T>(keySelector(item), item, optionsSelector?.Invoke(item)), token));
    }

    /// <summary>
    /// Records produced by your own loading code, called once when the load starts (for example a query that streams rows).
    /// </summary>
    /// <param name="loader">Returns the records; receives the load's cancellation token.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromLoader<T>(Func<CancellationToken, IAsyncEnumerable<CacheInitializationRecord<T>>> loader)
    {
        ThrowIfNull(loader, nameof(loader));
        return new CacheInitializationSource<T>(loader);
    }

    /// <summary>Records produced by your own loading code that returns them all at once.</summary>
    /// <param name="loader">Returns the records; receives the load's cancellation token.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromLoader<T>(Func<CancellationToken, ValueTask<IEnumerable<CacheInitializationRecord<T>>>> loader)
    {
        ThrowIfNull(loader, nameof(loader));
        return new CacheInitializationSource<T>(token => FromLoaded(loader, token));
    }

    /// <summary>
    /// Records read page by page: <paramref name="loadPage"/> is called with page indexes 0, 1, 2, … until it returns an
    /// empty page. Suits paged database queries and APIs: only one page is in memory at a time.
    /// </summary>
    /// <param name="loadPage">Loads one page.</param>
    /// <param name="keySelector">The cache key of an item.</param>
    /// <param name="optionsSelector">Per-item options; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromPages<T>(
        Func<int, CancellationToken, ValueTask<IReadOnlyCollection<T>>> loadPage,
        Func<T, string> keySelector,
        Func<T, CacheEntryOptions?>? optionsSelector = null)
    {
        ThrowIfNull(loadPage, nameof(loadPage));
        ThrowIfNull(keySelector, nameof(keySelector));
        return new CacheInitializationSource<T>(token => FromPaged(loadPage, item => new CacheInitializationRecord<T>(keySelector(item), item, optionsSelector?.Invoke(item)), token));
    }

    /// <summary>
    /// Records from a UTF-8 JSON array (<c>[ {...}, {...} ]</c>), deserialized one element at a time, so arrays larger
    /// than memory can be loaded. The stream is not disposed.
    /// </summary>
    /// <param name="utf8Json">The JSON stream.</param>
    /// <param name="keySelector">The cache key of an element.</param>
    /// <param name="optionsSelector">Per-element options; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <param name="serializerOptions">Options for reading the JSON; <see langword="null"/> uses <see cref="JsonSerializerOptions.Default"/> semantics (case-sensitive).</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromJson<T>(
        Stream utf8Json,
        Func<T, string> keySelector,
        Func<T, CacheEntryOptions?>? optionsSelector = null,
        JsonSerializerOptions? serializerOptions = null)
    {
        ThrowIfNull(utf8Json, nameof(utf8Json));
        ThrowIfNull(keySelector, nameof(keySelector));
        return new CacheInitializationSource<T>(token => FromJsonArray(() => utf8Json, ownsStream: false, keySelector, optionsSelector, serializerOptions, token));
    }

    /// <summary>
    /// Records from a UTF-8 JSON object whose property names are the keys (<c>{ "key1": {...}, "key2": {...} }</c>).
    /// The object is read whole, so it must fit in memory; use a JSON array with <see cref="FromJson{T}"/> for very large data.
    /// The stream is not disposed.
    /// </summary>
    /// <param name="utf8Json">The JSON stream.</param>
    /// <param name="options">Options for every entry; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <param name="serializerOptions">Options for reading the JSON.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromJsonObject<T>(Stream utf8Json, CacheEntryOptions? options = null, JsonSerializerOptions? serializerOptions = null)
    {
        ThrowIfNull(utf8Json, nameof(utf8Json));
        return new CacheInitializationSource<T>(token => FromJsonDictionary<T>(utf8Json, options, serializerOptions, token));
    }

    /// <summary>Records from a JSON array file, streamed (see <see cref="FromJson{T}"/>). The file is opened when the load starts.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="keySelector">The cache key of an element.</param>
    /// <param name="optionsSelector">Per-element options; <see langword="null"/> uses <see cref="CacheInitializationOptions.EntryOptions"/>.</param>
    /// <param name="serializerOptions">Options for reading the JSON.</param>
    /// <returns>The source.</returns>
    public static CacheInitializationSource<T> FromJsonFile<T>(
        string path,
        Func<T, string> keySelector,
        Func<T, CacheEntryOptions?>? optionsSelector = null,
        JsonSerializerOptions? serializerOptions = null)
    {
        if (string.IsNullOrEmpty(path))
        {
            throw new ArgumentException("A file path is required.", nameof(path));
        }

        ThrowIfNull(keySelector, nameof(keySelector));
        return new CacheInitializationSource<T>(token => FromJsonArray(
            () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan),
            ownsStream: true,
            keySelector,
            optionsSelector,
            serializerOptions,
            token));
    }

    private static async IAsyncEnumerable<CacheInitializationRecord<T>> FromEnumerable<TItem, T>(
        IEnumerable<TItem> items,
        Func<TItem, CacheInitializationRecord<T>> select,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return select(item);
        }
    }

    private static async IAsyncEnumerable<CacheInitializationRecord<T>> Select<T>(
        IAsyncEnumerable<T> items,
        Func<T, CacheInitializationRecord<T>> select,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return select(item);
        }
    }

    private static async IAsyncEnumerable<CacheInitializationRecord<T>> FromLoaded<T>(
        Func<CancellationToken, ValueTask<IEnumerable<CacheInitializationRecord<T>>>> loader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var records = await loader(cancellationToken).ConfigureAwait(false) ?? Array.Empty<CacheInitializationRecord<T>>();
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
    }

    private static async IAsyncEnumerable<CacheInitializationRecord<T>> FromPaged<T>(
        Func<int, CancellationToken, ValueTask<IReadOnlyCollection<T>>> loadPage,
        Func<T, CacheInitializationRecord<T>> select,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var page = 0; ; page++)
        {
            var items = await loadPage(page, cancellationToken).ConfigureAwait(false);
            if (items is null || items.Count == 0)
            {
                yield break;
            }

            foreach (var item in items)
            {
                yield return select(item);
            }
        }
    }

    private static async IAsyncEnumerable<CacheInitializationRecord<T>> FromJsonArray<T>(
        Func<Stream> open,
        bool ownsStream,
        Func<T, string> keySelector,
        Func<T, CacheEntryOptions?>? optionsSelector,
        JsonSerializerOptions? serializerOptions,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var stream = open();
        try
        {
            await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<T>(stream, serializerOptions, cancellationToken).ConfigureAwait(false))
            {
                if (item is null)
                {
                    throw new JsonException("The JSON array contains a null element; initial-load records cannot be null.");
                }

                yield return new CacheInitializationRecord<T>(keySelector(item), item, optionsSelector?.Invoke(item));
            }
        }
        finally
        {
            if (ownsStream)
            {
                stream.Dispose();
            }
        }
    }

    private static async IAsyncEnumerable<CacheInitializationRecord<T>> FromJsonDictionary<T>(
        Stream utf8Json,
        CacheEntryOptions? options,
        JsonSerializerOptions? serializerOptions,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var entries = await JsonSerializer.DeserializeAsync<Dictionary<string, T>>(utf8Json, serializerOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("The JSON document is null; expected an object whose property names are cache keys.");
        foreach (var entry in entries)
        {
            yield return new CacheInitializationRecord<T>(entry.Key, entry.Value, options);
        }
    }

    private static void ThrowIfNull(object? value, string name)
    {
        if (value is null)
        {
            throw new ArgumentNullException(name);
        }
    }
}
