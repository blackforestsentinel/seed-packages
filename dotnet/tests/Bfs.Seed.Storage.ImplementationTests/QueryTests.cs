using System.Linq.Expressions;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class QueryTests : IAsyncDisposable
{
    public sealed record Item(string Pk, int No, string Code)
    {
        public string? Name { get; init; }
        public string? Free { get; init; }
        public int? Age { get; init; }
        public int Level { get; init; } = 3;
        public decimal Price { get; init; }
        public Color Color { get; init; }
        public Color? MaybeColor { get; init; }
        public bool Flag { get; init; }
        public Guid Guid { get; init; }
        public DateTime Time { get; init; } = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public DateOnly Date { get; init; }
        public double Weight { get; init; }
        public Address? Address { get; init; }
    }

    private static readonly string?[] Names = [null, "", "a", "ab", "abc", "B", "b'x", "ü", "\ud83d\ude00", "a-b", "a b", new string('a', 600), new string('a', 600) + "b", new string('a', 199), new string('a', 200), new string('a', 201), new string('a', 199) + "b", new string('a', 500), new string('a', 501)];

    private static void Configure(IServiceCollection services)
    {
        // On Azurite the table name carries a random suffix; the other tables and the overflow container then get it too, so that they are this test's own.
        var suffix = TableName.Value!["items".Length..];
        services
            .AddStore<Item>(TableName.Value!, b => b.Partition(i => i.Pk).Key(i => i.No, i => i.Code).Index(i => i.Name).Index(i => i.Name, descending: true, name: "NameDown")
                .Index(i => i.Age).Index(i => i.Level, descending: true).Index(i => i.Date).UniqueIndex(i => i.Guid).TrackAdded(acrossPartitions: true))
            .AddStore<Plain>("plain" + suffix, b => b.Partition(p => p.Pk).Key(p => p.Id))
            .AddStore<Note>("plain" + suffix, b => b.Kind("Note").Partition(p => p.Tenant).Key(p => p.Id));
        if (suffix.Length > 0)
            services.Configure<SentinelStorageOptions>(o => o.OverflowContainer = "over" + suffix);
    }

    private static readonly ThreadLocal<string> TableName = new(() => "items");

    private Env env = new(Configure);

    private readonly Random random = new(7);

    private IStore<Item> Items => env.Store<Item>();

    private async Task<List<Item>> FillAsync(int count)
    {
        var result = new List<Item>();
        for (var i = 0; i < count; i++)
        {
            var item = new Item("p", random.Next(-count, count), Names[random.Next(2, Names.Length - 8)]!)
            {
                Name = Names[random.Next(Names.Length)],
                Free = random.Next(10) == 0 ? new string('f', 40_000) + i : Names[random.Next(Names.Length)],
                Age = random.Next(4) == 0 ? null : random.Next(-5, 5),
                Level = random.Next(5),
                Price = random.Next(3) + new[] { 0m, 0.0m, 0.50m, 0.5m }[random.Next(4)],
                Color = (Color)random.Next(3),
                MaybeColor = random.Next(2) == 0 ? null : (Color)random.Next(3),
                Flag = random.Next(2) == 0,
                Guid = Guid.NewGuid(),
                Time = new DateTime(2000 + random.Next(4), 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Date = new DateOnly(2000 + random.Next(4), 1, 1),
                Weight = random.Next(3) - 1.5,
            };
            if (result.Any(r => r.No == item.No && r.Code == item.Code))
                continue;
            result.Add(item);
            await Items.AddAsync(item);
        }

        return result;
    }

    /// <summary>Conditions with what they mean where C# would throw for null.</summary>
    private (Expression<Func<Item, bool>> Condition, Func<Item, bool>? Meaning)[] Conditions()
    {
        var text = Names[random.Next(2, Names.Length)]!;
        var maybe = Names[random.Next(Names.Length)];
        var number = random.Next(-5, 5);
        int? nullable = random.Next(3) == 0 ? null : number;
        var price = random.Next(3) + 0.5m;
        var color = (Color)random.Next(3);
        var year = new DateTime(2000 + random.Next(4), 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var date = new DateOnly(2000 + random.Next(4), 1, 1);
        string?[] names = [.. Names.Where(_ => random.Next(2) == 0)];
        var numbers = Enumerable.Range(-40, 80).Where(_ => random.Next(2) == 0).ToList();
        return
        [
            (i => i.Name == maybe, null),
            (i => i.Name != maybe, null),
            (i => i.Free != text, null),
            (i => i.Free == text, null),
            (i => i.Name!.StartsWith(text), i => i.Name?.StartsWith(text, StringComparison.Ordinal) == true),
            (i => i.Free!.StartsWith(text, StringComparison.Ordinal), i => i.Free?.StartsWith(text, StringComparison.Ordinal) == true),
            (i => !i.Name!.StartsWith(text), i => i.Name?.StartsWith(text, StringComparison.Ordinal) != true),
            (i => string.Compare(i.Name, text) > 0, i => string.CompareOrdinal(i.Name, text) > 0),
            (i => string.CompareOrdinal(i.Name, text) <= 0, null),
            (i => i.Code.CompareTo(text) >= 0, i => string.CompareOrdinal(i.Code, text) >= 0),
            (i => string.CompareOrdinal(i.Free, text) < 0, null),
            (i => names.Contains(i.Name), null),
            (i => numbers.Contains(i.No), null),
            (i => !numbers.Contains(i.No), null),
            (i => names.Contains(i.Free), null),
            (i => i.Age == nullable, null),
            (i => i.Age != nullable, null),
            (i => i.Age > number, null),
            (i => !(i.Age > number), null),
            (i => i.Age.HasValue, null),
            (i => i.Age.HasValue && i.Age.Value < number, null),
            (i => i.Level >= number && i.Level < number + 2, null),
            (i => i.Level == 3, null),
            (i => number <= i.No, null),
            (i => i.No == number || i.Age == number, null),
            (i => i.Price == price, null),
            (i => i.Price > price, null),
            (i => i.Price != price, null),
            (i => i.Color == color, null),
            (i => i.Color != color, null),
            (i => i.Color > color, null),
            (i => i.MaybeColor == color, null),
            (i => i.Flag, null),
            (i => !i.Flag, null),
            (i => i.Flag == false, null),
            (i => i.Time >= year, null),
            (i => i.Time < year && i.Date == date, null),
            (i => i.Date > date, null),
            (i => i.Weight < 0 || i.Weight == 0.5, null),
            (i => true, null),
            (i => number > 100, null),
            (i => i.No > 3 && i.No <= 20, null),
            (i => i.Guid != Guid.Empty, null),
        ];
    }

    private static Func<Item, bool> Meaning((Expression<Func<Item, bool>> Condition, Func<Item, bool>? Meaning) c) => c.Meaning ?? c.Condition.Compile();

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task Same_results_as_in_memory(int? shortPages)
    {
        env.Tables.ShortPages = shortPages;
        await CompareAsync(shortPages is null ? 150 : 40, shortPages is null ? 12 : 3);
    }

    [Fact]
    public async Task Same_results_on_azurite()
    {
        TableName.Value = "items" + Guid.NewGuid().ToString("N")[..10];
        env = Env.OnAzurite(Configure, AzuriteTests.ConnectionString());
        TableName.Value = "items";
        await CompareAsync(40, 1);
    }

    private async Task CompareAsync(int count, int rounds)
    {
        var all = await FillAsync(count);
        for (var round = 0; round < rounds; round++)
        {
            var conditions = Conditions();
            foreach (var one in conditions)
            {
                var two = conditions[random.Next(conditions.Length)];
                foreach (var chosen in new[] { new[] { one }, [one, two] })
                {
                    var query = chosen.Aggregate(Items.In("p").Query(), (q, c) => q.Where(c.Condition));
                    var expected = all.Where(i => chosen.All(c => Meaning(c)(i))).OrderBy(i => i.No).ThenBy(i => i.Code, StringComparer.Ordinal).ToList();
                    var name = string.Join(" && ", chosen.Select(c => c.Condition));
                    Same(expected, await query.ToListAsync(), name + query.Explain(), ignoreOrder: query.Explain() is null);
                    Assert.Equal(expected.Count, await query.CountAsync());
                    Assert.Equal(expected.FirstOrDefault(), (await query.FirstOrDefaultAsync())?.Value, ItemComparer.Instance);
                    Same(expected, await PagesAsync(query, 7), name + " pages");

                    var ages = query.OrderBy(i => i.Age);
                    Same([.. expected.OrderBy(i => i.Age is null).ThenBy(i => i.Age)], await PagesAsync(ages, 9), name + " by age");
                    var levels = query.OrderByDescending(i => i.Level);
                    Same([.. expected.OrderByDescending(i => i.Level)], await levels.ToListAsync(), name + " by level");
                    Same([.. expected.OrderBy(i => i.Name is null).ThenBy(i => i.Name, StringComparer.Ordinal)], await PagesAsync(query.OrderBy(i => i.Name), 5), name + " by name");
                    Same([.. expected.OrderBy(i => i.Name is null).ThenByDescending(i => i.Name, StringComparer.Ordinal)], await PagesAsync(query.OrderByDescending(i => i.Name), 5), name + " by name desc");
                    Same([.. expected.OrderByDescending(all.IndexOf)], await PagesAsync(query.NewestFirst(), 11), name + " newest");
                    var scan = chosen.Aggregate(Items.QueryAllPartitions().AllowScan(), (q, c) => q.Where(c.Condition));
                    Same(expected, await PagesAsync(scan, 50), name + " scan");
                    Same([.. expected.OrderByDescending(all.IndexOf)], await PagesAsync(scan.NewestFirst(), 50), name + " newest across");
                }
            }
        }
    }

    private sealed class ItemComparer : IEqualityComparer<Item?>
    {
        public static readonly ItemComparer Instance = new();

        public bool Equals(Item? x, Item? y) => x?.Guid == y?.Guid;

        public int GetHashCode(Item? obj) => 0;
    }

    private static void Same(List<Item> expected, IEnumerable<Stored<Item>> actual, string name, bool ignoreOrder = false)
    {
        var left = expected.Select(i => (i.No, i.Code)).ToList();
        var right = actual.Select(i => (i.Value.No, i.Value.Code)).ToList();
        if (!left.SequenceEqual(right))
            Assert.Fail($"{name}\nexpected {string.Join(" ", left)}\nactual   {string.Join(" ", right)}");
    }

    private static async Task<List<Stored<Item>>> PagesAsync(IStoreQuery<Item> query, int size)
    {
        var result = new List<Stored<Item>>();
        string? cursor = null;
        do
        {
            var page = await query.PageAsync(size, cursor);
            result.AddRange(page.Items);
            cursor = page.Cursor;
            if (cursor is not null)
            {
                Assert.Equal(size, page.Items.Count);
                Assert.Equal(cursor, Uri.EscapeDataString(cursor));
            }
        }
        while (cursor is not null);
        return result;
    }

    [Fact]
    public async Task Cursors_are_bound_to_their_query()
    {
        await FillAsync(60);
        var query = Items.In("p").Query().Where(i => i.No > -100);
        var cursor = (await query.PageAsync(5)).Cursor!;
        Assert.Equal(3, (await query.PageAsync(3, cursor)).Items.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => query.Where(i => i.Flag).PageAsync(5, cursor));
        await Assert.ThrowsAsync<ArgumentException>(() => query.OrderBy(i => i.Age).PageAsync(5, cursor));
        await Assert.ThrowsAsync<ArgumentException>(() => Items.In("q").Query().Where(i => i.No > -100).PageAsync(5, cursor));
        foreach (var bad in new[] { "", "x", "!", cursor + "A", cursor[1..], "ü", new string('A', 100), "====", "A A" })
            await Assert.ThrowsAsync<ArgumentException>(() => query.PageAsync(5, bad));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAsync(1001));
    }

    [Fact]
    public async Task Forbidden_conditions()
    {
        await FillAsync(20);
        var query = Items.In("p").Query();
        Expression<Func<Item, bool>>[] forbidden =
        [
            i => i.Name!.Contains("a"), i => i.Name == i.Free, i => i.Address!.Street == "a", i => i.Name!.Length > 1, i => i.Name!.ToLower() == "a",
            i => i.Age + 1 == 2, i => i.Name!.StartsWith("a", StringComparison.OrdinalIgnoreCase), i => i.Name!.EndsWith("a"), i => i.Flag || i.Name!.Contains("b"),
        ];
        foreach (var condition in forbidden)
        {
            var exception = await Assert.ThrowsAsync<NotSupportedException>(() => query.Where(condition).ToListAsync());
            Assert.True(query.Where(condition).Explain().RequiresClientEvaluation);
        }

        Assert.NotEmpty(await query.Where(i => i.Name != null && i.Name.Contains("a")).AllowClientEvaluation().ToListAsync());
        await Assert.ThrowsAsync<ScanNotAllowedException>(() => Items.QueryAllPartitions().ToListAsync());
        Assert.Throws<NotSupportedException>(() => query.OrderBy(i => i.Free));
        Assert.Throws<NotSupportedException>(() => query.OrderBy(i => i.Level));
        Assert.Throws<NotSupportedException>(() => query.OrderBy(i => i.No));
        Assert.Throws<NotSupportedException>(() => query.OrderBy(i => i.Age).OrderBy(i => i.Name));
        Assert.Throws<NotSupportedException>(() => query.NewestFirst().NewestFirst());
        Assert.Throws<NotSupportedException>(() => query.OrderBy(i => i.Age).NewestFirst());
        Assert.Throws<NotSupportedException>(() => Items.QueryAllPartitions().OrderBy(i => i.Age));
        Assert.Throws<InvalidOperationException>(() => env.Store<Plain>().In("p").Query().NewestFirst());
        Assert.Throws<InvalidOperationException>(() => { env.Store<Plain>().LatestAsync(1).GetAwaiter().GetResult(); });
    }

    [Fact]
    public void Explain()
    {
        var query = Items.In("p").Query();
        string[] some = ["a"];
        var guid = Guid.NewGuid();
        void Is(AccessPath path, string? index, IStoreQuery<Item> q) => Assert.Equal((path, index), (q.Explain().Path, q.Explain().IndexName));
        Is(AccessPath.PointRead, null, query.Where(i => i.No == 1 && i.Code == "a").OrderBy(i => i.Age));
        Is(AccessPath.PointRead, null, query.Where(i => i.No == 1 && i.Code == "a").NewestFirst());
        Is(AccessPath.Index, "Age", query.Where(i => i.No == 1).OrderBy(i => i.Age));
        Is(AccessPath.KeyRange, null, query.Where(i => i.No == 1 && i.Age == 1));
        Is(AccessPath.KeyRange, null, query.Where(i => i.No > 1));
        Is(AccessPath.PartitionScan, null, query.Where(i => i.Code == "a"));
        Is(AccessPath.Index, "Guid", query.Where(i => i.Age == 1 && i.Guid == guid));
        Is(AccessPath.Index, "Name", query.Where(i => i.Age == 1 && i.Name!.StartsWith("a")));
        Is(AccessPath.Index, "Name", query.Where(i => some.Contains(i.Name)));
        Is(AccessPath.PartitionScan, null, query.Where(i => i.Age == 1 || i.Name == "a"));
        Is(AccessPath.PartitionScan, null, query.Where(i => i.Age != 1));
        Is(AccessPath.PartitionScan, null, query);
        Is(AccessPath.TableScan, null, Items.QueryAllPartitions().Where(i => i.No == 1 && i.Code == "a"));
        Is(AccessPath.Index, "$newest", Items.QueryAllPartitions().NewestFirst());
        Is(AccessPath.Index, "$newest", query.NewestFirst().Where(i => i.Age == 1));
        Assert.Empty(env.Faults.Calls);
    }

    [Fact]
    public async Task Latest_reads_little_and_pages_survive_changes()
    {
        await Items.AddAsync(new Item("p", 0, "x") { Guid = Guid.NewGuid() });
        for (var i = 1; i < 300; i++)
            await Items.AddAsync(new Item(i % 2 == 0 ? "p" : "q", i, "x") { Guid = Guid.NewGuid() });
        env.Faults.Reset();
        var page = await Items.LatestAsync(10);
        Assert.Equal(Enumerable.Range(290, 10).Reverse(), page.Items.Select(i => i.Value.No));
        Assert.InRange(env.Faults.RowsReturned, 1, 35);
        await Items.AddAsync(new Item("p", 1000, "x") { Guid = Guid.NewGuid() });
        await Items.In("p").DeleteAsync(Key.Of(290, "x"));
        page = await Items.LatestAsync(10, page.Cursor);
        Assert.Equal(Enumerable.Range(280, 10).Reverse(), page.Items.Select(i => i.Value.No));
        env.Faults.Reset();
        Assert.Equal(1000, (await Items.In("p").LatestAsync(1)).Items[0].Value.No);
        Assert.InRange(env.Faults.RowsReturned, 1, 5);
    }

    /// <summary>SPEC B-9, Q-26, Q-30: this fake has no methods for columns, so Select reads whole rows through the defaults of the port.</summary>
    [Fact]
    public async Task Select_and_budget_on_a_backend_that_returns_whole_rows()
    {
        var items = await FillAsync(80);
        var query = Items.In("p").Query().Where(i => i.Level < 4);
        var full = await query.ToListAsync();
        Assert.NotEmpty(full);

        var selected = await query.Select(i => new { i.No, i.Code, i.Free, i.Address }).ToListAsync();
        Assert.Equal(full.Select(i => (i.Value.No, i.Value.Code, i.Value.Free, i.Value.Address, i.ETag, i.AddedAt)), selected.Select(i => (i.Value.No, i.Value.Code, i.Value.Free, i.Value.Address, i.ETag, i.AddedAt)));

        foreach (var ordered in new[] { query.OrderBy(i => i.Name), query.OrderByDescending(i => i.Level), query.NewestFirst(), query })
        {
            var expected = (await ordered.ToListAsync()).Select(i => (i.Value.No, i.Value.Code)).ToList();
            var found = new List<(int, string)>();
            string? cursor = null;
            var calls = 0;
            do
            {
                var page = await ordered.MaxScanned(7).Select(i => new { i.No, i.Code }).PageAsync(5, cursor);
                Assert.True(page.Items.Count <= 5 && (page.Cursor is not null || !page.ScanBudgetEnded));
                found.AddRange(page.Items.Select(i => (i.Value.No, i.Value.Code)));
                cursor = page.Cursor;
                Assert.True(++calls < 200, "Paging does not end.");
            }
            while (cursor is not null);
            Assert.Equal(expected, found);
        }

        Assert.Equal(items.Count, (await Items.In("p").Query().MaxScanned(items.Count).ToListAsync()).Count);
        await Assert.ThrowsAsync<ScanBudgetExceededException>(() => Items.In("p").Query().MaxScanned(items.Count - 1).ToListAsync());
    }

    [Fact]
    public async Task Kinds_do_not_mix()
    {
        foreach (var id in new[] { "(Note)a", "a", "~", "|", "}", "ü", "(", "*", "!" })
        {
            await env.Store<Plain>().AddAsync(new Plain("t", id));
            await env.Store<Note>().AddAsync(new Note("t", id, ""));
        }

        Assert.Equal(9, await env.Store<Plain>().In("t").Query().CountAsync());
        Assert.Equal(9, await env.Store<Note>().In("t").Query().CountAsync());
        Assert.Equal(9, (await env.Store<Plain>().QueryAllPartitions().AllowScan().ToListAsync()).Count);
        foreach (var prefix in new[] { "(", "a", "", "\u00fc" })
        {
            var matches = new[] { "(Note)a", "a", "~", "|", "}", "ü", "(", "*", "!" }.Where(i => i.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            Assert.Equal(matches, (await env.Store<Plain>().In("t").Query().Where(p => p.Id.StartsWith(prefix)).ToListAsync()).Select(p => p.Value.Id).Order(StringComparer.Ordinal));
        }
    }

    /// <summary>Deletes what the test created in Azurite.</summary>
    public ValueTask DisposeAsync() => env.DisposeAsync();
}
