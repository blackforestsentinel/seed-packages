namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC section N: creation time and newest first.</summary>
[Trait("Area", "Newest first")]
public abstract class NewestFirstTests(StorageEnvironment environment) : StorageTest(environment)
{
    private TestHost App => field ??= Host<Post>(Post.DeclareAcross);

    private IStore<Post> Store => App.Store<Post>();

    private IPartition<Post> Blog => Store.In("a");

    private async Task<string[]> AddAsync(params string[] names)
    {
        foreach (var name in names)
        {
            await Store.AddAsync(Create(name));
        }

        return names;
    }

    private static Post Create(string name, string? text = null) => new(name.Split('/')[0], name.Split('/')[1]) { Text = text };

    // N-1

    [StorageFact]
    [Trait("Rule", "N-1")]
    public async Task AddedAt_is_the_time_of_creation_in_every_result()
    {
        var created = Time.GetUtcNow();
        var added = await Store.AddAsync(new Post("a", "1") { Slug = "s" });
        Assert.True(added.AddedAt >= created && added.AddedAt < created.AddMilliseconds(1), $"AddAsync: AddedAt must be the time of TimeProvider, {created:O}, but was {added.AddedAt:O}");
        Check.Equal(TimeSpan.Zero, added.AddedAt!.Value.Offset, "Offset of AddedAt.");
        Time.Advance(TimeSpan.FromHours(1));
        var upserted = await Store.UpsertAsync(new Post("a", "2"));
        Assert.True(upserted.AddedAt >= created.AddHours(1) && upserted.AddedAt < created.AddHours(1).AddMilliseconds(1), $"UpsertAsync of a new record an hour later: {upserted.AddedAt:O}");

        var expected = added.AddedAt;
        Check.Equal(expected, (await Blog.GetAsync("1"))?.AddedAt, "GetAsync.");
        Check.Equal(expected, (await Blog.GetManyAsync(["1"]))[0].AddedAt, "GetManyAsync.");
        Check.Equal(expected, (await Blog.FindByUniqueAsync("Slug", "s"))?.AddedAt, "FindByUniqueAsync.");
        Check.Equal(expected, (await Blog.Query().FirstOrDefaultAsync())?.AddedAt, "A query in key order.");
        Check.Equal(expected, (await Blog.Query().Where(x => x.Slug == "s").ToListAsync())[0].AddedAt, "A query with an index.");
        Check.Equal(expected, (await Blog.Query().Where(x => x.Text == null).ToListAsync())[0].AddedAt, "A query with a condition.");
        Check.Equal(expected, (await Blog.LatestAsync(5)).Items[1].AddedAt, "LatestAsync on the partition.");
        Check.Equal(expected, (await Store.LatestAsync(5)).Items[1].AddedAt, "LatestAsync on the store.");
        Check.Equal(expected, (await Store.QueryAllPartitions().AllowScan().ToListAsync())[0].AddedAt, "A scan of the table.");
    }

    [StorageFact]
    [Trait("Rule", "N-1")]
    [Trait("Rule", "N-2")]
    public async Task Changes_keep_AddedAt_and_position_and_adding_again_makes_new()
    {
        await AddAsync("a/1", "a/2", "a/3", "a/4", "a/5");
        var added = (await Blog.GetAsync("2"))!;
        var times = (await Blog.Query().ToListAsync()).ToDictionary(x => x.Value.Id, x => x.AddedAt);
        Time.Advance(TimeSpan.FromDays(1));

        var replaced = await Store.ReplaceAsync(Create("a/2", "replaced"), added.ETag);
        var modified = await Blog.ModifyAsync("3", x => x with { Text = "modified" });
        var upserted = await Store.UpsertAsync(Create("a/4", "upserted"));
        await Blog.BeginUnitOfWork().Upsert(Create("a/1", "unit")).Replace(Create("a/5", "unit"), (await Blog.GetAsync("5"))!.ETag).CommitAsync();

        Check.Equal((times["2"], times["3"], times["4"]), (replaced.AddedAt, modified!.AddedAt, upserted.AddedAt), "AddedAt returned by Replace, Modify and Upsert of existing records: unchanged.");
        Check.Sequence(times.Values, (await Blog.Query().ToListAsync()).Select(x => x.AddedAt), "AddedAt read after the changes.");
        await Posts.AssertNewestFirstAsync(App, ["a/5", "a/4", "a/3", "a/2", "a/1"], "After changing every record");

        await Blog.DeleteAsync("2");
        var again = await Store.AddAsync(Create("a/2"));
        Assert.True(again.AddedAt >= Time.GetUtcNow(), $"A record that was deleted and added again is new: {again.AddedAt:O}");
        await Posts.AssertNewestFirstAsync(App, ["a/2", "a/5", "a/4", "a/3", "a/1"], "After deleting 2 and adding it again");
    }

    [StorageFact]
    [Trait("Rule", "N-1")]
    public async Task Without_TrackAdded_there_is_no_AddedAt()
    {
        var store = Host<Post>(s => Post.DeclareUntracked(s)).Store<Post>();

        Check.Null((await store.AddAsync(Create("a/1"))).AddedAt, "AddAsync.");
        Check.Null((await store.UpsertAsync(Create("a/1"))).AddedAt, "UpsertAsync.");
        Check.Null((await store.In("a").GetAsync("1"))!.AddedAt, "GetAsync.");
    }

    // N-2

    [StorageTheory]
    [InlineData("stands still")]
    [InlineData("goes back")]
    [InlineData("advances")]
    [Trait("Rule", "N-2")]
    public async Task Records_of_one_instance_come_in_the_order_they_were_created_whatever_the_clock_does(string clock)
    {
        string[] names = ["a/5", "b/1", "a/9", "b/7", "a/1", "a/Z", "b/0", "a/a", "a/3", "b/1b"];
        foreach (var name in names)
        {
            await (name[^1] % 2 == 0 ? Store.UpsertAsync(Create(name)) : Store.AddAsync(Create(name)));
            switch (clock)
            {
                case "goes back":
                    Time.AdjustTime(Time.GetUtcNow().AddMinutes(-7));
                    break;
                case "advances":
                    Time.Advance(TimeSpan.FromTicks(1));
                    break;
            }
        }

        await Posts.AssertNewestFirstAsync(App, [.. names.Reverse()], $"The clock {clock}");
        var times = (await Store.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync()).Select(x => x.AddedAt!.Value).ToArray();
        Check.Sequence(times.OrderDescending(), times, $"The clock {clock}: AddedAt follows the order.");
    }

