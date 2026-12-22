using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary>
/// One page addressed by its number. <paramref name="TotalCount"/> is the number of all matches, or null if it was not asked for.
/// </summary>
public sealed record NumberedPage<T>(IReadOnlyList<Stored<T>> Items, int PageNumber, int PageSize, int? TotalCount) where T : class
{
    /// <summary>The number of pages, at least 1; null without <see cref="TotalCount"/>.</summary>
    public int? PageCount => TotalCount is { } total ? Math.Max(1, (int)(((long)total + PageSize - 1) / PageSize)) : null;
}

/// <summary>Paging by page number for APIs that need it. Prefer <see cref="IStoreQuery{T}.PageAsync"/> with cursors.</summary>
public static class NumberedPaging
{
    /// <summary>The default for the number of matches <c>PageAtAsync</c> may skip.</summary>
    public const int DefaultMaxSkip = 10_000;

    /// <summary>
    /// Page <paramref name="pageNumber"/> (from 1) of the matches in query order, with the total number of matches.
    /// Table Storage cannot skip: the cost grows with the number of matches before the page, and with
    /// <paramref name="withTotal"/> with the number of all matches. Everything is read in one pass; where an index within the
    /// partition answers the whole query, only its rows are read for the matches outside the page (SPEC Q-17).
    /// Unlike cursors, page numbers shift when records are added or deleted between two calls.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="pageNumber">From 1.</param>
    /// <param name="pageSize">1 to 1,000.</param>
    /// <param name="withTotal">False: stop after the page; <see cref="NumberedPage{T}.TotalCount"/> is then null.</param>
    /// <param name="maxSkip">The most matches to skip; a page further back is an <see cref="ArgumentOutOfRangeException"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<NumberedPage<T>> PageAtAsync<T>(
        this IStoreQuery<T> query, int pageNumber, int pageSize, bool withTotal = true, int maxSkip = DefaultMaxSkip,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        return await PageAtAsync(query, query.AsAsyncEnumerable, pageNumber, pageSize, withTotal, maxSkip, cancellationToken);
    }

    /// <summary>
    /// <see cref="PageAtAsync{T}(IStoreQuery{T}, int, int, bool, int, CancellationToken)"/> for a query made by
    /// <see cref="IStoreQuery{T}.Select"/>: the same page, of the selected parts.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="pageNumber">From 1.</param>
    /// <param name="pageSize">1 to 1,000.</param>
    /// <param name="withTotal">False: stop after the page; <see cref="NumberedPage{T}.TotalCount"/> is then null.</param>
    /// <param name="maxSkip">The most matches to skip; a page further back is an <see cref="ArgumentOutOfRangeException"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<NumberedPage<TResult>> PageAtAsync<TResult>(
        this IProjectedQuery<TResult> query, int pageNumber, int pageSize, bool withTotal = true, int maxSkip = DefaultMaxSkip,
        CancellationToken cancellationToken = default) where TResult : class
    {
        ArgumentNullException.ThrowIfNull(query);
        return await PageAtAsync(query, query.AsAsyncEnumerable, pageNumber, pageSize, withTotal, maxSkip, cancellationToken);
    }

    private static async Task<NumberedPage<T>> PageAtAsync<T>(
        object query, Func<CancellationToken, IAsyncEnumerable<Stored<T>>> stream, int pageNumber, int pageSize, bool withTotal, int maxSkip,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);
        ArgumentOutOfRangeException.ThrowIfNegative(maxSkip);
        var skip = ((long)pageNumber - 1) * pageSize;
        if (skip > maxSkip)
            throw new ArgumentOutOfRangeException(nameof(pageNumber), pageNumber, $"Page {pageNumber} of size {pageSize} skips {skip} matches; maxSkip allows {maxSkip}. Use PageAsync with cursors to go further.");

        if (query is INumberedPaging<T> direct)
            return await direct.PageAtAsync(pageNumber, pageSize, withTotal, cancellationToken);

        // Another implementation of the interface: the same result through its public members.
        var items = new List<Stored<T>>(pageSize);
        var seen = 0L;
        await foreach (var match in stream(cancellationToken))
        {
            if (seen >= skip && items.Count < pageSize)
                items.Add(match);
            seen++;
            if (!withTotal && seen >= skip + pageSize)
                break;
        }

        return new NumberedPage<T>(items, pageNumber, pageSize, withTotal ? (int)seen : null);
    }
}
