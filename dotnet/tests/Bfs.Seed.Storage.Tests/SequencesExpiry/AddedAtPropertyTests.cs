using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>An entry of a log whose time comes with it, e.g. from an import.</summary>
public sealed record Occurrence(string Stream, string Id, DateTimeOffset? OccurredAt)
{
    public string? Text { get; init; }

    public string? Slug { get; init; }

    public static void Declare(StoreBuilder<Occurrence> store) =>
        store.Partition(e => e.Stream).Key(e => e.Id).UniqueIndex(e => e.Slug).TrackAddedAt(e => e.OccurredAt, acrossPartitions: true);

    public static void DeclareInPartitions(StoreBuilder<Occurrence> store) =>
        store.Partition(e => e.Stream).Key(e => e.Id).UniqueIndex(e => e.Slug).TrackAddedAt(e => e.OccurredAt);

    public static void DeclareUntracked(StoreBuilder<Occurrence> store) => store.Partition(e => e.Stream).Key(e => e.Id).UniqueIndex(e => e.Slug);

    public static string Name(Stored<Occurrence> entry) => $"{entry.Value.Stream}/{entry.Value.Id}";
}

/// <summary>The same with a DateTime.</summary>
public sealed record LocalOccurrence(string Stream, string Id, DateTime At);

