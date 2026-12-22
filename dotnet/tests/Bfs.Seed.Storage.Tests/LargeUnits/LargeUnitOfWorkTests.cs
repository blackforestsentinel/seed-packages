using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC U-8 to U-20: units of work beyond one batch, through the public API, on every backend.</summary>
[Trait("Area", "LargeUnits")]
public abstract class LargeUnitOfWorkTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static void Members(StoreBuilder<Member> store)
    {
        Member.Declare(store);
        store.LargeUnitsOfWork();
    }

    private static Member Person(int number, string team = "t") => new(team, $"m{number:000}")
    {
        City = number % 2 == 0 ? "Ulm" : "Bonn",
        Score = number,
        Email = $"m{number}@example.org",
        Badge = $"b{number}",
        Passport = number % 25 == 0 ? $"P{number}" : null,
    };

    private async Task<(TableRow? Gate, TableRow? Journal, int Others)> ProtocolAsync(string partition)
    {
        var rows = await RawRowsAsync();
        return (
            rows.SingleOrDefault(r => r.PartitionKey == partition && r.RowKey == "~wg"),
            rows.SingleOrDefault(r => r.PartitionKey == partition && r.RowKey == "~wj"),
            rows.Count(r => r.PartitionKey == "~w"));
    }

    [StorageFact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "U-11")]
    public async Task A_unit_of_150_records_with_every_kind_of_index_commits_as_a_whole()
    {
        var host = Host<Member>(Members);
        var store = host.Store<Member>();
        var unit = store.In("t").BeginUnitOfWork();
        for (var i = 0; i < 150; i++)
            unit.Add(Person(i));

        await unit.CommitAsync();

        var all = await store.In("t").Query().ToListAsync();
        Check.Sequence(Enumerable.Range(0, 150).Select(i => $"m{i:000}"), all.Select(m => m.Value.Id), "All records of the unit.");
        Check.Equal(75, await store.In("t").Query().Where(m => m.City == "Ulm").CountAsync(), "Index on City.");
        Check.Sequence(["m149", "m148", "m147"], (await store.In("t").Query().OrderByDescending(m => m.Score).ToListAsync()).Take(3).Select(m => m.Value.Id), "Descending index on Score.");
        Check.Equal("m077", (await store.In("t").FindByUniqueAsync("Email", " M77@Example.org "))?.Value.Id, "Unique index with normalization.");
        Check.Equal("m125", (await store.FindByUniqueAsync("Passport", "P125"))?.Value.Id, "Unique index across partitions.");

        // U-20: afterwards the partition holds gate and journal, and nothing else of the unit is left.
        var (gate, journal, markers) = await ProtocolAsync("t");
        Check.NotNull(gate, "The gate row is back.");
        Check.Equal("idle", Check.NotNull(journal, "The journal row.").Columns["State"], "State of the journal.");
        Check.Equal(1L, journal!.Columns["Gen"], "Units committed in the partition.");
        Check.Equal(0, markers, "Markers of units under way.");
        Check.Equal(0, await host.Services.GetRequiredService<IUnitRecovery>().RecoverAsync(), "U-19: nothing to recover.");
    }

    [StorageFact]
    [Trait("Rule", "U-10")]
    [Trait("Rule", "U-6")]
    public async Task Changes_of_every_kind_mix_and_a_conflict_in_a_later_batch_leaves_nothing_of_the_unit()
    {
        var host = Host<Member>(Members);
        var store = host.Store<Member>();
        var first = store.In("t").BeginUnitOfWork();
        for (var i = 0; i < 120; i++)
            first.Add(Person(i));
        await first.CommitAsync();
        var before = (await store.In("t").Query().ToListAsync()).ToDictionary(m => m.Value.Id);
        await store.AddAsync(Person(500) with { Badge = "taken", Passport = "taken" });

        // 0..39 change city and hand their badge on to the next one (a ring), 40..79 are deleted, 200..239 are new with their badges.
        IUnitOfWork Changes()
        {
            var unit = store.In("t").BeginUnitOfWork();
            for (var i = 0; i < 40; i++)
                unit.Replace(before[$"m{i:000}"].Value with { City = "Kiel", Badge = $"b{(i + 1) % 40}" }, before[$"m{i:000}"].ETag);
            for (var i = 40; i < 80; i++)
                unit.Delete<Member>($"m{i:000}", i % 2 == 0 ? before[$"m{i:000}"].ETag : null);
            for (var i = 200; i < 240; i++)
                unit.Upsert(Person(i) with { Badge = $"b{i - 160}", Passport = i == 200 ? "P200" : null });
            return unit;
        }

        // The last operation of the unit conflicts: with a unique value in the partition, with one across partitions, with a key.
        var slot = await Check.ThrowsAsync<UniqueConstraintException>(() => Changes().Add(Person(900) with { Badge = "taken" }).CommitAsync(), "A badge that is taken.");
        Check.Equal("Badge", slot.IndexName, "Index of the conflict.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => Changes().Add(Person(900) with { Passport = "taken" }).CommitAsync(), "A passport that is taken.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => Changes().Add(Person(500)).CommitAsync(), "A key that exists.");
        await Check.ThrowsAsync<ConcurrencyException>(() => Changes().Delete<Member>("m100", before["m000"].ETag).CommitAsync(), "A stale ETag.");

        var untouched = await store.In("t").Query().ToListAsync();
        Check.Equal(121, untouched.Count, "Records after four failed units.");
        Check.Equal(0, untouched.Count(m => m.Value.City == "Kiel"), "Changes of the failed units.");
        Check.Sequence(before.Values.Select(m => m.ETag), untouched.Where(m => m.Value.Id != "m500").Select(m => m.ETag), "ETags after four failed units.");
        Check.Null(await store.FindByUniqueAsync("Passport", "P200"), "A value across partitions that a failed unit wanted.");
        Check.Equal("m050", (await store.FindByUniqueAsync("Passport", "P50"))?.Value.Id, "A value across partitions of a record that a failed unit wanted to delete.");

        await Changes().CommitAsync();

        var after = (await store.In("t").Query().ToListAsync()).ToDictionary(m => m.Value.Id, m => m.Value);
        Check.Equal(121, after.Count, "Records after the unit.");
        Check.Equal(40, after.Values.Count(m => m.City == "Kiel"), "Replaced records.");
        Check.Equal("m039", (await store.In("t").FindByUniqueAsync("Badge", "b0"))?.Value.Id, "A badge that went round the ring.");
        Check.Equal("m210", (await store.In("t").FindByUniqueAsync("Badge", "b50"))?.Value.Id, "A badge of a deleted record that a new one took.");
        Check.Equal("m200", (await store.FindByUniqueAsync("Passport", "P200"))?.Value.Id, "A passport of a new record.");

        // I-10: the passport of a deleted record is free for the next write (not within the same unit, as for any unit of work).
        Check.Null(await store.FindByUniqueAsync("Passport", "P50"), "The passport of a deleted record.");
        await store.AddAsync(Person(300) with { Passport = "P50" });
        Check.Null(await store.In("t").FindByUniqueAsync("Email", "m41@example.org"), "Unique value of a deleted record.");
        Check.Equal(40, await store.In("t").Query().Where(m => m.City == "Kiel").CountAsync(), "Index on City after the unit.");
        Check.Equal("idle", (await ProtocolAsync("t")).Journal!.Columns["State"], "State of the journal.");
    }

    [StorageFact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "M-1")]
    public async Task Values_of_every_type_keep_their_value_and_type_on_the_way_through_the_journal()
    {
        var host = Host<Item>(s =>
        {
            Item.DeclareWithIndexes(s);
            s.LargeUnitsOfWork();
        });
        var store = host.Store<Item>();
        var items = Enumerable.Range(0, 130).Select(i => new Item
        {
            Group = "g",
            Id = $"i{i:000}",
            Name = i % 3 == 0 ? null : $"Näme \"{i}\" \\ 😀 \u0001\n",
            Number = i == 0 ? int.MinValue : i == 1 ? int.MaxValue : -i,
            Score = i % 4 == 0 ? null : i,
            Size = i == 0 ? long.MinValue : i == 1 ? long.MaxValue : 5_000_000_000L + i,
            Weight = i == 0 ? double.Epsilon : i == 1 ? double.MaxValue : i == 2 ? -0.1 : i / 3.0,
            Price = i == 0 ? decimal.MaxValue : i == 1 ? decimal.MinValue : i + 0.0000000000000000000000000001m,
            Active = i % 2 == 0,
            Reference = new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
            Created = new DateTime(2026, 3, 1, 4, 5, 6, DateTimeKind.Utc).AddTicks(i),
            Due = new DateTimeOffset(2026, 3, 1, 4, 5, 6, TimeSpan.Zero).AddTicks(i * 7),
            Finished = i % 5 == 0 ? null : new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i),
            Day = new DateOnly(2000, 1, 1).AddDays(i),
            Status = i % 2 == 0 ? Status.Open : Status.Closed,
            Previous = i % 3 == 0 ? null : Status.Closed,
        }).ToList();

        var unit = store.In("g").BeginUnitOfWork();
        foreach (var item in items)
            unit.Add(item);
        await unit.CommitAsync();

        // The same records written one by one, in another partition: both ways store the same.
        foreach (var item in items.Take(12))
            await store.AddAsync(item with { Group = "single" });
        Check.Sequence(items, (await store.In("g").Query().ToListAsync()).Select(i => i.Value), "Records as read back.");
        var rows = await RawRowsAsync();
        foreach (var single in rows.Where(r => r.PartitionKey == "single" && !r.RowKey.StartsWith('~')))
        {
            var large = rows.Single(r => r.PartitionKey == "g" && r.RowKey == single.RowKey);
            Check.Sequence(
                single.Columns.OrderBy(c => c.Key).Select(c => $"{c.Key}: {c.Value.GetType().Name} {(c.Value is string text && text == "single" ? "g" : c.Value)}"),
                large.Columns.OrderBy(c => c.Key).Select(c => $"{c.Key}: {c.Value.GetType().Name} {c.Value}"),
                $"Columns of {single.RowKey} written by a large unit and by a single write.");
        }

        Check.Equal(65, await store.In("g").Query().Where(i => i.Status == Status.Open).CountAsync(), "Index on an enum.");
        Check.Sequence(["i129", "i127"], (await store.In("g").Query().OrderByDescending(i => i.Score).ToListAsync()).Take(2).Select(i => i.Value.Id), "Descending index on a number.");
    }

    [StorageFact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "K-2")]
    [Trait("Rule", "M-6")]
    public async Task Any_key_and_values_of_any_size_work_in_a_large_unit()
    {
        var host = Host<Member>(Members);
        var store = host.Store<Member>();
        var team = "Tëam /\\#?%'|~ 😀\n";
        var unit = store.In(team).BeginUnitOfWork();
        for (var i = 0; i < 110; i++)
            unit.Add(new Member(team, $"k/{i}\\#?%'|~ ä😀") { Badge = $"b {i}/'", City = "Mü/n'chen", Biography = i < 4 ? new string((char)('a' + i), 70_000) : null });
        await unit.CommitAsync();

        var all = await store.In(team).Query().ToListAsync();
        Check.Equal(110, all.Count, "Records.");
        Check.Equal(4, all.Count(m => m.Value.Biography?.Length == 70_000), "Values that went to blobs.");
        Check.Equal("k/7\\#?%'|~ ä😀", (await store.In(team).FindByUniqueAsync("Badge", "b 7/'"))?.Value.Id, "Unique lookup.");
        Check.Equal(110, await store.In(team).Query().Where(m => m.City == "Mü/n'chen").CountAsync(), "Index lookup.");

        var change = store.In(team).BeginUnitOfWork();
        foreach (var member in all)
            change.Delete<Member>(member.Value.Id, member.ETag);
        await change.CommitAsync();
        Check.Equal(0, (await store.In(team).Query().ToListAsync()).Count, "Records after all were deleted.");
        Check.Equal(0, (await RawRowsAsync()).Count(r => !r.RowKey.StartsWith("~w")), "Rows left besides gate and journal.");
    }

    [StorageFact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "U-20")]
    public async Task A_table_with_data_from_before_the_declaration_takes_large_units_without_a_migration()
    {
        var old = Host<Member>(Member.Declare);
        for (var i = 0; i < 5; i++)
            await old.Store<Member>().AddAsync(Person(i));
        await old.Store<Member>().AddAsync(Person(1, "other"));
        Check.Equal(0, (await RawRowsAsync()).Count(r => r.RowKey.StartsWith("~w")), "Rows of the protocol before the declaration.");

        var host = Host<Member>(Members);
        var store = host.Store<Member>();
        Check.Equal(5, (await store.In("t").Query().ToListAsync()).Count, "Reads before the first write.");
        var existing = await store.In("t").GetAsync("m003");
        var unit = store.In("t").BeginUnitOfWork().Replace(existing!.Value with { City = "Kiel" }, existing.ETag);
        for (var i = 5; i < 130; i++)
            unit.Add(Person(i));
        await unit.CommitAsync();
        await store.In("other").ModifyAsync("m001", m => m with { City = "Kiel" });

        Check.Equal(130, (await store.In("t").Query().ToListAsync()).Count, "Records after the unit.");
        Check.Equal(2, (await store.QueryAllPartitions().Where(m => m.City == "Kiel").AllowScan().ToListAsync()).Count, "Records changed after the declaration.");
        var rows = await RawRowsAsync();
        Check.Sequence(["other|~wg", "other|~wj", "t|~wg", "t|~wj"], rows.Where(r => r.RowKey.StartsWith("~w")).Select(r => $"{r.PartitionKey}|{r.RowKey}").Order(StringComparer.Ordinal), "U-20: gate and journal of the partitions written since.");
    }

    [StorageFact]
    [Trait("Rule", "U-15")]
    public async Task Another_instance_that_knew_the_partition_before_sees_every_unit_as_a_whole()
    {
        var (writer, reader) = (Host<Member>(Members), Host<Member>(Members));
        await writer.Store<Member>().AddAsync(Person(0));
        Check.Equal(1, (await reader.Store<Member>().In("t").Query().ToListAsync()).Count, "Before the units.");

        for (var round = 1; round <= 3; round++)
        {
            var unit = writer.Store<Member>().In("t").BeginUnitOfWork();
            for (var i = 0; i < 110; i++)
                unit.Upsert(Person(i) with { Visits = round });
            await unit.CommitAsync();

            var seen = await reader.Store<Member>().In("t").Query().ToListAsync();
            Check.Sequence([$"{round} x 110"], seen.GroupBy(m => m.Value.Visits).Select(g => $"{g.Key} x {g.Count()}"), $"What the other instance reads after unit {round}.");
            Check.Equal(round, (await reader.Store<Member>().In("t").GetAsync("m109"))?.Value.Visits, $"A point read after unit {round}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "U-12")]
    [Trait("Rule", "U-9")]
    public async Task The_limits_are_checked_before_anything_is_written()
    {
        var host = Host(s => s.AddStore<Note>(Table, n =>
        {
            Note.Declare(n);
            n.LargeUnitsOfWork();
        }));
        var store = host.Store<Note>();
        var unit = store.In("f").BeginUnitOfWork();
        for (var i = 0; i < 5001; i++)
            unit.Add(new Note("f", $"n{i}"));

        var failure = await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => unit.CommitAsync(), "5,001 operations.");
        Check.Equal(5001, failure.OperationCount, "Operations counted.");
        Check.Equal(0, (await RawRowsAsync()).Count(r => !r.RowKey.StartsWith("~w")), "Rows written.");

        // 98 operations are one batch, 99 go through the journal; both arrive.
        foreach (var count in new[] { 98, 99 })
        {
            var fits = store.In($"p{count}").BeginUnitOfWork();
            for (var i = 0; i < count; i++)
                fits.Add(new Note($"p{count}", $"n{i}"));
            await fits.CommitAsync();
            Check.Equal(count, await store.In($"p{count}").Query().CountAsync(), $"Records of a unit of {count}.");
        }

        var rows = await RawRowsAsync();
        Check.Equal(0L, rows.Single(r => r.PartitionKey == "p98" && r.RowKey == "~wj").Columns["Gen"], "Large units in the partition of 98.");
        Check.Equal(1L, rows.Single(r => r.PartitionKey == "p99" && r.RowKey == "~wj").Columns["Gen"], "Large units in the partition of 99.");
    }
}

public sealed class LargeUnitOfWorkTests_Fake() : LargeUnitOfWorkTests(new FakeEnvironment());

public sealed class LargeUnitOfWorkTests_FakeWithShortPages() : LargeUnitOfWorkTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class LargeUnitOfWorkTests_Azurite() : LargeUnitOfWorkTests(new AzuriteEnvironment());

/// <summary>SPEC T-2: large units of work on the in-memory account.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class LargeUnitOfWorkTests_InMemory() : LargeUnitOfWorkTests(new InMemoryEnvironment());
