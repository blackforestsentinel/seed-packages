namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC C: counters and limits, across instances.</summary>
[Trait("Area", "Counters")]
public abstract class CounterTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected DateTimeOffset Now => Time.GetUtcNow();

    protected TestHost Instance() => Host(_ => { });

    protected ICounters Counters() => Instance().Counters;

    /// <summary>The window of a time as SPEC C-2 defines it, computed independently of the library.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) WindowOf(CounterWindow window, DateTimeOffset at)
    {
        var u = at.UtcDateTime;
        var start = window switch
        {
            CounterWindow.Minute => new DateTime(u.Year, u.Month, u.Day, u.Hour, u.Minute, 0, DateTimeKind.Utc),
            CounterWindow.Hour => new DateTime(u.Year, u.Month, u.Day, u.Hour, 0, 0, DateTimeKind.Utc),
            CounterWindow.Day => u.Date,
            CounterWindow.Week => u.Date.AddDays(-(((int)u.DayOfWeek + 6) % 7)),
            CounterWindow.Month => new DateTime(u.Year, u.Month, 1, 0, 0, 0, DateTimeKind.Utc),
            CounterWindow.Year => new DateTime(u.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => throw new ArgumentOutOfRangeException(nameof(window)),
        };
        var end = window switch
        {
            CounterWindow.Minute => start.AddMinutes(1),
            CounterWindow.Hour => start.AddHours(1),
            CounterWindow.Day => start.AddDays(1),
            CounterWindow.Week => start.AddDays(7),
            CounterWindow.Month => start.AddMonths(1),
            _ => start.AddYears(1),
        };
        return (new DateTimeOffset(start), new DateTimeOffset(end));
    }

    // C-1

    [StorageFact]
    [Trait("Rule", "C-1")]
    public async Task Name_scope_and_window_kind_identify_a_counter()
    {
        var counters = Counters();
        var day = new CounterKey("images", "tenant-1", CounterWindow.Day);

        Check.Equal(3L, await counters.AddAsync(day, 3), "AddAsync returns the new value.");
        Check.Equal(4L, await counters.AddAsync(day), "The default amount is 1.");

        Check.Equal(4L, await Counters().GetAsync(day), "Another instance reads the value.");
        Check.Equal(0L, await counters.GetAsync(day with { Window = CounterWindow.Hour }), "Same name and scope, another window kind: another counter.");
        Check.Equal(0L, await counters.GetAsync(day with { Window = CounterWindow.Total }), "The Total counter is another counter too.");
        Check.Equal(0L, await counters.GetAsync(day with { Scope = "tenant-2" }), "Another scope.");
        Check.Equal(0L, await counters.GetAsync(day with { Scope = "Tenant-1" }), "Scopes are case-sensitive.");
        Check.Equal(0L, await counters.GetAsync(day with { Name = "Images" }), "Names are case-sensitive.");
        Check.Equal(0L, await counters.GetAsync(new CounterKey("images", "", CounterWindow.Day)), "An empty scope is a scope of its own.");
        Check.Equal(0L, await counters.GetAsync(new CounterKey("never", "written")), "A counter never written has value 0 (C-4).");
    }

    public static TheoryData<string, string> Characters => new()
    {
        { "a/b\\c#d?e", "t/u\\v#w?x" },
        { "line\nbreak\u0001", "tab\t\u007f" },
        { "Größe 😀", "Ümlaut 😀" },
        { "it's \"q\" | ~ %2F", "~" },
        { " ", " " },
    };

    [StorageTheory, MemberData(nameof(Characters))]
    [Trait("Rule", "C-1")]
    public async Task Names_and_scopes_may_contain_any_characters(string name, string scope)
    {
        var counters = Counters();
        var key = new CounterKey(name, scope, CounterWindow.Day);

        await counters.AddAsync(key, 2);
        await counters.AddAsync(key with { Window = CounterWindow.Total }, 5);

        Check.Equal(2L, await Counters().GetAsync(key), "Value of the day counter.");
        Check.Equal(5L, await Counters().GetAsync(key with { Window = CounterWindow.Total }), "Value of the total counter.");
        Check.Equal(0L, await counters.GetAsync(new CounterKey(name + "|" + scope, "", CounterWindow.Day)), "Name and scope must not run into each other.");
        Check.Equal(0L, await counters.GetAsync(new CounterKey(name, scope + "x", CounterWindow.Day)), "A longer scope is another counter.");
    }

    [StorageFact]
    [Trait("Rule", "C-1")]
    public async Task Different_counters_never_collide()
    {
        var counters = Counters();
        (CounterKey Written, CounterKey Other)[] pairs =
        [
            (new("a|b", "c"), new("a", "b|c")),
            (new("a/b", "c"), new("a", "b/c")),
            (new("x", "y/z"), new("x", "y%2Fz")),
            (new("a b", "c"), new("a", "b c")),
            (new("p", "q"), new("p", "q ")),
            (new("mn", ""), new("m", "n")),
        ];

        for (var i = 0; i < pairs.Length; i++)
        {
            await counters.AddAsync(pairs[i].Written with { Window = CounterWindow.Day }, i + 1);
        }

        for (var i = 0; i < pairs.Length; i++)
        {
            var (written, other) = (pairs[i].Written with { Window = CounterWindow.Day }, pairs[i].Other with { Window = CounterWindow.Day });
            Check.Equal(i + 1L, await counters.GetAsync(written), $"Counter ('{written.Name}', '{written.Scope}').");
            Check.Equal(0L, await counters.GetAsync(other), $"Counter ('{other.Name}', '{other.Scope}') is another one than ('{written.Name}', '{written.Scope}').");
        }
    }

    [StorageFact]
    [Trait("Rule", "C-1")]
    [Trait("Rule", "L-1")]
    public async Task Names_of_100_and_scopes_of_400_characters_work_with_keys_of_at_most_512_characters()
    {
        string[] fillers = ["x", "/", "😀", "#?", "\u0001ä", "%~|'"];
        var counters = Counters();
        foreach (var filler in fillers)
        {
            var name = string.Concat(Enumerable.Repeat(filler, 100 / filler.Length));
            var scope = string.Concat(Enumerable.Repeat(filler, 400 / filler.Length));
            foreach (var window in new[] { CounterWindow.Day, CounterWindow.Total })
            {
                var key = new CounterKey(name, scope, window);

                Check.Equal(1L, await counters.AddAsync(key, 1, operationId: new string('o', 100)), $"Name of 100 and scope of 400 characters of '{filler}', {window}, operation id of 100.");
                Check.Equal(1L, await counters.AddAsync(key, 1, operationId: new string('o', 100)), "Repeated with its operation id of 100 characters.");
                Check.Equal(new LimitResult(true, 3, 3, window == CounterWindow.Total ? null : WindowOf(window, Now).End), await counters.TryAddAsync(key, 2, 3, new string('p', 100)), "A limited add with another operation id of 100 characters.");
                Check.Equal(3L, await Counters().GetAsync(key), "Read again.");
            }

            var rows = await RawRowsAsync(Env.CountersTable);
            Assert.True(rows.Count > 0, "Counters are rows in CountersTable.");
            foreach (var row in rows)
            {
                Assert.True(row.PartitionKey.Length <= 512 && row.RowKey.Length <= 512, $"Every key the library writes for counters has at most 512 characters (L-1), also for the longest names, scopes and operation ids; this row has a PartitionKey of {row.PartitionKey.Length} and a RowKey of {row.RowKey.Length} characters.");
            }

            Check.Equal(1, await counters.PurgeAsync(name, Now.AddDays(2)), $"PurgeAsync of the name of 100 characters of '{filler}' removes its Day window.");
            Check.Equal(0L, await counters.GetAsync(new CounterKey(name, scope, CounterWindow.Day)), "The Day counter after the purge.");
            Check.Equal(3L, await counters.GetAsync(new CounterKey(name, scope)), "The Total counter stays.");
        }
    }

    [StorageFact]
    [Trait("Rule", "C-1")]
    [Trait("Rule", "L-1")]
    public async Task Long_names_and_scopes_that_differ_in_one_character_are_different_counters()
    {
        var counters = Counters();
        var (name, scope) = (string.Concat(Enumerable.Repeat("#/", 49)), string.Concat(Enumerable.Repeat("/#", 199)));
        CounterKey[] keys =
        [
            new(name + "ab", scope + "ab", CounterWindow.Day),
            new(name + "ac", scope + "ab", CounterWindow.Day),
            new(name + "ab", scope + "ac", CounterWindow.Day),
            new(name + "ab", scope + "aB", CounterWindow.Day),
            new(name + "ab", "b" + scope + "a", CounterWindow.Day),
            new(name + "ab", scope + "a", CounterWindow.Day),
            new(name + "a", scope + "ab", CounterWindow.Day),
            new("b" + name + "a", scope + "ab", CounterWindow.Day),
        ];

        for (var i = 0; i < keys.Length; i++)
        {
            Check.Equal(i + 1L, await counters.AddAsync(keys[i], i + 1, operationId: "op"), $"Counter {i + 1} of {keys.Length}, whose name or scope differs from the others in one character at the start or the end: shortening must keep them apart (L-1), each counts its own adds and operation ids.");
        }

        for (var i = 0; i < keys.Length; i++)
        {
            Check.Equal(i + 1L, await Counters().GetAsync(keys[i]), $"Value of counter {i + 1}.");
        }

        Check.Equal(5, await counters.PurgeAsync(name + "ab", Now.AddDays(2)), "Five of the counters have the name that ends in ab; a purge of that name removes them and no others.");
        Check.Equal(0L, await counters.GetAsync(keys[0]), "A purged counter.");
        Check.Equal(2L, await counters.GetAsync(keys[1]), "The counter of the name that ends in ac stays.");
        Check.Equal(7L, await counters.GetAsync(keys[6]), "The counter of the shorter name stays.");
        Check.Equal(8L, await counters.GetAsync(keys[7]), "The counter of the name with another start stays.");
    }

    [StorageFact]
    [Trait("Rule", "C-1")]
    [Trait("Rule", "C-7")]
    [Trait("Rule", "C-8")]
    public async Task Invalid_arguments_are_an_ArgumentException()
    {
        var counters = Counters();
        var valid = new CounterKey("n", "s", CounterWindow.Day);
        CounterKey[] keys =
        [
            new(null!, "s"), new("n", null!), new("", "s"), new(new string('n', 101), "s"), new("n", new string('s', 401)), new("n", "s", (CounterWindow)99),
        ];

        foreach (var key in keys)
        {
            var what = $"Key ({(key.Name is null ? "null" : key.Name.Length.ToString())} characters of name, {(key.Scope is null ? "null" : key.Scope.Length.ToString())} of scope, window {key.Window})";
            await Check.ThrowsAsync<ArgumentException>(() => counters.AddAsync(key), $"AddAsync: {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.GetAsync(key), $"GetAsync: {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAsync(key, 1, 10), $"TryAddAsync: {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAllAsync([new(key, 10)], 1), $"TryAddAllAsync: {what}.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.GetHistoryAsync(key, Now, Now.AddDays(1)), $"GetHistoryAsync: {what}.");
        }

        foreach (var id in new[] { "", new string('o', 101) })
        {
            await Check.ThrowsAsync<ArgumentException>(() => counters.AddAsync(valid, 1, operationId: id), $"AddAsync with an operation id of {id.Length} characters.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAsync(valid, 1, 10, id), $"TryAddAsync with an operation id of {id.Length} characters.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAllAsync([new(valid, 10)], 1, id), $"TryAddAllAsync with an operation id of {id.Length} characters.");
        }

        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAsync(valid, 0, 10), "TryAddAsync with an amount of 0.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAsync(valid, -1, 10), "TryAddAsync with a negative amount.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAsync(valid, 1, -1), "TryAddAsync with a negative limit.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAllAsync([new(valid, 10)], 0), "TryAddAllAsync with an amount of 0.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAllAsync([new(valid, 10), new(valid with { Scope = "t" }, -1)], 1), "TryAddAllAsync with a negative limit.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAllAsync([], 1), "TryAddAllAsync with an empty list of limits.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.TryAddAllAsync([new(valid, 10), new(valid, 20)], 1), "TryAddAllAsync with the same counter twice (C-7).");
        foreach (var name in new[] { null!, "", new string('n', 101) })
        {
            await Check.ThrowsAsync<ArgumentException>(() => counters.PurgeAsync(name, Now), $"PurgeAsync with a name of {name?.Length.ToString() ?? "null"} characters.");
        }

        Check.Equal(0L, await counters.GetAsync(valid), "Nothing was added by the rejected calls.");
        Check.Equal(0L, await counters.GetAsync(valid with { Scope = "t" }), "Nothing was added by the rejected calls.");
    }

    // C-2

    public static TheoryData<CounterWindow, string> Instants
    {
        get
        {
            var data = new TheoryData<CounterWindow, string>();
            foreach (var window in new[] { CounterWindow.Minute, CounterWindow.Hour, CounterWindow.Day, CounterWindow.Week, CounterWindow.Month, CounterWindow.Year })
            {
                foreach (var at in new[] { "2026-03-01T10:15:30.5Z", "2026-03-01T23:59:59.9999999Z", "2026-03-02T01:30:00+05:00", "2026-03-02T00:00:00Z", "2028-02-29T12:00:00-11:00", "2026-12-31T23:59:59.9999999Z", "2027-01-01T00:00:00+14:00" })
                {
                    data.Add(window, at);
                }
            }

            return data;
        }
    }

    [StorageTheory, MemberData(nameof(Instants))]
    [Trait("Rule", "C-2")]
    [Trait("Rule", "C-8")]
    public async Task Windows_are_aligned_in_UTC_and_their_end_is_exclusive(CounterWindow window, string instant)
    {
        var at = DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture);
        var (start, end) = WindowOf(window, at);
        var counters = Counters();
        var key = new CounterKey("boundaries", "s", window);
        var what = $"{window} window of {instant}, which is [{start:O}, {end:O}) in UTC";

        await counters.AddAsync(key, 1, start.ToOffset(TimeSpan.FromHours(5.5)));
        await counters.AddAsync(key, 10, end.AddTicks(-1).ToOffset(TimeSpan.FromHours(-11)));
        await counters.AddAsync(key, 100, end.ToOffset(TimeSpan.FromHours(14)));
        await counters.AddAsync(key, 1000, start.AddTicks(-1).ToOffset(TimeSpan.FromHours(-3)));

        Check.Equal(11L, await counters.GetAsync(key, at), $"{what}: adds at its start and a tick before its end, given in other offsets.");
        Check.Equal(11L, await counters.GetAsync(key, start), $"{what}: read at its start.");
        Check.Equal(100L, await counters.GetAsync(key, end), $"{what}: the end belongs to the next window.");
        Check.Equal(1000L, await counters.GetAsync(key, start.AddTicks(-1)), $"{what}: a tick before the start belongs to the window before.");
        var history = await counters.GetHistoryAsync(key, at, at.AddTicks(1));
        Check.Equal(1, history.Count, $"{what}: GetHistoryAsync of a tick returns its window.");
        Check.Equal(start, history[0].WindowStart, $"{what}: WindowStart.");
        Check.Equal(end, history[0].WindowEnd, $"{what}: WindowEnd.");
        Check.Equal(11L, history[0].Value, $"{what}: Value.");
    }

    [StorageFact]
    [Trait("Rule", "C-2")]
    [Trait("Rule", "C-5")]
    public async Task TryAdd_uses_the_window_of_the_time_of_the_call()
    {
        var counters = Counters();
        foreach (var window in Enum.GetValues<CounterWindow>())
        {
            var key = new CounterKey("calls", "s", window);
            var result = await counters.TryAddAsync(key, 1, 10);

            Check.Equal(window == CounterWindow.Total ? null : (DateTimeOffset?)WindowOf(window, Now).End, result.WindowEnd, $"WindowEnd of a {window} counter at {Now:O}.");
            Check.Equal(1L, await counters.GetAsync(key, Now), $"The {window} counter of now has the add.");
        }
    }

    [StorageTheory]
    [InlineData(CounterWindow.Minute)]
    [InlineData(CounterWindow.Hour)]
    [InlineData(CounterWindow.Day)]
    [InlineData(CounterWindow.Week)]
    [InlineData(CounterWindow.Month)]
    [InlineData(CounterWindow.Year)]
    [Trait("Rule", "C-2")]
    [Trait("Rule", "C-5")]
    public async Task Calls_without_a_time_count_in_the_window_of_now_up_to_its_last_tick(CounterWindow window)
    {
        var counters = Counters();
        var key = new CounterKey("edges", "s", window);
        var end = WindowOf(window, Now).End;
        Time.Advance(end - Now - TimeSpan.FromTicks(1));
        var what = $"{window} window that ends at {end:O}";

        Check.Equal(new LimitResult(true, 3, 3, end), await counters.TryAddAsync(key, 3, 3), $"{what}: a limited add in its last tick.");
        Check.Equal(4L, await counters.AddAsync(key), $"{what}: an add without a time in its last tick.");
        Check.Equal(new LimitResult(false, 4, 4, end), await counters.TryAddAsync(key, 1, 4), $"{what}: the limit is reached; WindowEnd says when the next window starts.");
        Time.Advance(TimeSpan.FromTicks(1));
        var next = WindowOf(window, end).End;
        Check.Equal(0L, await counters.GetAsync(key), $"{what}: a tick later the next window has begun, at zero.");
        Check.Equal(new LimitResult(true, 1, 4, next), await counters.TryAddAsync(key, 1, 4), $"{what}: a tick later the same limited add is accepted, in the next window.");
        Check.Equal(2L, await counters.AddAsync(key), $"{what}: an add without a time in the first tick of the next window.");
        var all = await counters.TryAddAllAsync([new(key, 3), new(key with { Scope = "other" }, 3)], 1);
        Check.Equal(new LimitResult(true, 3, 3, next), all.Results[0], $"{what}: TryAddAllAsync counts in the window of now too.");
        Check.Equal(4L, await counters.GetAsync(key, end.AddTicks(-1)), $"{what}: the window before keeps its value.");
        Check.Sequence([new CounterValue(WindowOf(window, end.AddTicks(-1)).Start, end, 4), new CounterValue(end, next, 3)], await counters.GetHistoryAsync(key, end.AddTicks(-1), end.AddTicks(1)), $"{what}: the two ticks around its end are two windows.");
    }

    [StorageFact]
    [Trait("Rule", "C-2")]
    public async Task A_Total_counter_ignores_the_time()
    {
        var counters = Counters();
        var key = new CounterKey("all", "s");

        await counters.AddAsync(key, 1, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await counters.AddAsync(key, 2);

        Check.Equal(3L, await counters.GetAsync(key, new DateTimeOffset(2030, 6, 1, 0, 0, 0, TimeSpan.Zero)), "One counter for all time.");
        var history = await counters.GetHistoryAsync(key, Now.AddYears(-1), Now);
        Check.Equal(1, history.Count, "GetHistoryAsync of a Total counter returns one value.");
        Check.Equal(new CounterValue(null, null, 3), history[0], "The value of a Total counter has no window.");
    }

    // C-3

    [StorageFact]
    [Trait("Rule", "C-3")]
    public async Task Concurrent_adds_of_twenty_instances_lose_nothing()
    {
        var key = new CounterKey("uploads", "tenant", CounterWindow.Day);
        var instances = Enumerable.Range(0, 20).Select(_ => Counters()).ToArray();

        for (var round = 0; round < 4; round++)
        {
            await Task.WhenAll(instances.Select(counters => counters.AddAsync(key)));
        }

        Check.Equal(80L, await Counters().GetAsync(key), "In four rounds twenty instances added 1 at once; no add may be lost, and 20 concurrent callers never see CounterBusyException.");
    }

    [StorageFact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-5")]
    public async Task Concurrent_limited_adds_never_exceed_the_limit()
    {
        var key = new CounterKey("exports", "tenant", CounterWindow.Hour);
        var instances = Enumerable.Range(0, 20).Select(_ => Counters()).ToArray();

        var results = await Task.WhenAll(instances.Select(c => c.TryAddAsync(key, 1, 7)));

        Check.Equal(7, results.Count(r => r.Accepted), "Twenty instances try to add 1 at once with a limit of 7.");
        Check.Equal(7L, await Counters().GetAsync(key), "The value is the limit.");
        Assert.True(results.Where(r => !r.Accepted).All(r => r.Value == 7 && r.Limit == 7), $"A refusal reports the current value and the limit: {string.Join(", ", results.Select(r => $"{r.Accepted}/{r.Value}/{r.Limit}"))}");
        Assert.True(results.All(r => r.Value <= 7), "No result may show a value above the limit.");
    }

    [StorageFact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-5")]
    public async Task Concurrent_limited_adds_of_different_amounts_never_exceed_the_limit()
    {
        var key = new CounterKey("storage", "tenant", CounterWindow.Day);
        var instances = Enumerable.Range(0, 20).Select(_ => Counters()).ToArray();

        var results = await Task.WhenAll(instances.Select((c, i) => c.TryAddAsync(key, 1 + (i % 3), 15)));

        var accepted = results.Select((r, i) => r.Accepted ? 1 + (i % 3) : 0).Sum();
        Assert.True(accepted <= 15, $"Accepted amounts add up to {accepted}, the limit is 15.");
        Check.Equal((long)accepted, await Counters().GetAsync(key), "The value is the sum of the accepted amounts.");
        Assert.True(accepted >= 13, $"A refusal means the amount did not fit any more; with amounts of 1 to 3 the value must be at least 13, but is {accepted}.");
    }

    [StorageFact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-6")]
    public async Task Concurrent_adds_with_one_operation_id_count_once()
    {
        var key = new CounterKey("orders", "tenant", CounterWindow.Day);
        var instances = Enumerable.Range(0, 20).Select(_ => Counters()).ToArray();
        await instances[0].AddAsync(key, 2);

        var same = await Task.WhenAll(instances.Select(c => c.AddAsync(key, 5, operationId: "order-1")));

        Check.Equal(7L, await Counters().GetAsync(key), "Twenty instances made the same add of 5 with one operation id at once, on a counter at 2: it counts once.");
        Assert.True(same.All(v => v == 7), $"Each call returns the value after the add, or the current value when it was a repetition: 7. Returned: {string.Join(", ", same)}");

        // Ten operations, each sent twice at once.
        var pairs = await Task.WhenAll(instances.Select((c, i) => c.AddAsync(key, 1, operationId: $"line-{i / 2}")));
        Check.Equal(17L, await Counters().GetAsync(key), "Ten operations of 1, each sent twice at once, count ten.");
        Assert.True(pairs.All(v => v is > 7 and <= 17), $"Values returned: {string.Join(", ", pairs)}");
    }

    [StorageFact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-5")]
    [Trait("Rule", "C-6")]
    public async Task Concurrent_limited_adds_with_operation_ids_count_each_operation_once_within_the_limit()
    {
        var key = new CounterKey("seats", "event", CounterWindow.Total);
        var instances = Enumerable.Range(0, 20).Select(_ => Counters()).ToArray();

        // Ten bookings of one seat, each sent twice at once, for seven seats.
        var results = await Task.WhenAll(instances.Select((c, i) => c.TryAddAsync(key, 1, 7, $"booking-{i / 2}")));

        var accepted = results.Select((r, i) => (r.Accepted, Booking: i / 2)).Where(r => r.Accepted).Select(r => r.Booking).Distinct().Count();
        Check.Equal(7, accepted, "Ten bookings compete for seven seats; a booking is refused only when the seats are gone, so seven get one.");
        Check.Equal(7L, await Counters().GetAsync(key), "Each accepted booking counts once, although it was sent twice.");
        Assert.True(results.All(r => r.Value <= 7 && r.Limit == 7), "No result may show a value above the limit.");
        var again = await Task.WhenAll(instances.Select((c, i) => c.TryAddAsync(key, 1, 7, $"booking-{i / 2}")));
        Check.Sequence(results.Select((r, i) => (i / 2, r.Accepted)).Where(r => r.Accepted).Select(r => r.Item1).Distinct().Order(), again.Select((r, i) => (i / 2, r.Accepted)).Where(r => r.Accepted).Select(r => r.Item1).Distinct().Order(), "Sent again, the accepted bookings are accepted again and the others refused again.");
        Check.Equal(7L, await Counters().GetAsync(key), "Nothing is added by the repetitions.");
    }

    [StorageFact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-7")]
    public async Task Concurrent_TryAddAll_never_exceeds_any_limit_and_gives_back_what_it_does_not_keep()
    {
        var tenant = new CounterKey("jobs", "tenant", CounterWindow.Day);
        var instances = Enumerable.Range(0, 20).Select(_ => Counters()).ToArray();

        var results = await Task.WhenAll(instances.Select((c, i) => c.TryAddAllAsync([new(new CounterKey("jobs", $"user{i % 4}", CounterWindow.Hour), 3), new(tenant, 8)], 1)));

        for (var user = 0; user < 4; user++)
        {
            var accepted = results.Where((r, i) => i % 4 == user && r.Accepted).Count();
            Assert.True(accepted <= 3, $"User {user}: {accepted} accepted, the limit is 3.");
            Check.Equal((long)accepted, await Counters().GetAsync(new CounterKey("jobs", $"user{user}", CounterWindow.Hour)), $"User {user}: refused calls gave the amount back, so the value is the number of accepted calls.");
        }

        Assert.True(results.Count(r => r.Accepted) <= 8, "The tenant limit is 8.");
        Check.Equal((long)results.Count(r => r.Accepted), await Counters().GetAsync(tenant), "Value of the tenant counter: one per accepted call.");
    }

    // C-4

    [StorageFact]
    [Trait("Rule", "C-4")]
    public async Task A_negative_amount_stops_at_zero()
    {
        var counters = Counters();
        var key = new CounterKey("reserved", "s", CounterWindow.Day);

        Check.Equal(5L, await counters.AddAsync(key, 5), "Add 5.");
        Check.Equal(2L, await counters.AddAsync(key, -3), "Take 3 away.");
        Check.Equal(0L, await counters.AddAsync(key, -10), "Taking more away than there is stops at zero.");
        Check.Equal(0L, await counters.GetAsync(key), "Read.");
        Check.Equal(4L, await counters.AddAsync(key, 4), "Counting goes on from zero, not from -8.");
        Check.Equal(0L, await counters.AddAsync(new CounterKey("never", "s"), -1), "A negative amount on a counter never written.");
        Check.Equal(0L, await counters.GetAsync(new CounterKey("never", "s")), "It stays at zero.");
    }

    [StorageFact]
    [Trait("Rule", "C-4")]
    public async Task Adding_zero_returns_the_value_and_changes_nothing()
    {
        var counters = Counters();
        var key = new CounterKey("reserved", "s", CounterWindow.Day);
        await counters.AddAsync(key, 3);

        Check.Equal(3L, await counters.AddAsync(key, 0), "Adding zero returns the current value.");
        Check.Equal(0L, await counters.AddAsync(new CounterKey("never", "s"), 0), "Adding zero to a counter never written.");
        Check.Equal(3L, await counters.GetAsync(key), "Value afterwards.");
    }

    [StorageFact]
    [Trait("Rule", "C-4")]
    [Trait("Rule", "C-6")]
    public async Task An_add_that_changes_nothing_writes_nothing_and_records_no_operation_id()
    {
        var counters = Counters();
        var (day, total) = (new CounterKey("reserved", "s", CounterWindow.Day), new CounterKey("reserved", "s"));

        Check.Equal(0L, await counters.AddAsync(day, 0, operationId: "zero"), "Adding zero with an operation id.");
        Check.Equal(0L, await counters.AddAsync(day, -5, operationId: "back"), "Taking away from a counter that is at zero, with an operation id.");
        Check.Equal(0L, await counters.AddAsync(total, -1, operationId: "back"), "The same for a Total counter.");
        Check.Equal(0, (await RawRowsAsync(Env.CountersTable)).Count, "An add that changes nothing writes nothing (C-4): no counter and no operation id.");

        // The ids were not recorded, so the same ids with an amount that changes the value are no repetitions.
        Check.Equal(4L, await counters.AddAsync(day, 4, operationId: "zero"), "The id of the add of zero is not recorded.");
        Check.Equal(6L, await counters.AddAsync(day, 2, operationId: "back"), "The id of the add that stopped at zero without a change is not recorded.");
        Check.Equal(0L, await counters.AddAsync(day, -10, operationId: "all"), "Taking more away than there is changes the value and records the id.");
        await counters.AddAsync(day, 3);
        Check.Equal(3L, await counters.AddAsync(day, -10, operationId: "all"), "Repeated, it changes nothing.");
    }

    // C-5

    [StorageFact]
    [Trait("Rule", "C-5")]
    public async Task TryAdd_adds_only_up_to_the_limit_and_reports_the_current_value_when_it_refuses()
    {
        var counters = Counters();
        var key = new CounterKey("messages", "user", CounterWindow.Day);
        var end = WindowOf(CounterWindow.Day, Now).End;
        await counters.AddAsync(key, 8);

        Check.Equal(new LimitResult(true, 10, 10, end), await counters.TryAddAsync(key, 2, 10), "8 + 2 is exactly the limit: accepted, with the value after the add.");
        Check.Equal(new LimitResult(false, 10, 10, end), await counters.TryAddAsync(key, 1, 10), "10 + 1 is above the limit: refused, with the current value.");
        Check.Equal(new LimitResult(false, 10, 12, end), await counters.TryAddAsync(key, 3, 12), "10 + 3 is above a limit of 12.");
        Check.Equal(10L, await counters.GetAsync(key), "Refusals add nothing.");
        Check.Equal(new LimitResult(false, 0, 0, null), await counters.TryAddAsync(new CounterKey("messages", "other"), 1, 0), "A limit of 0 refuses every amount; Total counters have no WindowEnd.");
        Check.Equal(new LimitResult(false, 0, 4, end), await counters.TryAddAsync(key with { Scope = "new" }, 5, 4), "An amount above the limit is refused even on an empty counter.");
        Time.Advance(TimeSpan.FromDays(1));
        Check.Equal(new LimitResult(true, 1, 10, end.AddDays(1)), await counters.TryAddAsync(key, 1, 10), "A day later the call falls in the next window, which starts at zero.");
    }

    // C-6

    [StorageFact]
    [Trait("Rule", "C-6")]
    public async Task An_add_repeated_with_its_operation_id_changes_nothing_and_returns_the_current_value()
    {
        var counters = Counters();
        var key = new CounterKey("credits", "user", CounterWindow.Day);

        Check.Equal(5L, await counters.AddAsync(key, 5, operationId: "order-1"), "First add with the id.");
        Check.Equal(6L, await counters.AddAsync(key, 1), "Another add without an id.");
        Check.Equal(6L, await Counters().AddAsync(key, 5, operationId: "order-1"), "Repeated by another instance: nothing changes, the current value is returned.");
        Check.Equal(8L, await counters.AddAsync(key, 2, operationId: "order-2"), "Another id counts.");
        Check.Equal(3L, await counters.AddAsync(key with { Scope = "other" }, 3, operationId: "order-1"), "The same id on another counter counts.");
        Check.Equal(4L, await counters.AddAsync(key with { Window = CounterWindow.Total }, 4, operationId: "order-1"), "The same id on another window kind counts.");
        Check.Equal(2L, await counters.AddAsync(key, 2, Now.AddDays(-1), "order-1"), "The same id in another window of the counter is a new add.");
        Check.Equal(8L, await counters.GetAsync(key), "Value of the counter of today.");
    }

    [StorageFact]
    [Trait("Rule", "C-1")]
    [Trait("Rule", "C-6")]
    public async Task Operation_ids_may_contain_any_characters_and_are_compared_exactly()
    {
        var counters = Counters();
        var key = new CounterKey("orders", "t", CounterWindow.Day);
        string[] ids =
        [
            "a", "A", "a ", " a", "a/b", "a\\b", "a#b?c", "a%2Fb", "a,b", "a|b", "~a", "ä", "a\u0308", "😀", "line\nbreak\ttab\u0001\u007f", "it's \"quoted\"",
            new string('/', 100), new string('/', 99) + "\\", string.Concat(Enumerable.Repeat("😀", 50)), new string('x', 99) + "a", new string('x', 99) + "b",
        ];

        var value = 0L;
        foreach (var id in ids)
        {
            Check.Equal(++value, await counters.AddAsync(key, 1, operationId: id), $"First add with the operation id {Show(id)}: it is an id of its own, however similar to the others.");
        }

        foreach (var id in ids)
        {
            Check.Equal(value, await counters.AddAsync(key, 1, operationId: id), $"Repeated with the operation id {Show(id)}: nothing changes.");
            Assert.True((await counters.TryAddAsync(key, 1, 1000, id)).Accepted, $"A limited add with the recorded id {Show(id)} is a repetition too.");
        }

        Check.Equal((long)ids.Length, await counters.GetAsync(key), "Every id counted once.");
        foreach (var row in await RawRowsAsync(Env.CountersTable))
        {
            Assert.True(row.PartitionKey.Length <= 512 && row.RowKey.Length <= 512, $"Keys have at most 512 characters (L-1); this row has {row.PartitionKey.Length} and {row.RowKey.Length}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "C-6")]
    public async Task A_window_counts_an_operation_id_once_and_the_next_window_again()
    {
        var counters = Counters();
        var key = new CounterKey("logins", "user", CounterWindow.Hour);

        await counters.AddAsync(key, 1, operationId: "session");
        await counters.AddAsync(key, 1, operationId: "session");
        Time.Advance(TimeSpan.FromHours(1));
        await counters.AddAsync(key, 1, operationId: "session");

        Check.Equal(1L, await counters.GetAsync(key), "The next window counts the id again.");
        Check.Equal(1L, await counters.GetAsync(key, Now.AddHours(-1)), "The window before counted it once.");
    }

    [StorageFact]
    [Trait("Rule", "C-6")]
    public async Task A_limited_add_repeated_with_its_id_is_accepted_again_without_adding_and_a_refused_one_is_a_new_try()
    {
        var counters = Counters();
        var key = new CounterKey("seats", "event", CounterWindow.Total);

        Check.Equal(new LimitResult(true, 2, 3, null), await counters.TryAddAsync(key, 2, 3, "booking-1"), "First booking.");
        Check.Equal(new LimitResult(true, 2, 3, null), await Counters().TryAddAsync(key, 2, 3, "booking-1"), "Repeated, although 2 more would not fit: accepted again with the current value, nothing added.");
        Check.Equal(new LimitResult(false, 2, 3, null), await counters.TryAddAsync(key, 2, 3, "booking-2"), "A second booking does not fit.");
        Check.Equal(0L, await counters.AddAsync(key, -2), "The first booking is given back.");
        Check.Equal(new LimitResult(true, 2, 3, null), await counters.TryAddAsync(key, 2, 3, "booking-2"), "The refused booking recorded nothing, so repeating it is a new try, which fits now.");
        Check.Equal(2L, await counters.GetAsync(key), "Value.");
    }

    // C-7

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task TryAddAll_adds_to_every_counter_when_all_limits_allow_it()
    {
        var counters = Counters();
        var (user, tenant) = (new CounterKey("images", "t/u", CounterWindow.Hour), new CounterKey("images", "t", CounterWindow.Day));
        await counters.AddAsync(tenant, 5);

        var result = await counters.TryAddAllAsync([new(user, 10), new(tenant, 100)], 3);

        Assert.True(result.Accepted, "Both limits allow 3.");
        Check.Null(result.RetryAt, "RetryAt of an accepted call.");
        Check.Sequence([new LimitResult(true, 3, 10, WindowOf(CounterWindow.Hour, Now).End), new LimitResult(true, 8, 100, WindowOf(CounterWindow.Day, Now).End)], result.Results, "One result per limit, in order.");
        Check.Equal(3L, await counters.GetAsync(user), "User counter.");
        Check.Equal(8L, await counters.GetAsync(tenant), "Tenant counter.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task TryAddAll_stops_at_the_first_refusal_and_gives_the_amount_back_to_those_before()
    {
        var counters = Counters();
        var (user, tenant, global) = (new CounterKey("images", "t/u", CounterWindow.Hour), new CounterKey("images", "t", CounterWindow.Day), new CounterKey("images", "all", CounterWindow.Month));
        await counters.AddAsync(user, 1);
        await counters.AddAsync(tenant, 9);

        var result = await counters.TryAddAllAsync([new(user, 10), new(tenant, 10), new(global, 1000)], 2);

        Assert.False(result.Accepted, "The tenant limit refuses: 9 + 2 > 10.");
        Check.Equal(2, result.Results.Count, "The results end with the refusal; the third limit is not checked.");
        Check.Equal(new LimitResult(false, 9, 10, WindowOf(CounterWindow.Day, Now).End), result.Results[1], "The refusal.");
        Check.Equal(WindowOf(CounterWindow.Day, Now).End, result.RetryAt, "RetryAt is the end of the refusing window.");
        Check.Equal(1L, await counters.GetAsync(user), "The amount was given back to the user counter.");
        Check.Equal(9L, await counters.GetAsync(tenant), "The tenant counter is unchanged.");
        Check.Equal(0L, await counters.GetAsync(global), "The global counter was not touched.");

        var first = await counters.TryAddAllAsync([new(tenant, 10), new(user, 10)], 2);
        Assert.False(first.Accepted, "Refused by the first limit.");
        Check.Equal(1, first.Results.Count, "Refused by the first limit: one result.");
        Check.Equal(1L, await counters.GetAsync(user), "The user counter after the second call.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task TryAddAll_refused_by_a_Total_counter_has_no_RetryAt()
    {
        var counters = Counters();
        var result = await counters.TryAddAllAsync([new(new CounterKey("a", "s", CounterWindow.Day), 5), new(new CounterKey("a", "s"), 0)], 1);

        Assert.False(result.Accepted, "A limit of 0 refuses.");
        Check.Null(result.RetryAt, "Refused by a Total counter.");
        Check.Equal(0L, await counters.GetAsync(new CounterKey("a", "s", CounterWindow.Day)), "Given back.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task TryAddAll_repeated_with_its_operation_id_is_accepted_again_without_adding()
    {
        var counters = Counters();
        var (user, tenant) = (new CounterKey("images", "t/u", CounterWindow.Hour), new CounterKey("images", "t", CounterWindow.Day));

        Assert.True((await counters.TryAddAllAsync([new(user, 2), new(tenant, 2)], 2, "upload-1")).Accepted, "First call.");
        var repeated = await Counters().TryAddAllAsync([new(user, 2), new(tenant, 2)], 2, "upload-1");

        Assert.True(repeated.Accepted, "Repeated with its id, although nothing more fits: accepted again.");
        Check.Equal(2L, await counters.GetAsync(user), "Nothing was added to the user counter.");
        Check.Equal(2L, await counters.GetAsync(tenant), "Nothing was added to the tenant counter.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    [Trait("Rule", "C-6")]
    public async Task Giving_back_removes_the_operation_id_so_that_repeating_a_refused_TryAddAll_is_a_new_try()
    {
        var counters = Counters();
        var (user, tenant) = (new CounterKey("images", "t/u", CounterWindow.Hour), new CounterKey("images", "t", CounterWindow.Day));
        await counters.AddAsync(tenant, 10);

        var refused = await counters.TryAddAllAsync([new(user, 3), new(tenant, 10)], 2, "upload-1");
        Assert.False(refused.Accepted, "The tenant counter is at its limit.");
        Check.Equal(0L, await counters.GetAsync(user), "The amount was given back to the user counter.");

        // Others use up the user's limit. Had the user counter kept the id, the repetition would be accepted there without adding.
        await counters.AddAsync(user, 3);
        await counters.AddAsync(tenant, -5);
        var repeated = await Counters().TryAddAllAsync([new(user, 3), new(tenant, 10)], 2, "upload-1");

        Assert.False(repeated.Accepted, "Giving back removed the operation id from the user counter, so the repetition is a new try (C-7), and the user counter is full now.");
        Check.Sequence([new LimitResult(false, 3, 3, WindowOf(CounterWindow.Hour, Now).End)], repeated.Results, "Refused by the first limit.");
        Check.Equal(5L, await counters.GetAsync(tenant), "The tenant counter is untouched.");

        await counters.AddAsync(user, -2);
        var third = await Counters().TryAddAllAsync([new(user, 3), new(tenant, 10)], 2, "upload-1");
        Assert.True(third.Accepted, "With room in both counters the same call is accepted.");
        Check.Equal((3L, 7L), (await counters.GetAsync(user), await counters.GetAsync(tenant)), "Both counters have the amount once.");
        Assert.True((await Counters().TryAddAllAsync([new(user, 3), new(tenant, 10)], 2, "upload-1")).Accepted, "Now the id is recorded: repeated, the call is accepted again although the user counter is full.");
        Check.Equal((3L, 7L), (await counters.GetAsync(user), await counters.GetAsync(tenant)), "Nothing is added by the repetition.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task TryAddAll_accepts_one_name_and_scope_with_different_window_kinds()
    {
        var counters = Counters();
        var day = new CounterKey("calls", "s", CounterWindow.Day);

        var result = await counters.TryAddAllAsync([new(day with { Window = CounterWindow.Minute }, 5), new(day, 100)], 1);

        Assert.True(result.Accepted, "Two window kinds are two counters (C-1), not the same one twice.");
        Check.Equal(1L, await counters.GetAsync(day), "Day counter.");
    }

    // C-8

    [StorageFact]
    [Trait("Rule", "C-8")]
    public async Task GetHistory_returns_every_overlapping_window_in_order_with_zeros()
    {
        var counters = Counters();
        var key = new CounterKey("visits", "page", CounterWindow.Day);
        var day = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        await counters.AddAsync(key, 3, day.AddHours(5));
        await counters.AddAsync(key, 7, day.AddDays(2).AddHours(23));
        await counters.AddAsync(key, 100, day.AddDays(-1));
        await counters.AddAsync(key, 100, day.AddDays(4));

        var history = await counters.GetHistoryAsync(key, day.AddHours(12), day.AddDays(3).AddTicks(1));

        Check.Sequence(
            [new CounterValue(day, day.AddDays(1), 3), new CounterValue(day.AddDays(1), day.AddDays(2), 0), new CounterValue(day.AddDays(2), day.AddDays(3), 7), new CounterValue(day.AddDays(3), day.AddDays(4), 0)],
            history,
            "From noon of the first day to a tick after the start of the fourth: four windows, oldest first, zero where nothing was counted.");
        Check.Sequence(
            [new CounterValue(day, day.AddDays(1), 3), new CounterValue(day.AddDays(1), day.AddDays(2), 0)],
            await counters.GetHistoryAsync(key, day.AddHours(12), day.AddDays(2)),
            "The end of the range is exclusive: a range ending where a window starts does not include it.");
        Check.Sequence(
            [new CounterValue(day.AddHours(-2), day.AddHours(-1), 0)],
            await counters.GetHistoryAsync(key with { Window = CounterWindow.Hour }, day.AddHours(-2), day.AddHours(-1)),
            "An hour counter never written.");
    }

    [StorageFact]
    [Trait("Rule", "C-8")]
    public async Task GetHistory_reads_month_and_week_windows_of_their_true_length()
    {
        var counters = Counters();
        var month = new CounterKey("revenue", "s", CounterWindow.Month);
        var week = new CounterKey("revenue", "s", CounterWindow.Week);
        var at = new DateTimeOffset(2028, 2, 15, 0, 0, 0, TimeSpan.Zero);
        await counters.AddAsync(month, 2, at);
        await counters.AddAsync(week, 3, at);

        var months = await counters.GetHistoryAsync(month, new DateTimeOffset(2028, 1, 31, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2028, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var weeks = await counters.GetHistoryAsync(week, at, at.AddDays(8));

        Check.Sequence(
            [new CounterValue(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2028, 2, 1, 0, 0, 0, TimeSpan.Zero), 0), new CounterValue(new DateTimeOffset(2028, 2, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2028, 3, 1, 0, 0, 0, TimeSpan.Zero), 2)],
            months,
            "January and February of a leap year.");
        Check.Sequence(
            [new CounterValue(new DateTimeOffset(2028, 2, 14, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2028, 2, 21, 0, 0, 0, TimeSpan.Zero), 3), new CounterValue(new DateTimeOffset(2028, 2, 21, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2028, 2, 28, 0, 0, 0, TimeSpan.Zero), 0)],
            weeks,
            "Tuesday the 15th to Wednesday the 23rd: the weeks from Monday the 14th and Monday the 21st.");
    }

    [StorageFact]
    [Trait("Rule", "C-8")]
    public async Task GetHistory_rejects_empty_reversed_and_too_long_ranges()
    {
        var counters = Counters();
        var key = new CounterKey("visits", "page", CounterWindow.Minute);
        var from = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

        await Check.ThrowsAsync<ArgumentException>(() => counters.GetHistoryAsync(key, from, from), "An empty range.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.GetHistoryAsync(key, from, from.AddTicks(-1)), "A reversed range.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.GetHistoryAsync(key, from, from.AddMinutes(1000).AddTicks(1)), "1,001 windows.");
        await Check.ThrowsAsync<ArgumentException>(() => counters.GetHistoryAsync(key, from.AddSeconds(30), from.AddMinutes(1000).AddSeconds(30)), "1,001 windows, because the first one starts before the range.");

        var longest = await counters.GetHistoryAsync(key, from, from.AddMinutes(1000));
        Check.Equal(1000, longest.Count, "1,000 windows are allowed.");
        Assert.True(longest.All(v => v.Value == 0), "All zero.");
        Check.Equal(from.AddMinutes(999), longest[^1].WindowStart, "Start of the last window.");
    }

    // C-9

    [StorageFact]
    [Trait("Rule", "C-9")]
    public async Task Purge_removes_ended_windows_of_the_name_in_every_scope_and_kind_and_nothing_else()
    {
        var counters = Counters();
        var old = new DateTimeOffset(2025, 6, 18, 10, 30, 0, TimeSpan.Zero);
        var cutoff = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Each of these counters has exactly one window, which ended before the cutoff.
        CounterKey[] purged = [new("images", "t1", CounterWindow.Minute), new("images", "t1", CounterWindow.Hour), new("images", "t2", CounterWindow.Day), new("images", "t2/u", CounterWindow.Week), new("images", "", CounterWindow.Month), new("images", "t3", CounterWindow.Year)];
        foreach (var key in purged)
        {
            await counters.AddAsync(key, 5, old);
        }

        // These stay: a window that ends after the cutoff, a Total counter, other names.
        var firstDay = new CounterKey("images", "t4", CounterWindow.Day);
        await counters.AddAsync(firstDay, 6, cutoff);
        await counters.AddAsync(new CounterKey("images", "t1"), 7, old);
        await counters.AddAsync(new CounterKey("images-other", "t1", CounterWindow.Day), 8, old);
        await counters.AddAsync(new CounterKey("image", "t1", CounterWindow.Day), 9, old);
        await counters.AddAsync(new CounterKey("imagess", "t1", CounterWindow.Day), 10, old);

        var removed = await Counters().PurgeAsync("images", cutoff);

        Check.Equal(purged.Length, removed, "PurgeAsync returns the number of windows removed: six counters had one window each that ended before the cutoff.");
        foreach (var key in purged)
        {
            Check.Equal(0L, await counters.GetAsync(key, old), $"{key.Window} counter of scope '{key.Scope}' after the purge.");
        }

        Check.Equal(6L, await counters.GetAsync(firstDay, cutoff), "A window that starts at the cutoff has not ended before it.");
        Check.Equal(7L, await counters.GetAsync(new CounterKey("images", "t1")), "Total counters stay.");
        Check.Equal(8L, await counters.GetAsync(new CounterKey("images-other", "t1", CounterWindow.Day), old), "Another name stays.");
        Check.Equal(9L, await counters.GetAsync(new CounterKey("image", "t1", CounterWindow.Day), old), "A name that is a prefix stays.");
        Check.Equal(10L, await counters.GetAsync(new CounterKey("imagess", "t1", CounterWindow.Day), old), "A name with the purged one as prefix stays.");
        Check.Equal(0, await counters.PurgeAsync("images", cutoff.AddTicks(-1)), "Nothing left that ended before the cutoff.");
    }

    [StorageFact]
    [Trait("Rule", "C-9")]
    public async Task Purge_removes_a_window_that_ended_exactly_at_the_time_and_keeps_later_ones()
    {
        var counters = Counters();
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var day = new DateTimeOffset(2025, 12, 30, 0, 0, 0, TimeSpan.Zero);
        await counters.AddAsync(key, 1, day);
        await counters.AddAsync(key, 2, day.AddDays(1));

        Check.Equal(1, await counters.PurgeAsync("images", day.AddDays(1)), "The first window ended exactly at the time, the second ends a day later.");

        Check.Equal(0L, await counters.GetAsync(key, day), "Removed.");
        Check.Equal(2L, await counters.GetAsync(key, day.AddDays(1)), "Kept.");
    }

    [StorageFact]
    [Trait("Rule", "C-9")]
    public async Task Purge_returns_the_number_of_windows_not_of_counters_or_operation_ids()
    {
        var counters = Counters();
        var first = new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var (day, hour) = (new CounterKey("images", "t", CounterWindow.Day), new CounterKey("images", "t", CounterWindow.Hour));
        for (var i = 0; i < 5; i++)
        {
            await counters.AddAsync(day, 1, first.AddDays(i), $"a{i}");
            await counters.AddAsync(day, 1, first.AddDays(i), $"b{i}");
            await counters.AddAsync(day, 1, first.AddDays(i));
        }

        await counters.AddAsync(hour, 1, first, "a0");
        await counters.AddAsync(hour, 1, first.AddHours(1), "a0");
        await counters.AddAsync(day with { Scope = "other" }, 1, first.AddDays(1), "a0");
        await counters.AddAsync(day with { Window = CounterWindow.Total }, 1, first, "a0");

        Check.Equal(6, await counters.PurgeAsync("images", first.AddDays(3)), "Ended at or before the third day: three windows of the Day counter of scope t, two of its Hour counter, one of scope other. One per counter and window; the operation ids recorded in them are not counted (C-9).");

        Check.Sequence([0L, 0L, 0L, 3L, 3L], (await counters.GetHistoryAsync(day, first, first.AddDays(5))).Select(v => v.Value), "The Day counter of scope t afterwards.");
        Check.Equal(2, await counters.PurgeAsync("images", first.AddDays(5)), "The two windows left.");
        Check.Equal(0, await counters.PurgeAsync("images", first.AddDays(5)), "Nothing left but the Total counter.");
        Check.Equal(1L, await counters.GetAsync(day with { Window = CounterWindow.Total }), "The Total counter stays.");
    }

    [StorageFact]
    [Trait("Rule", "C-9")]
    [Trait("Rule", "C-4")]
    public async Task Purge_counts_a_window_whatever_its_value()
    {
        var counters = Counters();
        var first = new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var day = new CounterKey("images", "t", CounterWindow.Day);
        await counters.AddAsync(day, 5, first, "reserve");
        await counters.AddAsync(day, -5, first, "cancel");
        await counters.AddAsync(day, 2, first.AddDays(1));
        Check.Sequence([0L, 2L], (await counters.GetHistoryAsync(day, first, first.AddDays(2))).Select(v => v.Value), "The first window was written and is back at zero.");

        Check.Equal(2, await counters.PurgeAsync("images", first.AddDays(2)), "Both windows are removed and count, whatever their value (C-9).");

        Check.Equal(5L, await counters.AddAsync(day, 5, first, "reserve"), "The operation ids of the window at zero are removed too.");
        Check.Equal(0, await counters.PurgeAsync("other", first.AddDays(2)), "A name never written has no windows.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_cancels_the_call_and_adds_nothing()
    {
        var counters = Counters();
        var (key, other) = (new CounterKey("images", "t", CounterWindow.Day), new CounterKey("images", "u", CounterWindow.Day));
        await counters.AddAsync(key, 2);
        var cancelled = new CancellationToken(true);

        await Check.ThrowsAsync<OperationCanceledException>(() => counters.AddAsync(key, 1, cancellationToken: cancelled), "AddAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => counters.AddAsync(key, 1, operationId: "op", cancellationToken: cancelled), "AddAsync with an operation id and a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => counters.GetAsync(key, cancellationToken: cancelled), "GetAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => counters.TryAddAsync(key, 1, 10, cancellationToken: cancelled), "TryAddAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => counters.TryAddAllAsync([new(other, 10), new(key, 10)], 1, "op", cancelled), "TryAddAllAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => counters.GetHistoryAsync(key, Now, Now.AddDays(1), cancelled), "GetHistoryAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => counters.PurgeAsync("images", Now.AddDays(2), cancelled), "PurgeAsync with a cancelled token.");

        Check.Equal((2L, 0L), (await counters.GetAsync(key), await counters.GetAsync(other)), "Nothing was added or removed by the cancelled calls.");
        Check.Equal(3L, await counters.AddAsync(key, 1, operationId: "op"), "The cancelled add recorded no operation id.");
    }

    [StorageFact]
    [Trait("Rule", "C-9")]
    [Trait("Rule", "C-6")]
    [Trait("Rule", "C-4")]
    public async Task Purge_removes_the_operation_ids_too_and_adds_start_again_from_zero()
    {
        var counters = Counters();
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var day = new DateTimeOffset(2025, 12, 30, 12, 0, 0, TimeSpan.Zero);
        await counters.AddAsync(key, 4, day, "op");
        await counters.AddAsync(key, 1, day);

        Check.Equal(1, await counters.PurgeAsync("images", new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero)), "One window removed.");

        Check.Equal(0L, await counters.GetAsync(key, day), "A purged counter has value 0.");
        Check.Equal(4L, await counters.AddAsync(key, 4, day, "op"), "The id was removed with the window, so the same add counts again, from zero.");
        Check.Equal(4L, await counters.AddAsync(key, 4, day, "op"), "Now it is recorded again.");
    }

    [StorageFact]
    [Trait("Rule", "C-9")]
    [Trait("Rule", "C-3")]
    public async Task Purge_can_run_alongside_adds()
    {
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var instances = Enumerable.Range(0, 10).Select(_ => Counters()).ToArray();
        for (var day = 1; day <= 20; day++)
        {
            await instances[0].AddAsync(key with { Scope = $"old{day}" }, 1, Now.AddDays(-day));
        }

        // Twenty adds in all: a call can lose at most nineteen times, so none may see CounterBusyException (C-3).
        var adds = Task.WhenAll(instances.Select(async c =>
        {
            for (var i = 0; i < 2; i++)
            {
                await c.AddAsync(key);
            }
        }));
        var purged = await Counters().PurgeAsync("images", WindowOf(CounterWindow.Day, Now).Start);
        await adds;

        Check.Equal(20, purged, "Twenty old windows removed.");
        Check.Equal(20L, await Counters().GetAsync(key), "No add to the current window may be lost by the purge running alongside.");
    }

    // C-11, C-12

    private static readonly CounterWindow[] AllWindows = Enum.GetValues<CounterWindow>();

    /// <summary>A scope prefix whose scopes are longer than 400 characters when encoded, so that their keys hold hashes.</summary>
    private static readonly string LongPrefix = new string('|', 90) + "Ü/";

    private async Task FillAsync(string name, string scope)
    {
        foreach (var window in AllWindows)
        {
            await Counters().AddAsync(new CounterKey(name, scope, window), 2, operationId: "op");
        }
    }

    private async Task CheckAsync(string name, string scope, long expected, string because)
    {
        foreach (var window in AllWindows)
        {
            Check.Equal(expected, await Counters().GetAsync(new CounterKey(name, scope, window)), $"{because} ({name}, {Show(scope)}, {window})");
        }
    }

    [StorageTheory]
    [InlineData("a")]
    [InlineData("")]
    [InlineData("tenant/42|Ü")]
    [Trait("Rule", "C-11")]
    public async Task Delete_removes_every_window_of_one_scope_with_its_operation_ids_and_nothing_else(string scope)
    {
        await FillAsync("n", scope);
        await Counters().AddAsync(new CounterKey("n", scope, CounterWindow.Day), 1, Now.AddDays(-3), "old");
        (string Name, string Scope)[] others = [("n", scope + "b"), ("n", scope + ",x"), ("nx", scope), ("n,", scope), ("N", scope)];
        foreach (var (name, other) in others)
        {
            await FillAsync(name, other);
        }

        Check.Equal(AllWindows.Length + 1, await Counters().DeleteAsync("n", scope), "One window of each kind and the old day.");

        await CheckAsync("n", scope, 0, "Deleted.");
        foreach (var (name, other) in others)
        {
            await CheckAsync(name, other, 2, "A neighbour stays.");
            Check.Equal(2L, await Counters().AddAsync(new CounterKey(name, other), 2, operationId: "op"), "Its operation ids stay.");
        }

        foreach (var window in AllWindows)
        {
            Check.Equal(2L, await Counters().AddAsync(new CounterKey("n", scope, window), 2, operationId: "op"), "The id went with the window and counts again.");
        }

        Check.Equal(1L, await Counters().AddAsync(new CounterKey("n", scope, CounterWindow.Day), 1, Now.AddDays(-3), "old"), "The id of the old day counts again too.");
    }

    [StorageTheory]
    [InlineData("tenant-4|", "tenant-4|u", "tenant-42|u")]
    [InlineData("tenant-4|", "tenant-4|", "tenant-4")]
    [InlineData("Ab", "Abc", "abc")]
    [InlineData("a/", "a/b", "a.b")]
    [InlineData("a", "a,b", "b")]
    [InlineData("Größe", "Größe|1", "Grösse|1")]
    [InlineData(";", ";a", "a;")]
    [InlineData("~", "~1", "}1")]
    [Trait("Rule", "C-12")]
    public async Task Delete_by_prefix_compares_the_start_of_the_scope_ordinally(string prefix, string matching, string other)
    {
        await FillAsync("n", matching);
        await FillAsync("n", other);
        await FillAsync("nn", matching);

        Check.Equal(AllWindows.Length, await Counters().DeleteByScopePrefixAsync("n", prefix), "Windows removed.");

        await CheckAsync("n", matching, 0, "Starts with the prefix.");
        await CheckAsync("n", other, 2, "Does not start with the prefix.");
        await CheckAsync("nn", matching, 2, "Another name.");
        Check.Equal(2L, await Counters().AddAsync(new CounterKey("n", matching), 2, operationId: "op"), "The id counts again.");
        Check.Equal(0, await Counters().DeleteByScopePrefixAsync("never", prefix), "A name never written.");
    }

    [StorageFact]
    [Trait("Rule", "C-11")]
    [Trait("Rule", "C-12")]
    public async Task Hashed_scopes_are_matched_by_the_column_their_rows_carry()
    {
        var (first, second, other, third) = (LongPrefix + "1", LongPrefix + "2", new string('|', 90) + "ü/1", new string('/', 400));
        foreach (var scope in new[] { first, second, other, third })
        {
            await FillAsync("n", scope);
        }

        await FillAsync("n", "plain");
        foreach (var row in await RawRowsAsync(Env.CountersTable))
        {
            var hashed = row.RowKey[2..].StartsWith(';');
            Check.Equal(hashed, row.Columns.ContainsKey("Scope"), "Only rows with a hashed scope have the column.");
            Check.Equal(hashed ? 2 : 1, row.Columns.Count, "Columns of the row.");
        }

        Check.Equal(AllWindows.Length, await Counters().DeleteAsync("n", third), "Exact delete of a hashed scope.");
        Check.Equal(2 * AllWindows.Length, await Counters().DeleteByScopePrefixAsync("n", LongPrefix), "Both scopes behind the long prefix.");

        await CheckAsync("n", first, 0, "Deleted.");
        await CheckAsync("n", second, 0, "Deleted.");
        await CheckAsync("n", other, 2, "Another start.");
        await CheckAsync("n", "plain", 2, "Another start.");
        Check.Equal(2L, await Counters().AddAsync(new CounterKey("n", first), 2, operationId: "op"), "The id counts again.");
        Check.Equal(AllWindows.Length + 1, await Counters().DeleteByScopePrefixAsync("n", "|"), "A short prefix finds hashed scopes too.");
    }

    [StorageFact]
    [Trait("Rule", "C-12")]
    public async Task Delete_by_prefix_compares_characters_even_half_of_a_pair()
    {
        // Not a theory: a lone surrogate does not survive the serialization of test data.
        await FillAsync("n", "x😀");
        await FillAsync("n", "x");

        Check.Equal(AllWindows.Length, await Counters().DeleteByScopePrefixAsync("n", "x\ud83d"), "The first half of the character is a prefix.");

        await CheckAsync("n", "x", 2, "Stays.");
    }

    [StorageFact]
    [Trait("Rule", "C-12")]
    public async Task Rows_of_older_releases_without_the_column_go_when_another_row_names_their_scope()
    {
        var (known, unknown) = (LongPrefix + "known", LongPrefix + "unknown");
        await FillAsync("n", known);
        await FillAsync("n", unknown);
        await RemoveColumnAsync(r => true);
        // The next add writes the column again, here on one counter row only.
        await Counters().TryAddAsync(new CounterKey("n", known), 1, 100);

        Check.Equal(AllWindows.Length, await Counters().DeleteByScopePrefixAsync("n", LongPrefix), "All windows of the scope that one row names.");

        await CheckAsync("n", known, 0, "Deleted.");
        await CheckAsync("n", unknown, 2, "No row says what its scope is (the limit of C-12).");
        Check.Equal(2L, await Counters().AddAsync(new CounterKey("n", known), 2, operationId: "op"), "Also the ids written without the column are gone.");
        Check.Equal(AllWindows.Length, await Counters().DeleteAsync("n", unknown), "The exact scope finds it.");
    }

    private async Task RemoveColumnAsync(Func<TableRow, bool> match)
    {
        foreach (var row in (await RawRowsAsync(Env.CountersTable)).Where(match))
        {
            await Raw.ExecuteAsync(Env.CountersTable, [new RowOperation(RowOperationKind.Upsert, row.PartitionKey, row.RowKey,
                row.Columns.Where(c => c.Key != "Scope").ToDictionary())]);
        }
    }

    [StorageFact]
    [Trait("Rule", "C-11")]
    public async Task Delete_removes_operation_ids_whose_counter_row_is_gone()
    {
        var key = new CounterKey("n", "s", CounterWindow.Day);
        await Counters().AddAsync(key, 3, operationId: "op");
        var counter = (await RawRowsAsync(Env.CountersTable)).Single(r => r.RowKey.StartsWith("c,", StringComparison.Ordinal));
        await Raw.ExecuteAsync(Env.CountersTable, [new RowOperation(RowOperationKind.Delete, counter.PartitionKey, counter.RowKey, IfMatch: Azure.ETag.All)]);

        Check.Equal(0, await Counters().DeleteByScopePrefixAsync("n", "s"), "No window left to count.");

        Check.Equal(0, (await RawRowsAsync(Env.CountersTable)).Count, "The id is removed.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "C-11")]
    [Trait("Rule", "C-12")]
    public async Task Delete_removes_more_rows_than_fit_in_one_batch(bool byPrefix)
    {
        var key = new CounterKey("n", "t|1", CounterWindow.Total);
        for (var i = 0; i < 130; i++)
        {
            await Counters().AddAsync(key, 1, operationId: $"op{i}");
        }

        for (var i = 0; i < 110; i++)
        {
            await Counters().AddAsync(key with { Scope = $"t|x{i}" });
        }

        var expected = byPrefix ? 111 : 1;
        Check.Equal(expected, byPrefix ? await Counters().DeleteByScopePrefixAsync("n", "t|") : await Counters().DeleteAsync("n", "t|1"), "Windows removed.");

        Check.Equal(byPrefix ? 0 : 110, (await RawRowsAsync(Env.CountersTable)).Count, "Rows left.");
    }

    [StorageFact]
    [Trait("Rule", "C-11")]
    [Trait("Rule", "C-12")]
    public async Task Delete_can_run_alongside_adds_deletes_and_purge()
    {
        var key = new CounterKey("n", "t|u", CounterWindow.Day);
        for (var day = 1; day <= 10; day++)
        {
            await Counters().AddAsync(key, 1, Now.AddDays(-day), "op");
        }

        var instances = Enumerable.Range(0, 5).Select(_ => Counters()).ToArray();
        var adds = Task.WhenAll(instances.Select(async (c, i) =>
        {
            for (var j = 0; j < 3; j++)
            {
                await c.AddAsync(key, 1, operationId: $"add-{i}-{j}");
            }
        }));
        var removed = await Task.WhenAll(
            Counters().DeleteAsync("n", "t|u"),
            Counters().DeleteByScopePrefixAsync("n", "t|"),
            Counters().PurgeAsync("n", WindowOf(CounterWindow.Day, Now).Start));
        await adds;

        Assert.True(removed.Sum() >= 10, $"Every old window is removed by one of the calls, {removed.Sum()} counted.");
        for (var day = 1; day <= 10; day++)
        {
            Check.Equal(0L, await Counters().GetAsync(key, Now.AddDays(-day)), "Old window.");
        }

        // What is left counts exactly the adds whose ids are left: a repetition of all brings it to fifteen at most.
        var left = await Counters().GetAsync(key);
        var ids = (await RawRowsAsync(Env.CountersTable)).Count(r => r.RowKey.StartsWith("o,", StringComparison.Ordinal));
        Check.Equal(left, (long)ids, "Value and recorded ids agree.");
    }

    [StorageFact]
    [Trait("Rule", "C-11")]
    [Trait("Rule", "C-12")]
    public async Task Delete_validates_its_arguments()
    {
        var counters = Counters();
        foreach (var name in new[] { null!, "", new string('n', 101) })
        {
            await Check.ThrowsAsync<ArgumentException>(() => counters.DeleteAsync(name, "s"), "DeleteAsync name.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.DeleteByScopePrefixAsync(name, "s"), "DeleteByScopePrefixAsync name.");
        }

        foreach (var scope in new[] { null!, new string('s', 401) })
        {
            await Check.ThrowsAsync<ArgumentException>(() => counters.DeleteAsync("n", scope), "DeleteAsync scope.");
            await Check.ThrowsAsync<ArgumentException>(() => counters.DeleteByScopePrefixAsync("n", scope), "Prefix.");
        }

        await Check.ThrowsAsync<ArgumentException>(() => counters.DeleteByScopePrefixAsync("n", ""), "Empty prefix.");
        Check.Equal(0, await counters.DeleteAsync("n", ""), "An empty scope is valid.");
        Check.Equal(0, await counters.DeleteByScopePrefixAsync("n", new string('|', 400)), "The longest prefix.");
    }

    private static string Show(string text) => text.Length > 30 ? $"'{text[..20]}...' ({text.Length} characters)" : $"'{text}'";
}

public sealed class CounterTests_Fake() : CounterTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class CounterTests_Azurite() : CounterTests(new AzuriteEnvironment());
