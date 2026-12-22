using System.Runtime.CompilerServices;

namespace Bfs.Seed.Storage.Internal;

internal static class Merging
{
    /// <summary>Merges sorted streams into one; of equal items only the first is kept.</summary>
    public static async IAsyncEnumerable<T> MergeAsync<T>(
        IReadOnlyList<IAsyncEnumerable<T>> streams, Comparison<T> compare, [EnumeratorCancellation] CancellationToken cancellationToken) where T : class
    {
        if (streams.Count == 1)
        {
            await foreach (var item in streams[0].WithCancellation(cancellationToken))
                yield return item;
            yield break;
        }

        var heads = new PriorityQueue<IAsyncEnumerator<T>, T>(Comparer<T>.Create(compare));
        var enumerators = streams.Select(s => s.GetAsyncEnumerator(cancellationToken)).ToList();
        try
        {
            foreach (var enumerator in enumerators)
            {
                if (await enumerator.MoveNextAsync())
                    heads.Enqueue(enumerator, enumerator.Current);
            }

            T? last = null;
            while (heads.TryDequeue(out var next, out var item))
            {
                if (last is null || compare(last, item) != 0)
                    yield return item;
                last = item;
                if (await next.MoveNextAsync())
                    heads.Enqueue(next, next.Current);
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
                await enumerator.DisposeAsync();
        }
    }

    /// <summary>Collects consecutive items with the same key.</summary>
    public static async IAsyncEnumerable<List<T>> GroupAsync<T>(
        IAsyncEnumerable<T> items, Func<T, string> keyOf, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var group = new List<T>();
        string? key = null;
        await foreach (var item in items.WithCancellation(cancellationToken))
        {
            var next = keyOf(item);
            if (key is not null && next != key)
            {
                yield return group;
                group = [];
            }

            key = next;
            group.Add(item);

            // A key without a cut part is unique: nothing can follow that belongs to it.
            if (!next.EndsWith(OrderedIndexLayout.Cut))
            {
                yield return group;
                group = [];
                key = null;
            }
        }

        if (group.Count > 0)
            yield return group;
    }
}
