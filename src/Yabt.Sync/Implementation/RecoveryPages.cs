using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

/// <summary>
/// Single-owner, copy-on-write B+ tree under the archive mutation lock.
/// The root is the only mutable object. Each branch maps the smallest ordinal
/// key in a child to an immutable page. A batch rewrites only touched ranges.
/// The tree records target bytes, never source equality or unit completion.
/// </summary>
internal sealed class RecoveryPages : IDisposable
{
    private const int PageRows = 256;
    private const int MaximumPageBytes = 1 << 20;
    private const int MaximumRootBytes = 4096;
    private const int MaximumLevel = 16;
    private const int LargeObjectBytes = 256 << 20;
    private const string Schema = "yabt.recovery.v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IArchiveMutableObjectStore _store;
    private readonly string _binding;
    private readonly string _prefix;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private readonly TemporaryIndex _index;
    private readonly DiskDictionary<CachedPage> _cache;
    private readonly DiskDictionary<string> _retired;
    private readonly CachedPage?[] _hot = new CachedPage[MaximumLevel + 1];
    private readonly SortedDictionary<string, Entry> _pending = new(StringComparer.Ordinal);
    private int _pendingBytes;
    private long _lastFlush;
    private bool _initialized;
    private bool _disabled;
    private bool _failed;
    private Root? _root;
    private string? _rootHash;

    internal RecoveryPages
    (
        IArchiveMutableObjectStore store,
        string binding,
        TimeProvider timeProvider,
        ILogger? logger = null
    )
    {
        if (!IsSha256(binding)) { throw new ArgumentException("Expected SHA-256 binding.", nameof(binding)); }
        _store = store;
        _binding = binding;
        _prefix = $".yabt-tmp/recovery-v1/{binding}";
        _clock = timeProvider;
        _logger = logger;
        _lastFlush = timeProvider.GetTimestamp();
        _index = TemporaryIndex.Create();
        _cache = _index.CreateDictionary<CachedPage>();
        _retired = _index.CreateDictionary<string>();
    }

    private string RootKey => $"{_prefix}/root.json";
    private string PageKey(Pointer pointer) => $"{_prefix}/{pointer.Id:N}.json";

    public void Dispose()
    {
        _logger?.LogTrace(nameof(Dispose));
        _retired.Dispose();
        _cache.Dispose();
        _index.Dispose();
    }

