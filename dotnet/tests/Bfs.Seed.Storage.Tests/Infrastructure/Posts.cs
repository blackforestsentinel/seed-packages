using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A record without any date of its own.</summary>
public sealed record Post(string Blog, string Id)
{
    public string? Text { get; init; }

    public int Rank { get; init; }

    public string? Slug { get; init; }

    /// <summary>TrackAdded for partitions only.</summary>
    public static void Declare(StoreBuilder<Post> store) => DeclareUntracked(store).TrackAdded();

    /// <summary>TrackAdded for the table as well.</summary>
    public static void DeclareAcross(StoreBuilder<Post> store) => DeclareUntracked(store).TrackAdded(acrossPartitions: true);

    public static StoreBuilder<Post> DeclareUntracked(StoreBuilder<Post> store) => store.Partition(x => x.Blog).Key(x => x.Id).UniqueIndex(x => x.Slug);
}

public static class Posts
{
    /// <summary>
    /// SPEC N-3, N-7: newest first gives every existing record once, in the given order, per partition and across
    /// them, as a list and in pages.
    /// </summary>
    /// <param name="host">An instance with <see cref="Post.DeclareAcross"/>.</param>
    /// <param name="newestFirst">"blog/id" of all records, newest first; null: only check that all come once.</param>
    /// <param name="because">For messages.</param>
    public static async Task AssertNewestFirstAsync(TestHost host, IReadOnlyList<string>? newestFirst, string because)
    {
        var store = host.Store<Post>();
        var all = await store.QueryAllPartitions().AllowScan().ToListAsync();
        var newest = await store.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync();
        if (newestFirst is not null)
        {
            Check.Sequence(newestFirst, newest.Select(Name), $"{because}: all records across partitions, newest first.");
        }

        Check.Sequence(all.Select(Name).Order(StringComparer.Ordinal), newest.Select(Name).Order(StringComparer.Ordinal), $"{because}: NewestFirst across partitions must find every existing record exactly once.");
        Check.Sequence(all.OrderBy(Name, StringComparer.Ordinal), newest.OrderBy(Name, StringComparer.Ordinal), $"{because}: value, ETag and AddedAt by NewestFirst across partitions and by a scan.");
        Check.Sequence(newest, await PagesAsync(store.LatestAsync), $"{because}: pages of 2 of LatestAsync on the store, compared with the list.");
        foreach (var blog in all.Select(x => x.Value.Blog).Distinct())
        {
            var partition = store.In(blog);
            Check.Sequence(newest.Where(x => x.Value.Blog == blog), await partition.Query().NewestFirst().ToListAsync(), $"{because}: NewestFirst in partition {blog}, compared with the order across partitions.");
            Check.Sequence(newest.Where(x => x.Value.Blog == blog), await PagesAsync(partition.LatestAsync), $"{because}: pages of 2 of LatestAsync in partition {blog}.");
        }
    }

    public static string Name(Stored<Post> post) => $"{post.Value.Blog}/{post.Value.Id}";

    private static async Task<List<Stored<Post>>> PagesAsync(Func<int, string?, CancellationToken, Task<Page<Post>>> latest)
    {
        var all = new List<Stored<Post>>();
        string? cursor = null;
        do
        {
            var page = await latest(2, cursor, CancellationToken.None);
            all.AddRange(page.Items);
            cursor = page.Cursor;
            Assert.True(cursor is null || page.Items.Count == 2, $"A page that is not the last has {page.Items.Count} of 2 records.");
            Assert.True(all.Count < 10_000, "The cursors lead nowhere.");
        }
        while (cursor is not null);

        return all;
    }

    /// <summary>Runs ReindexAsync in a migration of its own.</summary>
    public static async Task<int> ReindexAsync(StorageEnvironment environment, Action<StoreBuilder<Post>> declare)
    {
        var count = 0;
        var migrations = environment.NewTable();
        await using var host = new TestHost(environment, environment.Time, s =>
        {
            s.AddStore(environment.Table, declare);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async context => count = await context.ReindexAsync<Post>()));
            s.AddMigration<FirstMigration>();
        }, o => o.MigrationsTable = migrations);
        await host.MigrateAsync();
        return count;
    }
}