    [StorageFact]
    [Trait("Rule", "N-2")]
    public async Task In_a_unit_of_work_the_order_of_the_calls_counts()
    {
        await AddAsync("a/5", "a/6", "a/7");

        await Blog.BeginUnitOfWork()
            .Add(Create("a/9"))
            .Upsert(Create("a/1"))
            .Upsert(Create("a/6", "changed"))
            .Add(Create("a/8"))
            .Delete<Post>("5")
            .Add(Create("a/0"))
            .CommitAsync();
        await AddAsync("a/4");

        await Posts.AssertNewestFirstAsync(App, ["a/4", "a/0", "a/8", "a/1", "a/9", "a/7", "a/6"], "A unit of work that creates 9, 1, 8 and 0, changes 6 and deletes 5; then 4");
    }

    [StorageFact]
    [Trait("Rule", "N-2")]
    public async Task Between_instances_the_clocks_decide()
    {
        var other = Host<Post>(Post.DeclareAcross).Store<Post>();
        foreach (var (store, name) in new[] { (Store, "a/5"), (other, "b/3"), (Store, "a/1"), (other, "a/4"), (other, "a/2"), (Store, "b/9") })
        {
            await store.AddAsync(Create(name));
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        await Posts.AssertNewestFirstAsync(App, ["b/9", "a/2", "a/4", "a/1", "b/3", "a/5"], "Two instances took turns, a second apart");
    }

    // N-3, N-4

    [StorageFact]
    [Trait("Rule", "N-3")]
    public async Task Newest_first_combines_with_conditions_and_every_way_to_read()
    {
        string[] ids = ["3", "8", "1", "9", "4", "7"];
        foreach (var (id, i) in ids.Select((id, i) => (id, i)))
        {
            await Store.AddAsync(new Post("a", id) { Rank = i, Text = i % 2 == 0 ? "even" : null, Slug = $"s{id}" });
        }

        await AddAsync("b/1");
        var query = Blog.Query().NewestFirst();

        Check.Sequence(["7", "4", "9"], await IdsAsync(query.Where(x => x.Rank >= 3)), "A condition the server evaluates.");
        Check.Sequence(["4", "1", "3"], await IdsAsync(Blog.Query().Where(x => x.Text == "even").NewestFirst()), "Where before NewestFirst.");
        Check.Sequence(["9", "8"], await IdsAsync(query.Where(x => x.Text == null && x.Rank < 5)), "Null, and a range.");
        Check.Sequence(["4", "8"], await IdsAsync(query.Where(x => x.Slug == "s8" || x.Id == "4")), "Two conditions with ||.");
        Check.Sequence(["8"], await IdsAsync(query.Where(x => x.Slug == "s8")), "A condition on a unique index.");
        Check.Sequence(["9", "8", "3"], await IdsAsync(query.Where(x => new[] { "8", "3", "9" }.Contains(x.Id))), "Contains on the key.");
        Check.Sequence(["8"], await IdsAsync(query.Where(x => x.Id == "8")), "The full key.");
        Check.Sequence(["7", "9", "8"], await IdsAsync(query.Where(x => x.Rank.ToString() != "x" && x.Rank % 2 == 1).AllowClientEvaluation()), "A condition the server cannot evaluate.");
        await Check.ThrowsAsync<NotSupportedException>(() => query.Where(x => x.Rank % 2 == 1).ToListAsync(), "The same without AllowClientEvaluation.");
        Check.Equal("9", (await query.Where(x => x.Rank < 4).FirstOrDefaultAsync())?.Value.Id, "FirstOrDefaultAsync.");
        Check.Null(await query.Where(x => x.Rank > 100).FirstOrDefaultAsync(), "FirstOrDefaultAsync without a match.");
        Check.Equal((6, 3), (await query.CountAsync(), await query.Where(x => x.Rank >= 3).CountAsync()), "CountAsync without and with a condition.");
        var streamed = new List<string>();
        await foreach (var post in query.AsAsyncEnumerable())
        {
            streamed.Add(post.Value.Id);
        }

        Check.Sequence(ids.Reverse(), streamed, "AsAsyncEnumerable.");
        Check.Sequence(["b/1", "a/7", "a/4"], (await Store.QueryAllPartitions().NewestFirst().AllowScan().Where(x => x.Rank >= 4 || x.Blog == "b").ToListAsync()).Select(Posts.Name), "Across partitions with a condition.");

        static async Task<IEnumerable<string>> IdsAsync(IStoreQuery<Post> query) => (await query.ToListAsync()).Select(x => x.Value.Id);
    }

    [StorageFact]
    [Trait("Rule", "N-3")]
    public async Task Newest_first_without_its_declaration_or_with_another_order_is_rejected()
    {
        var untracked = Host<Post>(s => Post.DeclareUntracked(s)).Store<Post>();
        Check.Throws<InvalidOperationException>(() => untracked.In("a").Query().NewestFirst(), "NewestFirst without TrackAdded, at the call (N-3), not only when the query runs.");
        await Check.ThrowsAsync<InvalidOperationException>(() => untracked.In("a").LatestAsync(5), "LatestAsync on a partition without TrackAdded.");
        Check.Throws<InvalidOperationException>(() => untracked.QueryAllPartitions().NewestFirst(), "NewestFirst across partitions without TrackAdded, at the call.");
        Check.Throws<InvalidOperationException>(() => untracked.In("a").Query().Where(x => x.Rank > 0).NewestFirst(), "NewestFirst after Where without TrackAdded, at the call.");
        await Check.ThrowsAsync<InvalidOperationException>(() => untracked.LatestAsync(5), "LatestAsync on the store without TrackAdded.");

        var partitions = Host<Post>(Post.Declare).Store<Post>();
        Check.Throws<InvalidOperationException>(() => partitions.QueryAllPartitions().NewestFirst(), "NewestFirst across partitions with TrackAdded() only, at the call.");
        Check.Throws<InvalidOperationException>(() => partitions.QueryAllPartitions().AllowScan().NewestFirst(), "NewestFirst across partitions after AllowScan with TrackAdded() only, at the call.");
        await Check.ThrowsAsync<InvalidOperationException>(() => partitions.LatestAsync(5), "LatestAsync on the store with TrackAdded() only.");
        Check.Equal(0, (await partitions.In("a").LatestAsync(5)).Items.Count, "LatestAsync on an empty partition with TrackAdded() only.");

        Check.Throws<NotSupportedException>(() => Blog.Query().NewestFirst().OrderBy(x => x.Id), "OrderBy after NewestFirst, at the call.");
        Check.Throws<NotSupportedException>(() => Blog.Query().OrderBy(x => x.Id).NewestFirst(), "NewestFirst after OrderBy, at the call.");
        Check.Throws<NotSupportedException>(() => Blog.Query().NewestFirst().NewestFirst(), "NewestFirst twice, at the second call.");
        Check.Throws<NotSupportedException>(() => Store.QueryAllPartitions().NewestFirst().Where(x => x.Rank == 0).NewestFirst(), "NewestFirst twice across partitions, with a condition in between.");
    }

    [StorageFact]
    [Trait("Rule", "N-4")]
    public async Task Latest_gives_the_last_n_and_the_next_ones_with_the_cursor()
    {
        var names = await AddAsync([.. Enumerable.Range(0, 25).Select(i => $"{(i % 5 == 0 ? "b" : "a")}/{i * 7 % 25:D2}")]);
        string[] all = [.. names.Reverse()], a = [.. all.Where(n => n[0] == 'a')];

        foreach (var (what, expected, latest) in new (string, string[], Func<int, string?, Task<Page<Post>>>)[]
        {
            ("partition", a, (n, c) => Blog.LatestAsync(n, c)),
            ("table", all, (n, c) => Store.LatestAsync(n, c)),
        })
        {
            var first = await latest(10, null);
            Check.Sequence(expected[..10], first.Items.Select(Posts.Name), $"LatestAsync(10) on the {what}.");
            var second = await latest(7, Check.NotNull(first.Cursor, $"More than 10 records in the {what}."));
            Check.Sequence(expected[10..17], second.Items.Select(Posts.Name), $"The next 7 on the {what}.");
            var rest = await latest(1000, second.Cursor);
            Check.Sequence(expected[17..], rest.Items.Select(Posts.Name), $"The rest of the {what}.");
            Check.Null(rest.Cursor, $"Cursor of the last page of the {what}.");
            Check.Null((await latest(expected.Length, null)).Cursor, $"Cursor of a page that holds all {expected.Length} records of the {what}.");
            foreach (var wrong in new[] { 0, -1, 1001 })
            {
                await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => latest(wrong, null), $"LatestAsync({wrong}) on the {what}.");
            }
        }

        var byQuery = await Blog.Query().NewestFirst().PageAsync(3);
        Check.Sequence(a[3..6], (await Blog.LatestAsync(3, byQuery.Cursor)).Items.Select(Posts.Name), "LatestAsync is short for NewestFirst().PageAsync, so it takes its cursor.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "N-3")]
    [Trait("Rule", "Q-9")]
    public async Task Pages_show_every_record_once_while_others_are_added_and_deleted(bool acrossPartitions)
    {
        var query = acrossPartitions ? Store.QueryAllPartitions().NewestFirst().AllowScan() : Blog.Query().NewestFirst();
        foreach (var condition in new[] { false, true })
        {
            var run = condition ? "x" : "y";
            var filtered = condition ? query.Where(x => x.Rank == 1) : query;
            foreach (var old in (await Store.QueryAllPartitions().AllowScan().ToListAsync()).Select(x => x.Value))
            {
                await Store.In(old.Blog).DeleteAsync(old.Id);
            }

            // Creation order, oldest first; only every second record matches the condition.
            var order = new List<Post>();
            async Task AddAsync(string id)
            {
                var post = new Post(acrossPartitions && order.Count % 3 == 0 ? "b" : "a", id) { Rank = order.Count % 2 };
                await Store.AddAsync(post);
                order.Add(post);
            }

            for (var i = 0; i < 30; i++)
            {
                await AddAsync($"{i * 11 % 30:D2}{run}");
            }

            var stay = order.Where(x => !condition || x.Rank == 1).Reverse().ToList();
            var seen = new List<Post>();
            string? cursor = null;
            var round = 0;
            do
            {
                var page = await filtered.PageAsync(3, cursor);
                seen.AddRange(page.Items.Select(x => x.Value));
                cursor = page.Cursor;
                if (round < 4 && page.Items.Count > 0)
                {
                    // Delete the record the cursor is at and the next one, add the first again and two more.
                    var at = order.FindIndex(x => x == page.Items[^1].Value);
                    foreach (var victim in new[] { order[at], order[at - 1] })
                    {
                        Assert.True(await Store.In(victim.Blog).DeleteAsync(victim.Id), $"Deleting {victim}.");
                        stay.Remove(victim);
                    }

                    var again = order[at];
                    order.RemoveRange(at - 1, 2);
                    if (round > 0)
                    {
                        await Store.AddAsync(again);
                        order.Add(again);
                        await AddAsync($"new {round} 1{run}");
                        await AddAsync($"new {round} 2{run}");
                    }
                }

                Assert.True(++round < 50, "The cursors lead nowhere: 50 pages of 3 for 30 records.");
            }
            while (cursor is not null);

            var what = $"{(acrossPartitions ? "Across partitions" : "In a partition")}, {(condition ? "with" : "without")} a condition";
            Check.Equal(seen.Count, seen.Distinct().Count(), $"{what}: no record may come twice: {string.Join(", ", seen.Select(x => x.Id))}");
            Check.Sequence(stay, seen.Where(stay.Contains), $"{what}: the records that existed all the time, newest first.");
            Assert.True(seen.All(x => !x.Id.StartsWith("new", StringComparison.Ordinal)), $"{what}: records added after the first page must only show from a new first page on: {string.Join(", ", seen.Select(x => x.Id))}");
            Check.Sequence(Enumerable.Reverse(order).Where(x => !condition || x.Rank == 1), (await filtered.ToListAsync()).Select(x => x.Value), $"{what}: a new query shows everything.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-10")]
    [Trait("Rule", "N-3")]
    public async Task Cursors_of_other_queries_are_rejected()
    {
        await AddAsync("a/1", "b/1", "a/2", "b/2", "a/3", "b/3");
        var partition = (await Blog.LatestAsync(1)).Cursor;
        var table = (await Store.LatestAsync(1)).Cursor;
        var byKey = (await Blog.Query().PageAsync(1)).Cursor;

        await Check.ThrowsAsync<ArgumentException>(() => Store.In("b").LatestAsync(1, partition), "The cursor of partition a in partition b.");
        await Check.ThrowsAsync<ArgumentException>(() => Store.LatestAsync(1, partition), "The cursor of a partition for the table.");
        await Check.ThrowsAsync<ArgumentException>(() => Blog.LatestAsync(1, table), "The cursor of the table for a partition.");
        await Check.ThrowsAsync<ArgumentException>(() => Blog.LatestAsync(1, byKey), "The cursor of a query in key order.");
        await Check.ThrowsAsync<ArgumentException>(() => Blog.Query().PageAsync(1, partition), "The cursor of newest first in key order.");
        await Check.ThrowsAsync<ArgumentException>(() => Blog.Query().NewestFirst().Where(x => x.Rank == 0).PageAsync(1, partition), "The cursor of a query without a condition in one with a condition.");
        await Check.ThrowsAsync<ArgumentException>(() => Blog.LatestAsync(1, "nonsense"), "No cursor at all.");
    }

    // N-5, N-8

    [StorageFact]
    [Trait("Rule", "N-5")]
    public void Explain_names_the_index_of_newest_first()
    {
        var store = Host<Post>(s => Post.DeclareUntracked(s).Index(x => x.Rank).TrackAdded(acrossPartitions: true)).Store<Post>();
        var query = store.In("a").Query().NewestFirst();

        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), query.Explain(), "NewestFirst.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), query.Where(x => x.Rank == 1 && string.Compare(x.Id, "5") > 0).Explain(), "With conditions on another index and on the key.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", true), query.Where(x => x.Text!.Contains("a")).Explain(), "With a condition for the client.");
        Check.Equal(new QueryPlan(AccessPath.PointRead, null, false), query.Where(x => x.Id == "5").Explain(), "With the full key.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), store.QueryAllPartitions().NewestFirst().Explain(), "Across partitions.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), store.QueryAllPartitions().NewestFirst().Where(x => x.Id == "5").Explain(), "Across partitions with the full key: a point read needs a partition, so it stays the index.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), store.QueryAllPartitions().NewestFirst().Where(x => x.Rank == 1).AllowScan().Explain(), "Across partitions with a condition on another index.");
    }

    [StorageTheory]
    [InlineData("$newest")]
    [InlineData("$mine")]
    [Trait("Rule", "N-5")]
    public void Index_names_with_a_dollar_are_reserved(string name)
    {
        Check.Throws<StoreConfigurationException>(() => Host<Post>(s => Post.DeclareUntracked(s).Index(x => x.Rank, name: name)), $"An index of the name {name}.");
        Check.Throws<StoreConfigurationException>(() => Host<Post>(s => Post.DeclareUntracked(s).UniqueIndex(x => x.Rank, name: name)), $"A unique index of the name {name}.");
    }

    [StorageFact]
    [Trait("Rule", "N-8")]
    public async Task Across_partitions_only_what_may_read_everything_needs_AllowScan()
    {
        await AddAsync("a/1", "b/2", "c/3");
        var query = Store.QueryAllPartitions().NewestFirst();

        Check.Sequence(["c/3", "b/2"], (await query.PageAsync(2)).Items.Select(Posts.Name), "PageAsync without conditions needs no AllowScan.");
        Check.Sequence(["c/3", "b/2"], (await Store.LatestAsync(2)).Items.Select(Posts.Name), "LatestAsync needs none either.");
        Check.Equal("c/3", Posts.Name((await query.FirstOrDefaultAsync())!), "FirstOrDefaultAsync without conditions needs none either.");
        var conditional = query.Where(x => x.Rank == 0);
        foreach (var (what, run) in new (string, Func<Task>)[]
        {
            ("ToListAsync", () => query.ToListAsync()),
            ("CountAsync", () => query.CountAsync()),
            ("AsAsyncEnumerable", async () =>
            {
                await foreach (var _ in query.AsAsyncEnumerable())
                {
                }
            }),
            ("PageAsync with a condition", () => conditional.PageAsync(2)),
            ("FirstOrDefaultAsync with a condition", () => conditional.FirstOrDefaultAsync()),
        })
        {
            await Check.ThrowsAsync<ScanNotAllowedException>(run, $"{what} without AllowScan.");
        }

        Check.Equal(3, await conditional.AllowScan().CountAsync(), "CountAsync with a condition and AllowScan.");
        Check.Equal("c/3", Posts.Name((await conditional.AllowScan().FirstOrDefaultAsync())!), "FirstOrDefaultAsync with a condition and AllowScan.");
    }

    // N-6

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "N-6")]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "U-3")]
    public async Task Creating_and_deleting_count_twice_for_the_limit_and_changing_once(bool acrossPartitions)
    {
        var partition = Host<Post>(acrossPartitions ? Post.DeclareAcross : Post.Declare).Store<Post>().In("a");
        IUnitOfWork Each(int count, Action<IUnitOfWork, Post> add, int from = 0)
        {
            var unit = partition.BeginUnitOfWork();
            foreach (var i in Enumerable.Range(from, count))
            {
                add(unit, new Post("a", $"{i:D3}"));
            }

            return unit;
        }

        await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => Each(51, (u, p) => u.Add(p)).CommitAsync(), "51 new records are 102 operations.");
        Check.Equal(0, await partition.Query().CountAsync(), "Nothing was written.");
        await Each(50, (u, p) => u.Add(p)).CommitAsync();
        await Each(50, (u, p) => u.Upsert(p), from: 50).CommitAsync();
        await Each(100, (u, p) => u.Upsert(p with { Text = "changed" })).CommitAsync();
        Check.Equal(100, await partition.Query().NewestFirst().Where(x => x.Text == "changed").CountAsync(), "100 changes are 100 operations.");
        await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => Each(51, (u, p) => u.Delete<Post>(p.Id)).CommitAsync(), "51 deletes are 102 operations.");
        await Each(50, (u, p) => u.Delete<Post>(p.Id)).CommitAsync();
        Check.Equal(50, (await partition.LatestAsync(1000)).Items.Count, "Records left.");
    }

    // N-9

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "N-9")]
    [Trait("Rule", "G-5")]
    public async Task Records_from_before_come_after_all_others_once_they_are_indexed(bool writtenByLibrary)
    {
        string[] old = ["b/2", "a/3", "a/1", "b/1", "a/2"];
        var before = Host<Post>(s => Post.DeclareUntracked(s)).Store<Post>();
        foreach (var name in old)
        {
            await (writtenByLibrary ? before.AddAsync(Create(name)) : WriteRawAsync(name[..1], name[2..], ("Text", "old")));
        }

        await AddAsync("b/9", "a/0");
        Check.Null((await Blog.GetAsync("1"))!.AddedAt, "AddedAt of a record from before TrackAdded.");
        Check.Null((await Store.UpsertAsync(Create("a/2", "changed before the reindex"))).AddedAt, "AddedAt after writing to it.");

        Check.Equal(7, await Posts.ReindexAsync(Env, Post.DeclareAcross), "ReindexAsync returns the number of records.");
        string[] expected = ["a/0", "b/9", "a/1", "a/2", "a/3", "b/1", "b/2"];
        await Posts.AssertNewestFirstAsync(App, expected, "After ReindexAsync: new ones first, then those from before by partition and key");

        await Store.UpsertAsync(Create("a/3", "changed"));
        var modified = await Store.In("b").ModifyAsync("2", x => x with { Text = "changed" });
        await Blog.BeginUnitOfWork().Replace(Create("a/1", "changed"), (await Blog.GetAsync("1"))!.ETag).CommitAsync();
        Check.Null(modified!.AddedAt, "AddedAt after ModifyAsync.");
        await Posts.AssertNewestFirstAsync(App, expected, "After writing to the records from before");

        var rows = await RawRowsAsync();
        await Posts.ReindexAsync(Env, Post.DeclareAcross);
        Check.Equal(rows.Count, (await RawRowsAsync()).Count, "Rows in the table after a second ReindexAsync.");
        await Posts.AssertNewestFirstAsync(App, expected, "After a second ReindexAsync");

        await Blog.DeleteAsync("2");
        await AddAsync("a/2");
        await Posts.AssertNewestFirstAsync(App, ["a/2", "a/0", "b/9", "a/1", "a/3", "b/1", "b/2"], "After deleting one from before and adding it again");
    }

    // Random

    [StorageTheory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [Trait("Rule", "N-1")]
    [Trait("Rule", "N-2")]
    [Trait("Rule", "N-3")]
    public async Task Random_writes_and_clocks_keep_the_order_of_creation(int seed)
    {
        var random = new Random(seed);
        var order = new List<Post>();
        for (var step = 0; step < (Env is FakeEnvironment ? 200 : 60); step++)
        {
            var post = new Post(random.Next(3) == 0 ? "b" : "a", $"{random.Next(12):D2}") { Rank = random.Next(4), Text = $"{step}" };
            var index = order.FindIndex(x => (x.Blog, x.Id) == (post.Blog, post.Id));
            var operation = random.Next(5);
            switch (operation)
            {
                case 0:
                    await Check.Capture(() => Store.AddAsync(post));
                    if (index < 0)
                    {
                        order.Add(post);
                    }

                    break;
                case 1 or 2:
                    await (operation == 1 ? Store.UpsertAsync(post) : Store.In(post.Blog).BeginUnitOfWork().Upsert(post).CommitAsync());
                    if (index < 0)
                    {
                        order.Add(post);
                    }
                    else
                    {
                        order[index] = post;
                    }

                    break;
                case 3:
                    await Store.In(post.Blog).ModifyAsync(post.Id, _ => post);
                    if (index >= 0)
                    {
                        order[index] = post;
                    }

                    break;
                default:
                    await Store.In(post.Blog).DeleteAsync(post.Id);
                    if (index >= 0)
                    {
                        order.RemoveAt(index);
                    }

                    break;
            }

            switch (random.Next(4))
            {
                case 0:
                    Time.Advance(TimeSpan.FromSeconds(random.Next(100)));
                    break;
                case 1:
                    Time.AdjustTime(Time.GetUtcNow().AddSeconds(-random.Next(100)));
                    break;
            }

            if (step % 20 == 19)
            {
                var rank = random.Next(4);
                var what = $"Seed {seed}, step {step}";
                await Posts.AssertNewestFirstAsync(App, [.. Enumerable.Reverse(order).Select(x => $"{x.Blog}/{x.Id}")], what);
                Check.Sequence(Enumerable.Reverse(order).Where(x => x.Blog == "a" && x.Rank >= rank), (await Blog.Query().NewestFirst().Where(x => x.Rank >= rank).ToListAsync()).Select(x => x.Value), $"{what}: partition a with Rank >= {rank}.");
                Check.Sequence(Enumerable.Reverse(order).Where(x => x.Rank == rank).Take(3), (await Store.QueryAllPartitions().AllowScan().Where(x => x.Rank == rank).NewestFirst().PageAsync(3)).Items.Select(x => x.Value), $"{what}: the first three of the table with Rank == {rank}.");
            }
        }
    }
}