/// <summary>SPEC N-11 to N-14: TrackAddedAt takes the creation time from a property.</summary>
[Trait("Area", "Newest first")]
public abstract class AddedAtPropertyTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected static readonly DateTimeOffset Old = new(2025, 3, 1, 8, 0, 0, TimeSpan.Zero);

    protected TestHost App => field ??= Host<Occurrence>(Occurrence.Declare);

    protected IStore<Occurrence> Store => App.Store<Occurrence>();

    protected static Occurrence Create(string name, DateTimeOffset? at) => new(name.Split('/')[0], name.Split('/')[1], at);

    protected async Task AddAsync(params (string Name, DateTimeOffset? At)[] entries)
    {
        foreach (var (name, at) in entries)
        {
            await Store.AddAsync(Create(name, at));
            Time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// The order newest first across partitions, in pages too, and within every partition; every record once; one row of N-7 per record.
    /// </summary>
    protected async Task AssertOrderAsync(IReadOnlyList<string> newestFirst, string because, bool addedAtIsTheProperty = true)
    {
        var all = await Store.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync();
        Check.Sequence(newestFirst, all.Select(Occurrence.Name), $"{because}: newest first across partitions.");
        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Store.LatestAsync(2, cursor);
            paged.AddRange(page.Items.Select(Occurrence.Name));
            cursor = page.Cursor;
        }
        while (cursor is not null && paged.Count < 1000);

        Check.Sequence(newestFirst, paged, $"{because}: pages of 2 of LatestAsync.");
        foreach (var stream in newestFirst.Select(n => n.Split('/')[0]).Distinct())
        {
            Check.Sequence(newestFirst.Where(n => n.StartsWith(stream + "/", StringComparison.Ordinal)), (await Store.In(stream).Query().NewestFirst().ToListAsync()).Select(Occurrence.Name), $"{because}: newest first in partition {stream}.");
        }

        Assert.All(all.Where(_ => addedAtIsTheProperty), e => Check.Equal(e.Value.OccurredAt?.ToUniversalTime(), e.AddedAt, $"{because}: AddedAt of {Occurrence.Name(e)} is its OccurredAt."));
        var listings = (await RawRowsAsync()).Count(r => r.PartitionKey.StartsWith("~n(", StringComparison.Ordinal));
        Check.Equal(newestFirst.Count, listings, $"{because}: one row of N-7 per record, none left over.");
    }

    // N-11

    [StorageFact]
    [Trait("Rule", "N-11")]
    public async Task An_import_keeps_its_original_order_whatever_order_it_runs_in()
    {
        await AddAsync(("p/3", Old.AddDays(3)), ("p/1", Old.AddDays(1)), ("q/2", Old.AddDays(2)), ("p/4", Old.AddDays(4)));

        await AssertOrderAsync(["p/4", "p/3", "q/2", "p/1"], "Imported in the order 3, 1, 2, 4 an hour apart");
    }

    [StorageFact]
    [Trait("Rule", "N-11")]
    [Trait("Rule", "N-1")]
    public async Task AddedAt_is_the_instant_of_the_property_in_every_result()
    {
        var at = new DateTimeOffset(2025, 3, 1, 10, 30, 0, TimeSpan.FromHours(2));
        var added = await Store.AddAsync(new Occurrence("p", "1", at) { Slug = "s" });
        var upserted = await Store.UpsertAsync(Create("p/2", at.AddMinutes(1)));
        var expected = new DateTimeOffset(2025, 3, 1, 8, 30, 0, TimeSpan.Zero);

        Check.Equal(expected, added.AddedAt, "AddAsync returns the instant of the property.");
        Check.Equal(TimeSpan.Zero, added.AddedAt!.Value.Offset, "With offset zero.");
        Check.Equal(expected.AddMinutes(1), upserted.AddedAt, "UpsertAsync of a new record.");
        var blog = Store.In("p");
        Check.Equal(expected, (await blog.GetAsync("1"))?.AddedAt, "GetAsync.");
        Check.Equal(expected, (await blog.GetManyAsync(["1"]))[0].AddedAt, "GetManyAsync.");
        Check.Equal(expected, (await blog.FindByUniqueAsync("Slug", "s"))?.AddedAt, "FindByUniqueAsync.");
        Check.Equal(expected, (await blog.Query().Where(e => e.Text == null).FirstOrDefaultAsync())?.AddedAt, "A query.");
        Check.Equal(expected, (await blog.LatestAsync(5)).Items[1].AddedAt, "LatestAsync on the partition.");
        Check.Equal(expected, (await Store.LatestAsync(5)).Items[1].AddedAt, "LatestAsync on the store.");
        Check.Equal(expected, (await blog.ModifyAsync("1", e => e with { Text = "x" }))?.AddedAt, "ModifyAsync without a change of the time.");
    }

    [StorageFact]
    [Trait("Rule", "N-11")]
    [Trait("Rule", "M-3")]
    public async Task A_DateTime_property_counts_as_UTC_like_a_stored_one()
    {
        var host = Host<LocalOccurrence>(s => s.Partition(e => e.Stream).Key(e => e.Id).TrackAddedAt(e => e.At, acrossPartitions: true));
        var store = host.Store<LocalOccurrence>();
        var utc = new DateTime(2025, 3, 1, 8, 0, 0, DateTimeKind.Utc);

        var unspecified = await store.AddAsync(new LocalOccurrence("p", "unspecified", DateTime.SpecifyKind(utc.AddHours(1), DateTimeKind.Unspecified)));
        var local = await store.AddAsync(new LocalOccurrence("p", "local", utc.AddHours(2).ToLocalTime()));
        await store.AddAsync(new LocalOccurrence("p", "utc", utc));

        Check.Equal(new DateTimeOffset(utc.AddHours(1)), unspecified.AddedAt, "An unspecified time is taken as UTC.");
        Check.Equal(new DateTimeOffset(utc.AddHours(2)), local.AddedAt, "A local time is converted.");
        Check.Sequence(["local", "unspecified", "utc"], (await store.LatestAsync(5)).Items.Select(e => e.Value.Id), "Order by the instants.");
    }

    // N-12

    [StorageFact]
    [Trait("Rule", "N-12")]
    public async Task Equal_times_come_in_key_order_and_across_partitions_in_partition_then_key_order()
    {
        await AddAsync(("q/b", Old), ("p/c", Old), ("p/a", Old.AddDays(-1)), ("q/a", Old), ("p/b", Old), ("p/a2", Old.AddDays(1)));

        await AssertOrderAsync(["p/a2", "p/b", "p/c", "q/a", "q/b", "p/a"], "Four records share a time");
    }

    [StorageFact]
    [Trait("Rule", "N-12")]
    public async Task Times_far_in_the_past_and_in_the_future_order_by_value()
    {
        var now = Time.GetUtcNow();
        await AddAsync(
            ("p/now", now), ("p/first", new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero)), ("p/last", new DateTimeOffset(9999, 12, 30, 0, 0, 0, TimeSpan.Zero)),
            ("p/tomorrow", now.AddDays(1)), ("p/tick", now.AddTicks(1)));

        await AssertOrderAsync(["p/last", "p/tomorrow", "p/tick", "p/now", "p/first"], "The earliest date Table Storage takes up to the end of 9999");
    }

    [StorageFact]
    [Trait("Rule", "N-12")]
    [Trait("Rule", "M-7")]
    public async Task A_time_before_1601_is_an_ArgumentException_and_nothing_is_written()
    {
        await Check.ThrowsAsync<ArgumentException>(() => Store.AddAsync(Create("p/1", new DateTimeOffset(1600, 12, 31, 0, 0, 0, TimeSpan.Zero))), "M-7.");

        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing was written, not even a row of N-7.");
    }

    [StorageFact]
    [Trait("Rule", "N-12")]
    [Trait("Rule", "Q-9")]
    public async Task Records_added_between_pages_appear_at_the_place_of_their_time()
    {
        await AddAsync(("p/9", Old.AddDays(9)), ("p/7", Old.AddDays(7)), ("p/5", Old.AddDays(5)), ("p/3", Old.AddDays(3)));
        var first = await Store.LatestAsync(2);
        Check.Sequence(["9", "7"], first.Items.Select(e => e.Value.Id), "First page.");

        await AddAsync(("p/8", Old.AddDays(8)), ("p/4", Old.AddDays(4)), ("p/10", Old.AddDays(10)));
        var rest = new List<string>();
        var cursor = first.Cursor;
        while (cursor is not null)
        {
            var page = await Store.LatestAsync(2, cursor);
            rest.AddRange(page.Items.Select(e => e.Value.Id));
            cursor = page.Cursor;
        }

        Check.Sequence(["5", "4", "3"], rest, "Behind the cursor: the existing ones once, and 4, whose time lies behind the cursor; 8 and 10 lie before it and do not show.");
    }

    [StorageFact]
    [Trait("Rule", "N-12")]
    [Trait("Rule", "U-1")]
    public async Task In_a_unit_of_work_the_times_count_not_the_order_of_the_calls()
    {
        await Store.In("p").BeginUnitOfWork()
            .Add(Create("p/1", Old.AddDays(1)))
            .Add(Create("p/3", Old.AddDays(3)))
            .Add(Create("p/2", Old.AddDays(2)))
            .CommitAsync();

        await AssertOrderAsync(["p/3", "p/2", "p/1"], "One unit of work");
    }

    // N-13

    public static TheoryData<string> Changes => ["ReplaceAsync", "ModifyAsync", "UpsertAsync", "unit of work"];

    [StorageTheory, MemberData(nameof(Changes))]
    [Trait("Rule", "N-13")]
    public async Task Changing_the_property_moves_the_record(string change)
    {
        await AddAsync(("p/1", Old.AddDays(1)), ("q/2", Old.AddDays(2)), ("p/3", Old.AddDays(3)));
        var moved = Create("p/1", Old.AddDays(5)) with { Text = "moved" };
        var etag = (await Store.In("p").GetAsync("1"))!.ETag;

        var result = change switch
        {
            "ReplaceAsync" => (await Store.ReplaceAsync(moved, etag)).AddedAt,
            "ModifyAsync" => (await Store.In("p").ModifyAsync("1", e => moved))!.AddedAt,
            "UpsertAsync" => (await Store.UpsertAsync(moved)).AddedAt,
            _ => await CommitAsync(),
        };

        if (change != "unit of work")
        {
            Check.Equal(Old.AddDays(5), result, $"{change} returns the new time as AddedAt.");
        }

        await AssertOrderAsync(["p/1", "p/3", "q/2"], $"p/1 moved to the front by {change}");
        await Store.In("p").ModifyAsync("1", e => e with { OccurredAt = Old });
        await AssertOrderAsync(["p/3", "q/2", "p/1"], $"After {change}, p/1 moved to the end by ModifyAsync");

        async Task<DateTimeOffset?> CommitAsync()
        {
            await Store.In("p").BeginUnitOfWork().Replace(moved, etag).CommitAsync();
            return null;
        }
    }

    [StorageFact]
    [Trait("Rule", "N-13")]
    [Trait("Rule", "N-1")]
    public async Task A_change_of_other_properties_keeps_the_place_and_deleting_and_adding_again_takes_the_new_time()
    {
        await AddAsync(("p/1", Old.AddDays(1)), ("p/2", Old.AddDays(2)));
        await Store.In("p").ModifyAsync("2", e => e with { Text = "changed" });
        await AssertOrderAsync(["p/2", "p/1"], "Text changed");

        await Store.In("p").DeleteAsync("2");
        await Store.AddAsync(Create("p/2", Old));
        await AssertOrderAsync(["p/1", "p/2"], "p/2 deleted and added again with an older time");
    }

    // N-14

    [StorageFact]
    [Trait("Rule", "N-14")]
    [Trait("Rule", "N-9")]
    public async Task A_null_time_has_AddedAt_null_and_comes_after_all_others_in_key_order()
    {
        await AddAsync(("p/z", null), ("p/1", Old.AddDays(1)), ("q/a", null), ("p/b", null), ("q/2", Old));

        var added = (await Store.In("p").GetAsync("z"))!;
        Check.Null(added.AddedAt, "AddedAt of a record without a time.");
        await AssertOrderAsync(["p/1", "q/2", "p/b", "p/z", "q/a"], "Three without a time");

        await Store.In("p").ModifyAsync("z", e => e with { OccurredAt = Old.AddDays(2) });
        await Store.In("p").ModifyAsync("1", e => e with { OccurredAt = null });
        await AssertOrderAsync(["p/z", "q/2", "p/1", "p/b", "q/a"], "One got a time, another lost it");
    }

    // M-9

    public static TheoryData<string> WrongDeclarations => ["string", "int", "DateOnly", "ignored", "not a property", "twice"];

    [StorageTheory, MemberData(nameof(WrongDeclarations))]
    [Trait("Rule", "M-9")]
    [Trait("Rule", "N-11")]
    public void A_property_that_is_no_stored_date_is_an_invalid_declaration(string what)
    {
        var services = new ServiceCollection().AddSentinelStorage();
        Action<StoreBuilder<Dated>> declare = what switch
        {
            "string" => s => s.TrackAddedAt(d => d.Text),
            "int" => s => s.TrackAddedAt(d => d.Number),
            "DateOnly" => s => s.TrackAddedAt(d => d.Day),
            "ignored" => s => s.Ignore(d => d.At).TrackAddedAt(d => d.At),
            "not a property" => s => s.TrackAddedAt(d => d.At.AddDays(1)),
            _ => s => s.TrackAddedAt(d => d.At).TrackAddedAt(d => d.Other),
        };

        var exception = Check.Throws<StoreConfigurationException>(() => services.AddStore<Dated>(Table, s => declare(s.Partition(d => d.P).Key(d => d.K))), $"TrackAddedAt on {what}.");
        Check.Contains("Dated", exception.Message, "The message names the type.");
    }

    [StorageFact]
    [Trait("Rule", "M-9")]
    [Trait("Rule", "N-3")]
    [Trait("Rule", "N-5")]
    public async Task Without_acrossPartitions_only_partitions_are_ordered_and_Explain_reports_newest()
    {
        var host = Host<Occurrence>(Occurrence.DeclareInPartitions);
        var store = host.Store<Occurrence>();
        await store.AddAsync(Create("p/1", Old.AddDays(1)));
        await store.AddAsync(Create("p/2", Old));

        Check.Sequence(["1", "2"], (await store.In("p").LatestAsync(5)).Items.Select(e => e.Value.Id), "Within the partition.");
        Check.Throws<InvalidOperationException>(() => store.QueryAllPartitions().NewestFirst(), "N-3: across partitions needs acrossPartitions.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), store.In("p").Query().NewestFirst().Explain(), "N-5.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), Store.QueryAllPartitions().NewestFirst().Explain(), "N-5 across partitions.");
    }

    // N-9, G-5

    [StorageFact]
    [Trait("Rule", "N-9")]
    [Trait("Rule", "N-14")]
    [Trait("Rule", "G-5")]
    public async Task Records_from_before_are_found_last_after_ReindexAsync_and_take_their_time_when_written_again()
    {
        var before = Host<Occurrence>(Occurrence.DeclareUntracked).Store<Occurrence>();
        await before.AddAsync(Create("p/old", Old.AddDays(-5)));
        await before.AddAsync(Create("q/old", Old.AddDays(9)));
        await Store.AddAsync(Create("p/new", Old));

        Check.Equal(3, await ReindexAsync(), "ReindexAsync counts every record.");
        await AssertOrderAsync(["p/new", "p/old", "q/old"], "After ReindexAsync the records from before come last, in key order", addedAtIsTheProperty: false);
        Check.Null((await Store.In("q").GetAsync("old"))!.AddedAt, "AddedAt stays null until the record is written again.");

        await Store.In("q").ModifyAsync("old", e => e);
        await AssertOrderAsync(["q/old", "p/new", "p/old"], "q/old written again: its time counts", addedAtIsTheProperty: false);
        Check.Equal(3, await ReindexAsync(), "Running ReindexAsync again changes nothing.");
        await AssertOrderAsync(["q/old", "p/new", "p/old"], "After the second ReindexAsync", addedAtIsTheProperty: false);
    }

    private async Task<int> ReindexAsync()
    {
        var count = 0;
        var migrations = Env.NewTable();
        await using var host = new TestHost(Env, Time, s =>
        {
            s.AddStore<Occurrence>(Table, Occurrence.Declare);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async context => count += await context.ReindexAsync<Occurrence>()));
            s.AddMigration<FirstMigration>();
        }, o => o.MigrationsTable = migrations);
        await host.MigrateAsync();
        return count;
    }
}

public sealed record Dated(string P, string K, DateTimeOffset At, DateTimeOffset Other, string? Text, int Number, DateOnly Day);

public sealed class AddedAtPropertyTests_Fake() : AddedAtPropertyTests(new FakeEnvironment());

[Trait("Category", "Azurite")]
public sealed class AddedAtPropertyTests_Azurite() : AddedAtPropertyTests(new AzuriteEnvironment());
