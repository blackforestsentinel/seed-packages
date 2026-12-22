namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Combines filters within the limits of one query (B-3): 15 comparisons and 8,000 characters. One long Or is distributed
/// over several queries; what still does not fit is left to the evaluation after reading.
/// </summary>
internal static class FilterSplitter
{
    private const int MaxComparisons = 15;
    private const int MaxLength = 8000;

    /// <summary>For the brackets and the "and" around a part.</summary>
    private const int JoinLength = 20;

    /// <param name="required">Always sent.</param>
    /// <param name="optional">Sent as far as they fit.</param>
    /// <returns>Filters that together find every row that fulfils all of them. A row can be found by several.</returns>
    public static IReadOnlyList<TableFilter> Split(IReadOnlyList<TableFilter> required, IReadOnlyList<TableFilter> optional)
    {
        var budget = required.Aggregate(new Cost(MaxComparisons, MaxLength), (rest, filter) => rest - Cost.Of(filter));
        var candidates = optional.Select(f => (Filter: f, Cost: Cost.Of(f))).OrderBy(c => c.Cost.Comparisons).ThenBy(c => c.Cost.Length).ToList();

        var tooLong = candidates.Where(c => c.Filter is TableFilter.Or && !c.Cost.Fits(budget)).Select(c => (TableFilter.Or)c.Filter).FirstOrDefault();
        if (tooLong is not null)
        {
            var (chosen, left) = Choose(candidates, new Cost(budget.Comparisons / 2, budget.Length / 2));
            var chunks = Distribute(tooLong, budget - new Cost(budget.Comparisons / 2 - left.Comparisons, budget.Length / 2 - left.Length));
            if (chunks is not null)
                return [.. chunks.Select(chunk => Join([.. required, .. chosen, chunk]))];
        }

        return [Join([.. required, .. Choose(candidates, budget).Chosen])];
    }

    private static (List<TableFilter> Chosen, Cost Left) Choose(List<(TableFilter Filter, Cost Cost)> candidates, Cost budget)
    {
        var chosen = new List<TableFilter>();
        foreach (var (filter, cost) in candidates)
        {
            if (!cost.Fits(budget))
                continue;
            chosen.Add(filter);
            budget -= cost;
        }

        return (chosen, budget);
    }

    /// <summary>Null if a single alternative is already too long.</summary>
    private static List<TableFilter>? Distribute(TableFilter.Or or, Cost budget)
    {
        // Every query has to look for rows with values in blobs, see ServerFilter.
        var shared = or.Filters.Where(IsOverflowMark).Take(1).ToList();
        budget = shared.Aggregate(budget, (rest, filter) => rest - Cost.Of(filter));

        var chunks = new List<TableFilter>();
        var current = new List<TableFilter>(shared);
        var rest = budget;
        foreach (var part in or.Filters.Where(f => !IsOverflowMark(f)))
        {
            var cost = Cost.Of(part);
            if (!cost.Fits(budget))
                return null;
            if (!cost.Fits(rest))
            {
                chunks.Add(new TableFilter.Or(current));
                current = [.. shared];
                rest = budget;
            }

            current.Add(part);
            rest -= cost;
        }

        chunks.Add(new TableFilter.Or(current));
        return chunks;
    }

    private static bool IsOverflowMark(TableFilter filter) => filter is TableFilter.Compare { Column: RecordMapper.OverflowColumn };

    private static TableFilter Join(IReadOnlyList<TableFilter> filters) => filters.Count == 1 ? filters[0] : new TableFilter.And(filters);

    private readonly record struct Cost(int Comparisons, int Length)
    {
        public static Cost Of(TableFilter filter) => new(ODataFilter.CountComparisons(filter), ODataFilter.EncodedLength(filter) + JoinLength);

        public bool Fits(Cost budget) => Comparisons <= budget.Comparisons && Length <= budget.Length;

        public static Cost operator -(Cost left, Cost right) => new(left.Comparisons - right.Comparisons, left.Length - right.Length);
    }
}
