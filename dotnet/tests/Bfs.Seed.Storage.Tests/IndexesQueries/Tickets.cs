namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>A record for the indexes over several properties, over elements and across partitions.</summary>
public sealed record Ticket(string Project, string Id)
{
    public string? Status { get; init; }

    public int? Priority { get; init; }

    public string? Assignee { get; init; }

    public DateOnly? Due { get; init; }

    public List<string>? Tags { get; init; }

    public int[]? Sprints { get; init; }

    public string? Notes { get; init; }

    public static StoreBuilder<Ticket> Plain(StoreBuilder<Ticket> store) => store.Partition(x => x.Project).Key(x => x.Id);

    /// <summary>What a list of results is compared by: lists have no value equality.</summary>
    public static IEnumerable<string> Ids(IEnumerable<Stored<Ticket>> tickets) => tickets.Select(t => t.Value.Id);

    public static IEnumerable<string> Paths(IEnumerable<Stored<Ticket>> tickets) => tickets.Select(t => $"{t.Value.Project}/{t.Value.Id}");
}

public static class TicketQueries
{
    public static async Task<List<string>> IdsAsync(this IStoreQuery<Ticket> query) => [.. Ticket.Ids(await query.ToListAsync())];

    public static async Task<List<string>> PathsAsync(this IStoreQuery<Ticket> query) => [.. Ticket.Paths(await query.ToListAsync())];

    /// <summary>All pages of the query by following its cursors, with the number of pages.</summary>
    public static async Task<(List<Stored<Ticket>> Items, int Pages)> AllPagesAsync(this IStoreQuery<Ticket> query, int size)
    {
        var items = new List<Stored<Ticket>>();
        string? cursor = null;
        for (var pages = 1; ; pages++)
        {
            var page = await query.PageAsync(size, cursor);
            items.AddRange(page.Items);
            if ((cursor = page.Cursor) is null)
                return (items, pages);
            Assert.True(pages < 10_000, "Paging does not end.");
        }
    }
}
