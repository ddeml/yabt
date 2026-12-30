using System.Runtime.CompilerServices;
using Yabt.Common;
using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

// Page boundaries depend on names, so an insertion near the beginning of a
// large archive need not rewrite every subsequent leaf. Only the small tree of
// child digests sits above the independently reusable leaves.
internal sealed class PointTree(PointFiles files)
{
    private const int FanOut = 128;
    private const int MaximumDepth = 10;
    private sealed record Page(PointEntry[]? Entries, string[]? Children);

    internal async Task<string> SaveAsync(IAsyncEnumerable<PointEntry> source, CancellationToken token)
    {
        using var index = TemporaryIndex.Create();
        using var nodes = index.CreateCollection<string>();
        var leaf = new List<PointEntry>(FanOut);
        var size = 0;
        await foreach (var entry in source.WithCancellation(token))
        {
            var bytes = PointFiles.Serialize(entry).Length;
            if (leaf.Count > 0 && size + bytes > 2 * 1024 * 1024)
            {
                nodes.Add(await files.SavePageAsync(new Page([.. leaf], null), token));
                leaf.Clear();
                size = 0;
            }
            leaf.Add(entry);
            size += bytes;
            if (leaf.Count == FanOut || EndsLeaf(entry.Entry.RelativePath))
            {
                nodes.Add(await files.SavePageAsync(new Page([.. leaf], null), token));
                leaf.Clear();
                size = 0;
            }
        }
        if (leaf.Count != 0 || nodes.LongCount == 0)
        {
            nodes.Add(await files.SavePageAsync(new Page([.. leaf], null), token));
        }

        long first = 0;
        while (nodes.LongCount - first > 1)
        {
            var end = nodes.LongCount;
            while (first < end)
            {
                var children = new string[Math.Min(FanOut, end - first)];
                for (var i = 0; i < children.Length; ++i) { children[i] = nodes.Get(first++); }
                nodes.Add(await files.SavePageAsync(new Page(null, children), token));
            }
        }
        return nodes.Get(first);
    }

    private static bool EndsLeaf(string path) =>
        System.IO.Hashing.XxHash32.HashToUInt32(System.Text.Encoding.UTF8.GetBytes(path)) % FanOut == 0;

    internal async IAsyncEnumerable<PointEntry> ReadAsync
    (
        string root,
        long expected,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        using var index = TemporaryIndex.Create();
        using var visited = index.CreateSet();
        var pending = new Stack<(string Hash, int Depth)>();
        pending.Push((root, 0));
        long count = 0;
        string? last = null;
        while (pending.TryPop(out var node))
        {
            token.ThrowIfCancellationRequested();
            if (node.Depth > MaximumDepth || !visited.Add(node.Hash))
            {
                throw new YabtSyncException("Invalid tree or repeated recovery point page.");
            }
            var page = await files.ReadAsync<Page>(PointFiles.PageKey(node.Hash), node.Hash, token);
            if (page.Children is { Length: > 0 and <= FanOut } children && page.Entries is null)
            {
                for (var i = children.Length - 1; i >= 0; --i) { pending.Push((children[i], node.Depth + 1)); }
                continue;
            }
            if (page.Entries is not { Length: <= FanOut } entries || page.Children is not null ||
                entries.Length == 0 && node.Depth != 0)
            {
                throw new YabtSyncException("Invalid recovery point page.");
            }
            foreach (var item in entries)
            {
                if (item?.Entry is not { } entry || ++count > expected ||
                    string.CompareOrdinal(last, entry.RelativePath) >= 0 ||
                    !PointFiles.IsDigest(item.Sha256) || !ArchiveHash.IsValid(entry.ContentHash) ||
                    entry.ArtifactLength is { } length && length != item.Length || item.Length < 0)
                {
                    throw new YabtSyncException("Invalid or unordered recovery point entry.");
                }
                last = entry.RelativePath;
                yield return item;
            }
        }
        if (count != expected) { throw new YabtSyncException("Incomplete recovery point tree."); }
    }
}