public sealed class NewestFirstTests_Fake() : NewestFirstTests(new FakeEnvironment());

public sealed class NewestFirstTests_FakeWithShortPages() : NewestFirstTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class NewestFirstTests_Azurite() : NewestFirstTests(new AzuriteEnvironment());

/// <summary>SPEC N-4, N-6, N-7, N-10: what newest first costs, and crashes. Needs the fake.</summary>
[Trait("Area", "Newest first")]
public sealed class NewestFirstFaultTests() : FakeStorageTest
{
    private static Post P(string name, string? text = null) => new(name[..1], name[2..]) { Text = text };

    private static readonly Dictionary<string, (Func<IStore<Post>, Task> Run, string[] After)> Writes = new()
    {
        ["AddAsync"] = (s => s.AddAsync(P("a/9")), ["a/9", "b/1", "a/2", "a/1"]),
        ["UpsertAsync of a new record"] = (s => s.UpsertAsync(P("a/9")), ["a/9", "b/1", "a/2", "a/1"]),
        ["UpsertAsync of an existing record"] = (s => s.UpsertAsync(P("a/1", "changed")), ["b/1", "a/2", "a/1"]),
        ["ModifyAsync"] = (s => s.In("a").ModifyAsync("2", x => x with { Text = "changed" }), ["b/1", "a/2", "a/1"]),
        ["DeleteAsync"] = (s => s.In("a").DeleteAsync("2"), ["b/1", "a/1"]),
        ["unit of work"] = (s => s.In("a").BeginUnitOfWork().Upsert(P("a/8")).Delete<Post>("1").Upsert(P("a/2", "changed")).Upsert(P("a/9")).CommitAsync(), ["a/9", "a/8", "b/1", "a/2"]),
    };