    internal async Task<RecoveryDigest?> FindAsync(string key, CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(FindAsync));
        cancellationToken.ThrowIfCancellationRequested();
        if (_pending.Count != 0 && IsFlushDue()) { await FlushAsync(cancellationToken); }
        if (_pending.TryGetValue(key, out var item)) { return item.Digest; }
        await InitializeAsync(cancellationToken);
        if (_root is null) { return null; }
        var pointer = _root.Pointer;
        for (var level = _root.Level; level >= 0; level--)
        {
            var page = await ReadPageAsync(pointer, level, cancellationToken);
            if (page is null) { return null; }
            var entry = page.Rows[Floor(page.Rows, key)];
            if (level == 0) { return key == entry.Key ? entry.Digest : null; }
            pointer = entry.Child!;
        }
        return null;
    }

    internal async Task RecordAsync(string key, RecoveryDigest digest, CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(RecordAsync));
        cancellationToken.ThrowIfCancellationRequested();
        if (_disabled) { return; }
        if (ObjectPath.Parse(key).IsRoot || !digest.IsValid())
        {
            throw new YabtSyncException("Cannot record incomplete target recovery evidence.");
        }

        // Bound both the input allocation and the actual serialized bytes.
        // JSON silently replaces invalid UTF-16. Never persist aliases.
        if ((long)key.Length + digest.Version.Length > MaximumPageBytes / 16)
        {
            throw new YabtSyncException("A recovery key or version exceeds the maximum supported size.");
        }
        _ = StrictUtf8.GetByteCount(key);
        _ = StrictUtf8.GetByteCount(digest.Version);
        var item = new Entry(key, digest);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item, Json).Length + 1;
        if (bytes > MaximumPageBytes / 16)
        {
            throw new YabtSyncException("A recovery record exceeds the maximum supported size.");
        }
        if (_pendingBytes + bytes > MaximumPageBytes)
        {
            await FlushAsync(cancellationToken);
            if (_disabled) { return; }
        }
        _pending[key] = item;
        _pendingBytes += bytes;
        if (_pending.Count >= PageRows || digest.Length >= LargeObjectBytes || IsFlushDue())
        {
            await FlushAsync(cancellationToken);
        }
    }

    private bool IsFlushDue() => _clock.GetElapsedTime(_lastFlush) >= TimeSpan.FromSeconds(30);

    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(FlushAsync));
        if (_failed || _pending.Count == 0) { return; }
        cancellationToken.ThrowIfCancellationRequested();
        await InitializeAsync(cancellationToken);
        if (!_disabled)
        {
            // A failed publication must never trigger another write in a finally
            // block, nor permit pruning pages the current root may still need.
            _failed = true;
            var level = _root?.Level ?? 0;
            var branches = await MergeAsync(_root?.Pointer, level, [.. _pending.Values], cancellationToken);
            while (branches.Count > 1)
            {
                if (++level > MaximumLevel) { throw new YabtSyncException("Recovery index is too deep."); }
                branches = await WritePagesAsync(level, branches, cancellationToken);
            }
            await PublishAsync(new(Schema, _binding, level, branches[0].Child!), cancellationToken);
            _failed = false;
        }
        _pending.Clear();
        _pendingBytes = 0;
        _lastFlush = _clock.GetTimestamp();
    }

    /// <summary>
    /// Call after successful manifest and history publication, still under the
    /// lock. Never list or sweep unknown objects or pages from failed batches.
    /// </summary>
    internal async Task PruneAsync(CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(PruneAsync));
        if (_failed || _disabled || _pending.Count != 0) { return; }
        try
        {
            foreach (var (key, hash) in _retired.Enumerate(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _store.TryDeleteIfContentHashMatchesAsync(key, hash, cancellationToken);
            }
            _retired.Clear();
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger?.LogDebug(ex, "Leaving superseded recovery pages in place after cleanup failed.");
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(InitializeAsync));
        if (_initialized) { return; }
        if (await _store.ExistsAsync(RootKey, cancellationToken))
        {
            var bytes = await ReadAsync(RootKey, MaximumRootBytes, cancellationToken);
            var envelope = bytes is null ? null : Decode<Envelope>(bytes);
            if (envelope?.Root is { Schema: Schema, Level: >= 0 and <= MaximumLevel } root &&
                root.Binding == _binding && IsValidPointer(root.Pointer) &&
                envelope.Checksum == Checksum(JsonSerializer.SerializeToUtf8Bytes(root, Json)))
            {
                _root = root;
                _rootHash = ArchiveHash.Compute(bytes!);
            }
            else
            {
                // A foreign, unknown or corrupt root is never a basis for a
                // conditional publication. Leave it untouched for inspection.
                _logger?.LogWarning("Ignoring invalid recovery root and preserving its contents.");
                _disabled = true;
            }
        }
        _initialized = true;
    }

    private async Task PublishAsync(Root root, CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(PublishAsync));
        var envelope = new Envelope(root, Checksum(JsonSerializer.SerializeToUtf8Bytes(root, Json)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        using var content = new MemoryStream(bytes, writable: false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (_rootHash is null)
            {
                await _store.UploadAsync
                (
                    RootKey, content, "application/json", ArchiveManifestStore.EmptyMetadata, cancellationToken
                );
            }
            else if (!await _store.TryReplaceIfContentHashMatchesAsync
            (
                RootKey, _rootHash, content, "application/json",
                ArchiveManifestStore.EmptyMetadata, cancellationToken
            ))
            {
                throw new YabtSyncException("The recovery root changed during publication.");
            }
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A lost response is successful only if our exact new root (including
            // its fresh, never reused page ID) was installed.
            var current = await ReadAsync(RootKey, MaximumRootBytes, cancellationToken);
            if (!bytes.AsSpan().SequenceEqual(current)) { throw; }
        }
        _root = root;
        _rootHash = ArchiveHash.Compute(bytes);
    }

    private async Task<List<Entry>> MergeAsync
    (
        Pointer? pointer,
        int level,
        Entry[] updates,
        CancellationToken cancellationToken
    )
    {
        _logger?.LogTrace(nameof(MergeAsync));
        var page = pointer is null ? null : await ReadPageAsync(pointer, level, cancellationToken);
        if (page is null)
        {
            // Newly populated or unreadable range. Rebuild only from proofs
            // supplied by the caller and preserve the original tree height.
            var created = await WritePagesAsync(0, [.. updates], cancellationToken);
            for (var i = 1; i <= level; i++)
            {
                created = await WritePagesAsync(i, created, cancellationToken);
            }
            return created;
        }

        var rows = page.Rows;
        List<Entry> result = [];
        if (level == 0)
        {
            if (rows.Length == PageRows && string.CompareOrdinal(rows[^1].Key, updates[0].Key) < 0)
            {
                // Preserve a full preceding leaf on sequential appends.
                result.Add(new(rows[0].Key, Child: pointer));
                result.AddRange(await WritePagesAsync(0, [.. updates], cancellationToken));
                return result;
            }
            var sorted = new SortedDictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var row in rows) { sorted.Add(row.Key, row); }
            foreach (var update in updates) { sorted[update.Key] = update; }
            result.AddRange(sorted.Values);
        }
        else
        {
            // Partition a sorted batch once, descending once per affected child.
            var next = 0;
            for (var i = 0; i < rows.Length; i++)
            {
                var start = next;
                while (next < updates.Length &&
                    (i + 1 == rows.Length || string.CompareOrdinal(updates[next].Key, rows[i + 1].Key) < 0))
                {
                    next++;
                }
                if (start == next) { result.Add(rows[i]); }
                else
                {
                    result.AddRange(await MergeAsync
                    (
                        rows[i].Child, level - 1, updates[start..next], cancellationToken
                    ));
                }
            }
        }
        _retired.Add(PageKey(page.Pointer), page.ContentHash);
        _cache.Remove(CacheKey(page.Pointer, level));
        return await WritePagesAsync(level, result, cancellationToken);
    }

    private async Task<List<Entry>> WritePagesAsync
    (
        int level,
        List<Entry> entries,
        CancellationToken cancellationToken
    )
    {
        _logger?.LogTrace(nameof(WritePagesAsync));
        List<Entry> branches = [];
        var offset = 0;
        while (offset < entries.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = entries.Count - offset;
            var count = remaining <= PageRows ? remaining : Math.Min(PageRows, remaining / 2);
            byte[] bytes;
            Entry[] rows;
            while (true)
            {
                rows = new Entry[count];
                entries.CopyTo(offset, rows, 0, count);
                bytes = JsonSerializer.SerializeToUtf8Bytes(new Page(_binding, level, rows), Json);
                if (bytes.Length <= MaximumPageBytes) { break; }
                if (count == 1) { throw new YabtSyncException("Recovery page size exceeded."); }
                count /= 2;
            }
            var pointer = new Pointer(Guid.NewGuid(), Checksum(bytes));
            using var content = new MemoryStream(bytes, writable: false);
            await _store.UploadAsync
            (
                PageKey(pointer), content, "application/json", ArchiveManifestStore.EmptyMetadata, cancellationToken
            );
            Cache(level, new(pointer, rows, ArchiveHash.Compute(bytes)));
            branches.Add(new(rows[0].Key, Child: pointer));
            offset += count;
        }
        return branches;
    }

    private async Task<CachedPage?> ReadPageAsync(Pointer pointer, int level, CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(ReadPageAsync));
        if (_hot[level] is { } hot && hot.Pointer == pointer) { return hot.Rows.Length == 0 ? null : hot; }
        if (_cache.TryGetValue(CacheKey(pointer, level), out var cached))
        {
            _hot[level] = cached;
            return cached.Rows.Length == 0 ? null : cached;
        }

        var bytes = await ReadAsync(PageKey(pointer), MaximumPageBytes, cancellationToken);
        if (bytes is null || Checksum(bytes) != pointer.Checksum ||
            Decode<Page>(bytes) is not { Rows.Length: > 0 and <= PageRows } page ||
            page.Binding != _binding || page.Level != level ||
            !ValidEntries(page.Rows, level))
        {
            _logger?.LogWarning("Discarding a missing or invalid range of target recovery evidence.");
            // Avoid retrying one broken page for every object it used to cover.
            Cache(level, new(pointer, [], string.Empty));
            return null;
        }
        var loaded = new CachedPage(pointer, page.Rows, ArchiveHash.Compute(bytes));
        Cache(level, loaded);
        return loaded;
    }

    private void Cache(int level, CachedPage page)
    {
        _logger?.LogTrace(nameof(Cache));
        _hot[level] = page;
        _cache[CacheKey(page.Pointer, level)] = page;
    }

    private static string CacheKey(Pointer pointer, int level) => $"{level}/{pointer.Id:N}/{pointer.Checksum}";

    private async Task<byte[]?> ReadAsync(string key, int limit, CancellationToken cancellationToken)
    {
        _logger?.LogTrace(nameof(ReadAsync));
        try
        {
            await using var opened = await _store.OpenReadAsync(key, cancellationToken);
            return await SmallDocument.ReadAllBytesAsync(opened.Content, limit, key, cancellationToken);
        }
        catch (InvalidDataException) { return null; }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _store.ExistsAsync(key, cancellationToken)) { return null; }
            throw;
        }
    }

    private static int Floor(Entry[] rows, string key)
    {
        var first = 0;
        var past = rows.Length;
        while (first + 1 < past)
        {
            var mid = (first + past) / 2;
            if (string.CompareOrdinal(rows[mid].Key, key) <= 0) { first = mid; }
            else { past = mid; }
        }
        return first;
    }

    private static bool ValidEntries(Entry[] rows, int level)
    {
        string? previous = null;
        foreach (var entry in rows)
        {
            if (string.IsNullOrEmpty(entry?.Key) || string.CompareOrdinal(previous, entry.Key) >= 0) { return false; }
            if (level == 0 ?
                entry.Child is not null || entry.Digest?.IsValid() != true :
                entry.Digest is not null || !IsValidPointer(entry.Child))
            {
                return false;
            }
            previous = entry.Key;
        }
        return true;
    }

    private static T? Decode<T>(byte[] bytes) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(bytes, Json); }
        catch (JsonException) { return null; }
    }

    private static string Checksum(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
    private static bool IsValidPointer(Pointer? value) =>
        value is not null && value.Id != Guid.Empty && IsSha256(value.Checksum);

    private sealed record Envelope(Root Root, string Checksum);
    private sealed record Root(string Schema, string Binding, int Level, Pointer Pointer);
    private sealed record Pointer(Guid Id, string Checksum);
    private sealed record Page(string Binding, int Level, Entry[] Rows);
    private sealed record Entry(string Key, RecoveryDigest? Digest = null, Pointer? Child = null);
    private sealed record CachedPage(Pointer Pointer, Entry[] Rows, string ContentHash);
}
