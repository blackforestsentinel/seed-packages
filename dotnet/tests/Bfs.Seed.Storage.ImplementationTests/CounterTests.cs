using Azure;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class CounterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly Env env = new(_ => { });

    private ICounters Counters => env.Counters;

    private List<TableRow> Rows => env.Tables.Rows("sentinelcounters");

    [Fact]
    public async Task Arguments_are_validated()
    {
        var good = new CounterKey("n", "s");
        CounterKey[] bad = [new(null!, "s"), new("", "s"), new(new string('x', 101), "s"), new("n", null!), new("n", new string('x', 401)), new("n", "s", (CounterWindow)99)];
        foreach (var key in bad)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.AddAsync(key));
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.GetAsync(key));
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAsync(key, 1, 1));
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAllAsync([new CounterLimit(key, 1)], 1));
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.GetHistoryAsync(key, Now, Now.AddDays(1)));
        }

        foreach (var id in new[] { "", new string('x', 101) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.AddAsync(good, 1, null, id));
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAsync(good, 1, 1, id));
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAllAsync([new CounterLimit(good, 1)], 1, id));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAsync(good, 0, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAsync(good, 1, -1));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAllAsync([new CounterLimit(good, 1)], 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAllAsync([new CounterLimit(good, -1)], 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAllAsync([], 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.TryAddAllAsync([new CounterLimit(good, 5), new CounterLimit(new CounterKey("n", "s"), 6)], 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.GetHistoryAsync(good with { Window = CounterWindow.Day }, Now, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.GetHistoryAsync(good with { Window = CounterWindow.Day }, Now, Now.AddDays(-1)));
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.GetHistoryAsync(good with { Window = CounterWindow.Day }, Now, Now.AddDays(1001)));
        Assert.Equal(1000, (await Counters.GetHistoryAsync(good with { Window = CounterWindow.Day }, Now.AddHours(-12), Now.AddHours(-12).AddDays(1000))).Count);
        await Assert.ThrowsAsync<ArgumentException>(() => Counters.GetHistoryAsync(good with { Window = CounterWindow.Day }, Now, Now.AddDays(1000)));
        foreach (var name in new[] { null!, "", new string('x', 101) })
            await Assert.ThrowsAsync<ArgumentException>(() => Counters.PurgeAsync(name, Now));
        Assert.Empty(Rows);
        Assert.Equal(1, await Counters.AddAsync(new CounterKey(new string('x', 100), new string('y', 400)), 1, null, new string('z', 100)));
        Assert.Equal(1, await Counters.AddAsync(new CounterKey("n", "")));
    }

    [Fact]
    public async Task Delete_by_scope_and_prefix()
    {
        foreach (var scope in new[] { "t-4|a", "t-4|b", "t-42|a" })
            await Counters.AddAsync(new CounterKey("n", scope), 1, null, "op");

        await Assert.ThrowsAsync<ArgumentException>(() => Counters.DeleteByScopePrefixAsync("n", ""));
        Assert.Equal(1, await Counters.DeleteAsync("n", "t-4|a"));
        Assert.Equal(1, await Counters.DeleteByScopePrefixAsync("n", "t-4|"));
        Assert.Equal(0, await Counters.DeleteByScopePrefixAsync("n", "t-4|"));
        Assert.Equal(2, Rows.Count);
    }

    [Fact]
    public async Task Windows_are_aligned_in_utc()
    {
        var at = new DateTimeOffset(2026, 12, 17, 13, 45, 30, TimeSpan.FromHours(2)); // 11:45:30 UTC, a Thursday
        async Task<CounterValue> Window(CounterWindow window) => (await Counters.GetHistoryAsync(new CounterKey("w", "s", window), at, at.AddTicks(1))).Single();

        var utc = new DateTimeOffset(2026, 12, 17, 11, 45, 0, TimeSpan.Zero);
        Assert.Equal((utc, utc.AddMinutes(1)), Pair(await Window(CounterWindow.Minute)));
        Assert.Equal((utc.AddMinutes(-45), utc.AddMinutes(15)), Pair(await Window(CounterWindow.Hour)));
        var day = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal((day, day.AddDays(1)), Pair(await Window(CounterWindow.Day)));
        Assert.Equal((day.AddDays(-3), day.AddDays(4)), Pair(await Window(CounterWindow.Week)));
        Assert.Equal((new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)), Pair(await Window(CounterWindow.Month)));
        Assert.Equal((new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)), Pair(await Window(CounterWindow.Year)));
        Assert.Equal(new CounterValue(null, null, 0), (await Counters.GetHistoryAsync(new CounterKey("w", "s"), at, at.AddYears(5))).Single());

        // Monday 00:00 starts a week; the end is exclusive.
        var monday = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        var week = new CounterKey("w", "s", CounterWindow.Week);
        await Counters.AddAsync(week, 1, monday.AddTicks(-1));
        await Counters.AddAsync(week, 10, monday);
        Assert.Equal(1, await Counters.GetAsync(week, monday.AddDays(-7)));
        Assert.Equal(10, await Counters.GetAsync(week, monday.AddDays(6).AddHours(23)));
        Assert.Equal(10, await Counters.GetAsync(week, monday.ToOffset(TimeSpan.FromHours(-5))));
        var history = await Counters.GetHistoryAsync(week, monday.AddDays(-8), monday.AddDays(8));
        Assert.Equal([0L, 1, 10, 0], history.Select(h => h.Value));
        Assert.Equal(monday.AddDays(-14), history[0].WindowStart);

        // Leap years and month lengths.
        var february = new CounterKey("w", "s", CounterWindow.Month);
        var months = await Counters.GetHistoryAsync(february, new DateTimeOffset(2028, 2, 10, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2028, 3, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2028, 3, 1, 0, 0, 0, TimeSpan.Zero), Assert.Single(months).WindowEnd);

        static (DateTimeOffset?, DateTimeOffset?) Pair(CounterValue value) => (value.WindowStart, value.WindowEnd);
    }

    [Fact]
    public async Task Adds_and_reads()
    {
        var key = new CounterKey("images", "tenant/1", CounterWindow.Day);
        Assert.Equal(0, await Counters.GetAsync(key));
        env.Faults.Reset();
        Assert.Equal(5, await Counters.AddAsync(key, 5));
        Assert.Equal(["Get", "Execute"], env.Faults.Calls.Select(c => c.Method));
        Assert.Equal(2, await Counters.AddAsync(key, -3));
        Assert.Equal(0, await Counters.AddAsync(key, -10));
        Assert.Equal(4, await Counters.AddAsync(key, 4));
        env.Faults.Reset();
        Assert.Equal(4, await Counters.AddAsync(key, 0));
        Assert.Equal(4, await Counters.GetAsync(key));
        Assert.Equal(["Get", "Get"], env.Faults.Calls.Select(c => c.Method));
        Assert.Equal(0, await Counters.GetAsync(key with { Window = CounterWindow.Hour }));
        Assert.Equal(0, await Counters.GetAsync(key with { Scope = "Tenant/1" }));
        Assert.Equal(0, await Counters.GetAsync(key, Now.AddDays(1)));
        Assert.Equal(7, await Counters.AddAsync(key, 7, Now.AddDays(-1)));
        Assert.Equal(4, await Counters.GetAsync(key));
        env.Time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await Counters.GetAsync(key));
        Assert.Equal(0, await Counters.AddAsync(new CounterKey("never", "s"), -1));
        Assert.Equal(1, await Counters.AddAsync(new CounterKey("n", "a/b#?\u0001\ud800")));
        Assert.All(Rows, r => Assert.True(r.PartitionKey.Length <= 512 && r.RowKey.Length <= 512));
    }

    [Fact]
    public async Task Limits()
    {
        var key = new CounterKey("calls", "u", CounterWindow.Hour);
        var end = new DateTimeOffset(2026, 12, 17, 13, 0, 0, TimeSpan.Zero);
        Assert.Equal(new LimitResult(true, 3, 5, end), await Counters.TryAddAsync(key, 3, 5));
        env.Faults.Reset();
        Assert.Equal(new LimitResult(false, 3, 5, end), await Counters.TryAddAsync(key, 3, 5));
        Assert.DoesNotContain(env.Faults.Calls, c => c.Method == "Execute");
        Assert.Equal(new LimitResult(true, 5, 5, end), await Counters.TryAddAsync(key, 2, 5));
        Assert.Equal(new LimitResult(false, 5, 0, end), await Counters.TryAddAsync(key, 1, 0));
        Assert.Equal(new LimitResult(false, 0, 0, null), await Counters.TryAddAsync(new CounterKey("calls", "u"), 1, 0));
        Assert.Equal(new LimitResult(false, 0, 5, null), await Counters.TryAddAsync(new CounterKey("calls", "u"), long.MaxValue, 5));
        env.Time.Advance(TimeSpan.FromHours(1));
        Assert.True((await Counters.TryAddAsync(key, 5, 5)).Accepted);
    }

    [Fact]
    public async Task Operation_ids()
    {
        var key = new CounterKey("orders", "t", CounterWindow.Day);
        Assert.Equal(2, await Counters.AddAsync(key, 2, null, "op1"));
        Assert.Equal(5, await Counters.AddAsync(key, 3));
        Assert.Equal(5, await Counters.AddAsync(key, 2, null, "op1"));
        Assert.Equal(2, await Counters.AddAsync(key, 2, Now.AddDays(1), "op1"));
        Assert.Equal(5, await Counters.GetAsync(key));

        Assert.Equal(new LimitResult(true, 8, 10, Now.AddHours(12)), await Counters.TryAddAsync(key, 3, 10, "op2"));
        Assert.True((await Counters.TryAddAsync(key, 3, 10, "op2")).Accepted);
        Assert.Equal(8, await Counters.GetAsync(key));
        Assert.False((await Counters.TryAddAsync(key, 5, 10, "op3")).Accepted);
        await Counters.AddAsync(key, -5);
        Assert.Equal(new LimitResult(true, 8, 10, new DateTimeOffset(Now.Date.AddDays(1), TimeSpan.Zero)), await Counters.TryAddAsync(key, 5, 10, "op3"));

        // The op rows are recorded in the batch of the change.
        env.Faults.Reset();
        await Counters.AddAsync(key, 1, null, "op4");
        var batch = env.Faults.Calls.Single(c => c.Method == "Execute").Operations!;
        Assert.Equal(2, batch.Count);
    }

    [Fact]
    public async Task All_limits_or_none()
    {
        var user = new CounterKey("img", "t/u", CounterWindow.Hour);
        var tenant = new CounterKey("img", "t", CounterWindow.Day);
        CounterLimit[] limits = [new(user, 3), new(tenant, 5)];
        Assert.True((await Counters.TryAddAllAsync(limits, 2)).Accepted);
        await Counters.AddAsync(tenant, 3);
        var refused = await Counters.TryAddAllAsync(limits, 1);
        Assert.False(refused.Accepted);
        Assert.Equal([true, false], refused.Results.Select(r => r.Accepted));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero), refused.RetryAt);
        Assert.Equal(2, await Counters.GetAsync(user));
        Assert.Equal(5, await Counters.GetAsync(tenant));

        // With an id: repeating an accepted call accepts again without adding; a refused one is a new try.
        await Counters.AddAsync(tenant, -4);
        Assert.True((await Counters.TryAddAllAsync(limits, 1, "x")).Accepted);
        Assert.True((await Counters.TryAddAllAsync(limits, 1, "x")).Accepted);
        Assert.Equal((3L, 2L), (await Counters.GetAsync(user), await Counters.GetAsync(tenant)));
        Assert.False((await Counters.TryAddAllAsync([new(tenant, 10), new(user, 3)], 1, "y")).Accepted);
        Assert.Equal(2, await Counters.GetAsync(tenant));
        Assert.DoesNotContain(Rows, r => r.RowKey.StartsWith("o,") && r.RowKey.EndsWith(",y"));
        await Counters.AddAsync(user, -3);
        Assert.True((await Counters.TryAddAllAsync([new(tenant, 10), new(user, 3)], 1, "y")).Accepted);
        Assert.Equal((1L, 3L), (await Counters.GetAsync(user), await Counters.GetAsync(tenant)));

        // An exception gives back as well and passes through.
        env.Faults.Reset();
        env.Faults.Before = call => call.Number == 5 ? throw new IOException("down") : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => Counters.TryAddAllAsync([new(tenant, 10), new(user, 10)], 4, "z"));
        env.Faults.Before = null;
        Assert.Equal((1L, 3L), (await Counters.GetAsync(user), await Counters.GetAsync(tenant)));
        Assert.DoesNotContain(Rows, r => r.RowKey.StartsWith("o,") && r.RowKey.EndsWith(",z"));
    }

    [Fact]
    public async Task Concurrent_adds_lose_nothing_and_keep_limits()
    {
        var key = new CounterKey("c", "s", CounterWindow.Minute);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Counters.AddAsync(key, 2)));
        Assert.Equal(40, await Counters.GetAsync(key));
        Assert.Equal(20, results.Distinct().Count());

        var limited = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Counters.TryAddAsync(key with { Scope = "l" }, 1, 7)));
        Assert.Equal(7, limited.Count(r => r.Accepted));
        Assert.Equal(7, await Counters.GetAsync(key with { Scope = "l" }));

        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Counters.TryAddAllAsync(
            [new CounterLimit(key with { Scope = "a" }, 9), new CounterLimit(key with { Scope = "b" }, 5)], 1)));
        Assert.Equal(5, all.Count(r => r.Accepted));
        Assert.Equal((5L, 5L), (await Counters.GetAsync(key with { Scope = "a" }), await Counters.GetAsync(key with { Scope = "b" })));
    }

    [Fact]
    public async Task Gives_up_after_twenty_conflicts()
    {
        var key = new CounterKey("busy", "s");
        await Counters.AddAsync(key, 1);
        var interferences = 0;
        var limit = 20;
        var inside = false;
        env.Faults.Before = async call =>
        {
            if (!inside && call.Method == "Execute" && call.Operations![0].Columns?.ContainsKey("Value") == true && interferences < limit)
            {
                interferences++;
                inside = true;
                var row = env.Tables.Rows("sentinelcounters").Single(r => r.RowKey == "c,s");
                await env.Tables.ExecuteAsync("sentinelcounters", [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey, new Dictionary<string, object> { ["Value"] = 100L }, ETag.All)]);
                inside = false;
            }
        };
        Assert.Equal(101, await Counters.AddAsync(key, 1));
        Assert.Equal(20, interferences);

        interferences = 0;
        limit = 21;
        Assert.Equal(key, (await Assert.ThrowsAsync<CounterBusyException>(() => Counters.AddAsync(key, 1))).Key);
        env.Faults.Before = null;
        Assert.Equal(100, await Counters.GetAsync(key));
    }

    [Fact]
    public async Task History()
    {
        var key = new CounterKey("h", "s", CounterWindow.Hour);
        await Counters.AddAsync(key, 1, Now.AddHours(-2));
        await Counters.AddAsync(key, 3, Now);
        await Counters.AddAsync(key with { Scope = "other" }, 7, Now);
        env.Faults.Reset();
        var history = await Counters.GetHistoryAsync(key, Now.AddHours(-3).AddMinutes(30), Now.AddMinutes(1));
        Assert.Equal([0L, 1, 0, 3], history.Select(h => h.Value));
        Assert.Equal(Now.AddHours(-3), history[0].WindowStart);
        Assert.All(env.Faults.Calls, c => Assert.True(c.Method == "Get" || c.Detail.Contains("PartitionKey ge") && c.Detail.Contains("PartitionKey le")));
        Assert.Equal([new CounterValue(null, null, 0)], await Counters.GetHistoryAsync(key with { Window = CounterWindow.Total }, Now, Now.AddDays(5000)));
    }

    [Fact]
    public async Task Purge()
    {
        foreach (var window in Enum.GetValues<CounterWindow>())
        {
            foreach (var scope in new[] { "a", "b" })
            {
                await Counters.AddAsync(new CounterKey("p", scope, window), 1, Now.AddYears(-2), "id");
                await Counters.AddAsync(new CounterKey("p", scope, window), 1, Now);
                await Counters.AddAsync(new CounterKey("p2", scope, window), 1, Now.AddYears(-2));
                await Counters.AddAsync(new CounterKey("p", scope, window), 1, Now.AddYears(2));
            }
        }

        env.Faults.Reset();
        env.Faults.RowsReturned = 0;
        var removed = await Counters.PurgeAsync("p", Now.AddMinutes(1));
        // Minute to year: 2 old windows each and 2 of now where the window ended (minute only).
        Assert.Equal(6 * 2 + 2, removed);
        Assert.All(env.Faults.Calls.Where(c => c.Method == "Query"), c => Assert.Contains("PartitionKey ge 'p,", c.Detail));
        Assert.Equal(6 * 4 + 2, env.Faults.RowsReturned); // only rows of p: counters and their ids
        Assert.Equal(3, await Counters.GetAsync(new CounterKey("p", "a"), Now));
        Assert.Equal(0, await Counters.GetAsync(new CounterKey("p", "a", CounterWindow.Year), Now.AddYears(-2)));
        Assert.Equal(1, await Counters.GetAsync(new CounterKey("p", "a", CounterWindow.Year), Now));
        Assert.Equal(1, await Counters.GetAsync(new CounterKey("p2", "a", CounterWindow.Year), Now.AddYears(-2)));
        Assert.Equal(0, await Counters.PurgeAsync("p", Now.AddMinutes(1)));
        Assert.Equal(1, await Counters.AddAsync(new CounterKey("p", "a", CounterWindow.Day), 1, Now.AddYears(-2), "id"));
        Assert.Equal(1, await Counters.PurgeAsync("p", Now));
    }

    public static TheoryData<string, int> FaultCases() => new() { { "add", 0 }, { "add", 1 }, { "limit", 0 }, { "limit", 1 }, { "all", 0 }, { "all", 1 } };

    /// <summary>A failure or a lost answer at any call: with an id, repeating the call adds exactly once.</summary>
    [Theory]
    [MemberData(nameof(FaultCases))]
    public async Task Fault_at_every_call_then_repeat_with_the_id(string scenario, int loseAnswer)
    {
        for (var number = 0; ; number++)
        {
            var env = new Env(_ => { });
            var key = new CounterKey("f", "s", CounterWindow.Day);
            var other = new CounterKey("f", "t", CounterWindow.Day);
            await env.Counters.AddAsync(key, 1);
            env.Faults.Reset();
            var hit = false;
            env.Faults.Before = call => call.Number == number && loseAnswer == 0 && (hit = true) ? throw new IOException("before") : Task.CompletedTask;
            env.Faults.After = call => call.Number == number && loseAnswer == 1 && (hit = true) ? throw new IOException("after") : Task.CompletedTask;
            Task Run(ICounters counters) => scenario switch
            {
                "add" => counters.AddAsync(key, 2, null, "op"),
                "limit" => counters.TryAddAsync(key, 2, 10, "op"),
                _ => counters.TryAddAllAsync([new CounterLimit(key, 10), new CounterLimit(other, 10)], 2, "op"),
            };

            var exception = await Record.ExceptionAsync(() => Run(env.Counters));
            env.Faults.Reset();
            if (!hit)
            {
                Assert.Null(exception);
                return;
            }

            if (exception is not null)
                Assert.IsType<IOException>(exception);
            await Run(env.Another().Counters);
            await Run(env.Another().Counters);
            Assert.Equal(3, await env.Counters.GetAsync(key));
            if (scenario == "all")
                Assert.Equal(2, await env.Counters.GetAsync(other));
        }
    }
}