    private static readonly string[] Before = ["b/1", "a/2", "a/1"];

    public static TheoryData<string, string> Faults
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var write in Writes.Keys)
            {
                foreach (var fault in new[] { "crash before", "crash after", "failure before", "lost answer" })
                {
                    data.Add(write, fault);
                }
            }

            return data;
        }
    }

    private static async Task<NewestFirstFaultTests> ArrangeAsync()
    {
        var test = new NewestFirstFaultTests();
        var store = test.Host<Post>(Post.DeclareAcross).Store<Post>();
        foreach (var name in Before.Reverse())
        {
            await store.AddAsync(P(name));
            test.Time.Advance(TimeSpan.FromSeconds(1));
        }

        return test;
    }

    /// <summary>Rows of a table with nothing left over: a record, its index row in the partition and one for the table.</summary>
    private async Task AssertNoLeftoversAsync(int records, string because) =>
        Check.Equal(records * 3, (await RawRowsAsync()).Count, $"{because}: rows in the table. {records} record(s) have 3 rows each (the record, its index row, the row across partitions); more are leftovers. Rows:\n{string.Join("\n", (await RawRowsAsync()).Select(r => $"  {r.PartitionKey} | {r.RowKey}"))}");

    [StorageTheory, MemberData(nameof(Faults))]
    [Trait("Rule", "N-7")]
    public async Task A_fault_at_any_call_of_a_write_hides_no_record_and_shows_none_twice(string write, string fault)
    {
        var (run, after) = Writes[write];
        for (var n = 1; ; n++)
        {
            Assert.True(n < 200, $"{write}: more than 200 backend calls for one write.");
            await using var test = await ArrangeAsync();
            var host = test.Host<Post>(Post.DeclareAcross);
            var error = new InvalidDataException("injected");
            if (fault == "crash before")
            {
                host.Fake.CrashBefore(_ => true, n);
            }
            else if (fault == "crash after")
            {
                host.Fake.CrashAfter(_ => true, n);
            }
            else if (fault == "failure before")
            {
                host.Fake.FailBefore(_ => true, error, n);
            }
            else
            {
                host.Fake.FailAfter(_ => true, error, n);
            }

            var exception = await Check.Capture(() => run(host.Store<Post>()));

            var what = $"{write}, {fault} call {n}{(fault == "lost answer" ? " (it took effect, but threw)" : "")}. Calls:\n{host.Fake.Log}\n";
            var other = test.Host<Post>(Post.DeclareAcross);
            var store = other.Store<Post>();
            var now = (await store.QueryAllPartitions().AllowScan().ToListAsync()).Select(Posts.Name).ToHashSet();
            var changed = (await store.In("a").GetAsync("2"))?.Value.Text ?? (await store.In("a").GetAsync("1"))?.Value.Text;
            var written = write is "ModifyAsync" or "UpsertAsync of an existing record" ? changed is not null : now.SetEquals(after);
            Assert.True(written || now.SetEquals(Before), $"{what}The records must be as before or as after the write, but are {string.Join(", ", now)}.");
            await Posts.AssertNewestFirstAsync(other, written ? after : Before, what);
            if (exception is null)
            {
                Assert.True(written, $"{what}The write reported success, but was not done.");
            }
            else if (fault == "failure before")
            {
                Assert.True(ReferenceEquals(exception, error), $"{what}The exception of the backend must pass through (B-6), but was {exception}");
                Assert.True(!written, $"{what}The record was written, so failing to remove a row afterwards must not fail the operation.");
                await test.AssertNoLeftoversAsync(now.Count, $"{what}If the creation fails the row is removed");
            }
            else if (fault == "lost answer")
            {
                // B-8: if it was the write of the records, they are written and keep their rows, which the check above has seen.
                Assert.True(ReferenceEquals(exception, error), $"{what}The exception of the backend must pass through (B-6, B-8), but was {exception}");
            }

            // The same write again, now that rows may be left over from the crash.
            test.Time.Advance(TimeSpan.FromMinutes(1));
            if (!written || write.StartsWith("Upsert", StringComparison.Ordinal))
            {
                var retry = await Check.Capture(() => run(store));
                Assert.True(retry is null, $"{what}Repeating the write failed: {retry}");
                await Posts.AssertNewestFirstAsync(other, after, $"{what}After repeating the write");
            }

            await Posts.ReindexAsync(test.Env, Post.DeclareAcross);
            await Posts.AssertNewestFirstAsync(other, after, $"{what}After ReindexAsync");
            await test.AssertNoLeftoversAsync(after.Length, $"{what}After ReindexAsync");
            if (host.Fake.Calls.Count < n)
            {
                break;
            }
        }
    }

    [StorageTheory]
    [InlineData("AddAsync", false)]
    [InlineData("AddAsync", true)]
    [InlineData("UpsertAsync of a new record", false)]
    [InlineData("UpsertAsync of a new record", true)]
    [InlineData("unit of work", false)]
    [InlineData("unit of work", true)]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "N-7")]
    public async Task A_creation_whose_answer_is_lost_is_found_across_partitions(string write, bool readsFailToo)
    {
        await using var test = await ArrangeAsync();
        var host = test.Host<Post>(Post.DeclareAcross);
        var (error, blind) = (new InvalidDataException("answer lost"), new InvalidDataException("cannot read"));
        var written = false;
        host.Fake.RunAfter(c => c.IsRecordWrite, () => Task.FromResult(written = true));
        host.Fake.FailAfter(c => c.IsRecordWrite, error);
        if (readsFailToo)
        {
            host.Fake.FailBefore(c => written && c.IsRead, blind, times: int.MaxValue);
        }

        var exception = await Check.Capture(() => Writes[write].Run(host.Store<Post>()));

        var what = $"{write}: the write of the record took effect, but threw{(readsFailToo ? ", and every read after it fails, so the library cannot find out" : "")}. Calls:\n{host.Fake.Log}\n";
        Assert.True(ReferenceEquals(exception, error), $"{what}The exception of the write must pass through (B-8), but was: {exception?.ToString() ?? "none"}");
        var other = test.Host<Post>(Post.DeclareAcross);
        Check.Sequence(Writes[write].After[..3], (await other.Store<Post>().LatestAsync(3)).Items.Select(Posts.Name), $"{what}The records exist, so their rows across partitions must not be removed: LatestAsync(3) of the store.");
        await Posts.AssertNewestFirstAsync(other, Writes[write].After, what);
    }

    [StorageFact]
    [Trait("Rule", "N-7")]
    public async Task Leftovers_of_a_deleted_record_do_not_show_when_it_is_added_again()
    {
        await using var test = await ArrangeAsync();
        var host = test.Host<Post>(Post.DeclareAcross);
        host.Fake.FailBefore(c => c.IsClaimWrite, new InvalidDataException("injected"));

        await host.Store<Post>().In("a").DeleteAsync("1");
        await Posts.AssertNewestFirstAsync(host, ["b/1", "a/2"], "After deleting 1, whose row across partitions could not be removed");
        test.Time.Advance(TimeSpan.FromMinutes(1));
        await host.Store<Post>().AddAsync(P("a/1"));

        await Posts.AssertNewestFirstAsync(host, ["a/1", "b/1", "a/2"], "After adding it again");
    }

    [StorageTheory]
    [InlineData("AddAsync, key exists")]
    [InlineData("AddAsync, unique value taken")]
    [InlineData("unit of work, one write fails")]
    [Trait("Rule", "N-7")]
    public async Task A_rejected_creation_leaves_no_row(string what)
    {
        var host = Host<Post>(Post.DeclareAcross);
        var store = host.Store<Post>();
        await store.AddAsync(new Post("a", "1"));
        var rows = (await RawRowsAsync()).Count;

        await Check.ThrowsAsync<Exception>(() => what switch
        {
            "AddAsync, key exists" => store.AddAsync(P("a/1")),
            "AddAsync, unique value taken" => AddSlugAsync(),
            _ => store.In("a").BeginUnitOfWork().Add(P("a/2")).Add(P("a/1")).CommitAsync(),
        }, $"{what}.");

        Check.Equal(what == "AddAsync, unique value taken" ? rows + 4 : rows, (await RawRowsAsync()).Count, $"{what}: rows in the table. Calls:\n{host.Fake.Log}");

        async Task AddSlugAsync()
        {
            // A record with a unique value has four rows.
            await store.AddAsync(new Post("a", "2") { Slug = "s" });
            await store.AddAsync(new Post("a", "3") { Slug = "s" });
        }
    }

    [StorageTheory]
    [InlineData("AddAsync", "add", false)]
    [InlineData("AddAsync", "upsert", false)]
    [InlineData("UpsertAsync of a new record", "add", false)]
    [InlineData("UpsertAsync of a new record", "upsert", false)]
    [InlineData("UpsertAsync of an existing record", "delete", false)]
    [InlineData("UpsertAsync of an existing record", "delete and add", false)]
    [InlineData("ModifyAsync", "delete and add", false)]
    [InlineData("DeleteAsync", "delete", false)]
    [InlineData("DeleteAsync", "delete and add", false)]
    [InlineData("unit of work", "delete and add", false)]
    [InlineData("AddAsync", "add", true)]
    [InlineData("AddAsync", "upsert", true)]
    [InlineData("UpsertAsync of a new record", "add", true)]
    [InlineData("UpsertAsync of a new record", "upsert", true)]
    [InlineData("UpsertAsync of an existing record", "delete", true)]
    [InlineData("UpsertAsync of an existing record", "delete and add", true)]
    [InlineData("ModifyAsync", "delete and add", true)]
    [InlineData("DeleteAsync", "delete", true)]
    [InlineData("DeleteAsync", "delete and add", true)]
    [InlineData("unit of work", "delete and add", true)]
    [Trait("Rule", "N-7")]
    public async Task Another_instance_at_any_call_of_a_write_leaves_no_row_and_hides_no_record(string write, string other, bool sameTick)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 200, $"{write}: more than 200 backend calls for one write.");
            await using var test = await ArrangeAsync();
            var (host, second) = (test.Host<Post>(Post.DeclareAcross), test.Host<Post>(Post.DeclareAcross).Store<Post>());
            var id = write switch { "AddAsync" or "UpsertAsync of a new record" => "9", "UpsertAsync of an existing record" or "unit of work" => "1", _ => "2" };
            // Either the clock moves on between the two instances, or both write at the same tick: then the rows across partitions of a record created by both are the same, and the loser must not remove that of the winner (N-7).
            var step = sameTick ? TimeSpan.Zero : TimeSpan.FromSeconds(1);
            host.Fake.RunBefore(_ => true, () => Check.Capture(async () =>
            {
                test.Time.Advance(step);
                switch (other)
                {
                    case "add":
                        await second.AddAsync(P($"a/{id}", "other"));
                        break;
                    case "upsert":
                        await second.UpsertAsync(P($"a/{id}", "other"));
                        break;
                    default:
                        await second.In("a").DeleteAsync(id);
                        if (other == "delete and add")
                        {
                            await second.AddAsync(P($"a/{id}", "other"));
                        }

                        break;
                }

                test.Time.Advance(step);
            }), n);

            var exception = await Check.Capture(() => Writes[write].Run(host.Store<Post>()));

            var what = $"{write}, another instance does '{other}' just before call {n}{(sameTick ? ", at the same tick of the clock" : ", a second earlier")}. Outcome: {exception?.GetType().Name ?? "success"}. Calls:\n{host.Fake.Log}\n";
            Assert.True(exception is null or DuplicateKeyException or ConcurrencyException, $"{what}Unexpected exception: {exception}");
            var reader = test.Host<Post>(Post.DeclareAcross);
            await Posts.AssertNewestFirstAsync(reader, null, what);
            await test.AssertNoLeftoversAsync(await reader.Store<Post>().QueryAllPartitions().AllowScan().CountAsync(), what);
            if (host.Fake.Calls.Count < n)
            {
                break;
            }
        }
    }

    // N-6, N-10

    [StorageFact]
    [Trait("Rule", "N-6")]
    [Trait("Rule", "N-10")]
    public async Task Without_acrossPartitions_creating_takes_one_call_with_two_operations()
    {
        // No other index: W-2 says nothing about the number of calls with one.
        var host = Host<Post>(s => s.Partition(x => x.Blog).Key(x => x.Id).TrackAdded());
        var store = host.Store<Post>();

        var added = await store.AddAsync(P("a/1"));
        Check.Equal(1, host.Fake.Calls.Count, $"Backend calls of AddAsync. Calls:\n{host.Fake.Log}");
        Check.Equal(2, host.Fake.Calls[0].Operations.Count, "Operations of AddAsync: the record and its index row.");

        host.Fake.ClearLog();
        await store.ReplaceAsync(P("a/1", "changed"), added.ETag);
        Check.Sequence([1], Batches(host), $"Operations per batch of ReplaceAsync: only the record. Calls:\n{host.Fake.Log}");

        host.Fake.ClearLog();
        await store.In("a").DeleteAsync("1");
        Check.Sequence([2], Batches(host), $"Operations per batch of DeleteAsync: the record and its index row. Calls:\n{host.Fake.Log}");

        static IEnumerable<int> Batches(TestHost host) => host.Fake.Calls.Where(c => c.Kind == CallKind.Execute).Select(c => c.Operations.Count);
    }

    [StorageFact]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "U-1")]
    public async Task With_acrossPartitions_a_row_is_written_before_the_record_and_removed_after_it()
    {
        var host = Host<Post>(Post.DeclareAcross);
        var store = host.Store<Post>();
        foreach (var (what, run, before, after) in new (string, Func<Task>, bool, bool)[]
        {
            ("AddAsync", () => store.AddAsync(P("a/1")), true, false),
            ("UpsertAsync of an existing record", () => store.UpsertAsync(P("a/1", "changed")), false, false),
            ("DeleteAsync", () => store.In("a").DeleteAsync("1"), false, true),
            ("a unit of work that adds 3", () => store.In("a").BeginUnitOfWork().Add(P("a/1")).Add(P("a/2")).Add(P("a/3")).CommitAsync(), true, false),
        })
        {
            host.Fake.ClearLog();
            await run();
            var writes = host.Fake.Calls.Where(c => c.Kind == CallKind.Execute).ToList();
            var record = writes.FindIndex(c => c.IsRecordWrite);
            Check.Equal(1, writes.Count(c => c.IsRecordWrite), $"{what}: batches in the partition of the records. Calls:\n{host.Fake.Log}");
            Check.Equal((before, after), (writes.FindIndex(c => c.IsClaimWrite) is >= 0 and var first && first < record, writes.FindLastIndex(c => c.IsClaimWrite) > record), $"{what}: writes to the reserved partition before and after the batch of the record. Calls:\n{host.Fake.Log}");
        }
    }

    // N-4

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "N-4")]
    public async Task Latest_reads_as_much_from_a_large_store_as_from_a_small_one(bool acrossPartitions)
    {
        var rows = new List<(int First, int Second, string Log)>();
        foreach (var count in new[] { 30, 1500 })
        {
            await using var test = new NewestFirstFaultTests();
            var writer = test.Host<Post>(Post.DeclareAcross).Store<Post>();
            foreach (var chunk in Enumerable.Range(0, count).Chunk(40))
            {
                var unit = writer.In("a").BeginUnitOfWork();
                foreach (var i in chunk)
                {
                    unit.Add(new Post("a", $"{i * 7 % count:D5}"));
                }

                await unit.CommitAsync();
            }

            var host = test.Host<Post>(Post.DeclareAcross);
            Func<int, string?, Task<Page<Post>>> latest = acrossPartitions ? (n, c) => host.Store<Post>().LatestAsync(n, c) : (n, c) => host.Store<Post>().In("a").LatestAsync(n, c);
            var page = await latest(10, null);
            Check.Equal(10, page.Items.Count, $"Records of LatestAsync(10) with {count} records.");
            var first = host.Fake.RowsReturned;
            page = await latest(10, page.Cursor);
            Check.Equal(10, page.Items.Count, $"Records of the second page with {count} records.");
            rows.Add((first, host.Fake.RowsReturned - first, host.Fake.Log));
        }

        Assert.True(rows[1].First <= rows[0].First + 10, $"LatestAsync(10) returned {rows[0].First} backend rows with 30 records and {rows[1].First} with 1,500; the number must not grow with the store. Calls:\n{rows[1].Log}");
        Assert.True(rows[1].Second <= rows[0].Second + 10, $"The second page returned {rows[0].Second} backend rows with 30 records and {rows[1].Second} with 1,500. Calls:\n{rows[1].Log}");
        Assert.True(rows[1].First <= 60, $"LatestAsync(10) reads only about 10 records, but {rows[1].First} backend rows were returned. Calls:\n{rows[1].Log}");
    }
}
