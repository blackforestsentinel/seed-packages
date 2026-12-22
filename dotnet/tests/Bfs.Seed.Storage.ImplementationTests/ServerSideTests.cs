namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class ServerSideTests
{
    private readonly Env env = new(s => { Setup.Users(s); Setup.Everything(s); Setup.Plain(s); });

    [Fact]
    public async Task Conditions_are_sent()
    {
        var store = env.Store<Everything>();
        var guid = Guid.NewGuid();
        for (var i = 0; i < 50; i++)
        {
            await store.AddAsync(new Everything
            {
                Id = i, Text = "t" + i, Flag = i == 7, Int = i, Double = i, Guid = i == 7 ? guid : Guid.NewGuid(), DateTime = new DateTime(2001, 1, 1).AddDays(i),
                Offset = new DateTimeOffset(2001, 1, 1, 0, 0, 0, default).AddDays(i), Decimal = i == 7 ? 1.50m : 0, Color = i == 7 ? Color.Blue : Color.Red, Date = new DateOnly(2001, 1, 1).AddDays(i),
            });
        }

        var query = store.In("p").Query();
        var date = new DateTimeOffset(2001, 1, 8, 0, 0, 0, TimeSpan.Zero);
        System.Linq.Expressions.Expression<Func<Everything, bool>>[] conditions =
        [
            e => e.Text == "t7", e => e.Flag, e => e.Int == 7, e => e.Int > 6 && e.Text == "t7", e => e.Double == 7, e => e.Guid == guid, e => e.DateTime == date.UtcDateTime,
            e => e.Offset == date, e => e.Decimal == 1.5m, e => e.Color == Color.Blue, e => e.Date == new DateOnly(2001, 1, 8), e => e.Text!.StartsWith("t7"), e => e.Id == 7,
        ];
        foreach (var condition in conditions)
        {
            env.Faults.Reset();
            Assert.Equal(7, Assert.Single(await query.Where(condition).ToListAsync()).Value.Id);
            Assert.True(env.Faults.RowsReturned == 1, $"{condition}: {env.Faults.RowsReturned}");
            env.Faults.Reset();
            Assert.Single(await store.QueryAllPartitions().AllowScan().Where(condition).ToListAsync());
            Assert.True(env.Faults.RowsReturned == 1, $"{condition}: {env.Faults.RowsReturned}");
        }

        var many = Enumerable.Range(0, 500).Select(i => "t" + i * 3).ToArray();
        Assert.Equal(17, await query.Where(e => many.Contains(e.Text)).CountAsync());
        var quote = "x' or RowKey ge '";
        Assert.Empty(await query.Where(e => e.Text == quote).ToListAsync());
        string[] none = [];
        env.Faults.Reset();
        Assert.Empty(await query.Where(e => none.Contains(e.Text)).ToListAsync());
        Assert.Empty(env.Faults.Calls);
    }

    [Fact]
    public async Task Index_query_reads_only_its_range()
    {
        for (var i = 0; i < 100; i++)
            await env.Store<User>().AddAsync(new User("t", $"u{i:D3}", null, $"n{i}", i % 10, i));
        var users = env.Store<User>().In("t").Query();
        env.Faults.Reset();
        Assert.Equal(10, (await users.Where(u => u.Age == 3).ToListAsync()).Count);
        Assert.Equal(20, env.Faults.RowsReturned);
        env.Faults.Reset();
        Assert.NotNull(await users.Where(u => u.Name == "n5").FirstOrDefaultAsync());
        Assert.Equal(2, env.Faults.RowsReturned);
        env.Faults.Reset();
        Assert.Equal(3, (await users.OrderByDescending(u => u.Score).PageAsync(3)).Items.Count);
        Assert.InRange(env.Faults.RowsReturned, 1, 8);
        env.Faults.Reset();
        Assert.NotNull(await users.FirstOrDefaultAsync());
        Assert.Equal(1, env.Faults.RowsReturned);
    }

    [Fact]
    public async Task Backend_exceptions_and_cancellation_pass()
    {
        await env.Store<User>().AddAsync(new User("t", "1"));
        env.Faults.Reset();
        env.Faults.Before = _ => throw new LostException("x");
        await Assert.ThrowsAsync<LostException>(() => env.Store<User>().In("t").Query().ToListAsync());
        await Assert.ThrowsAsync<LostException>(() => env.Store<User>().In("t").GetAsync("1"));
        await Assert.ThrowsAsync<LostException>(() => env.Store<User>().LatestAsync(1));
        env.Faults.Reset();
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Store<User>().In("t").Query().ToListAsync(cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Store<User>().AddAsync(new User("t", "2"), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Store<User>().In("t").BeginUnitOfWork().Delete<User>("1").CommitAsync(cancelled));
        Assert.Empty(env.Faults.Calls);
    }

    [Fact]
    public async Task Newest_order_with_a_clock_that_stands_still()
    {
        var users = env.Store<User>();
        var work = users.In("t").BeginUnitOfWork();
        for (var i = 0; i < 10; i++)
            work.Add(new User("t", $"{9 - i}"));
        await work.CommitAsync();
        var added = await users.AddAsync(new User("t", "a"));
        Assert.NotNull(added.AddedAt);
        var changed = await users.UpsertAsync(new User("t", "5", "z@x"));
        Assert.Equal(changed.AddedAt, (await users.In("t").GetAsync("5"))!.AddedAt);
        Assert.Equal("a0123456789", string.Concat((await users.LatestAsync(50)).Items.Select(i => i.Value.Id)));
        await users.In("t").DeleteAsync("5");
        await users.AddAsync(new User("t", "5"));
        Assert.Equal("5a012346789", string.Concat((await users.In("t").LatestAsync(50)).Items.Select(i => i.Value.Id)));
        Assert.Null((await env.Store<Plain>().AddAsync(new Plain("p", "1"))).AddedAt);
        await Assert.ThrowsAsync<ScanNotAllowedException>(() => users.QueryAllPartitions().NewestFirst().ToListAsync());
        await Assert.ThrowsAsync<ScanNotAllowedException>(() => users.QueryAllPartitions().NewestFirst().Where(u => u.Age == 1).PageAsync(1));
        Assert.Equal("5", (await users.QueryAllPartitions().NewestFirst().FirstOrDefaultAsync())!.Value.Id);
    }

    [Fact]
    public async Task Longest_keys_work_with_every_index()
    {
        var other = env.Another(s => s.AddStore<User>("long", b => b.Partition(u => u.Tenant).Key(u => u.Id).Index(u => u.Name).UniqueIndex(u => u.Email).UniqueIndex(u => u.Bio, IndexScope.Global).TrackAdded(true)));
        var users = other.Store<User>();
        string Long(string end) => new string('k', 1024 - end.Length) + end;
        for (var i = 0; i < 5; i++)
            await users.AddAsync(new User(Long("p"), Long($"{i}"), new string('ü', 256), new string('n', 2000) + i % 2) { Bio = new string('\ud83d', 255) + i }).ContinueWith(_ => { });
        await users.In(Long("p")).DeleteAsync(Long("0"));
        for (var i = 0; i < 5; i++)
            await users.UpsertAsync(new User(Long("p"), Long($"{i}"), new string('ü', 255) + i, new string('n', 2000) + i % 2) { Bio = new string('\ud83d', 255) + i });
        Assert.Equal(5, (await users.LatestAsync(10)).Items.Count);
        Assert.Equal("02413", string.Concat((await users.In(Long("p")).Query().OrderBy(u => u.Name).ToListAsync()).Select(u => u.Value.Id[^1])));
        Assert.Equal("43210", string.Concat((await users.In(Long("p")).Query().NewestFirst().ToListAsync()).Select(u => u.Value.Id[^1])));
        await Assert.ThrowsAsync<ArgumentException>(() => users.AddAsync(new User("p", "x", new string('a', 257))));
    }
}
