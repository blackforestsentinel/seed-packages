using Bfs.Seed.Storage.Tests.IndexesQueries;
using Bfs.Seed.Storage.Tests.KeysTables;
using Bfs.Seed.Storage.Tests.SequencesExpiry;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A record with raw keys in the partitions of one tenant, for a table that other code uses too.</summary>
public sealed record TenantRow(string TenantId, string Id)
{
    public string? Name { get; init; }

    public string? Mail { get; init; }

    public static void Declare(StoreBuilder<TenantRow> store) => store.RawKeys()
        .PartitionFormat("tenant:{0}", x => x.TenantId).Key(x => x.Id)
        .Index(x => x.Name).UniqueIndex(x => x.Mail)
        .ConfineToPartitions().LargeUnitsOfWork();
}

/// <summary>SPEC U-8 to U-20 together with what other sections add to a write: large units of work keep every rule of a small one.</summary>
[Trait("Area", "LargeUnits")]
public sealed class LargeUnitFeatureTests() : FakeStorageTest
{
    private static readonly IndexOptions Global = new() { Scope = IndexScope.Global };

    private static bool CommitsJournal(BackendCall call) =>
        call.Kind == CallKind.Execute && call.Operations.Any(o => o.RowKey == "~wj" && o.Columns?.GetValueOrDefault("State") is "committed" && o.Columns.GetValueOrDefault("Next") is 0 or 0L);

    private static void Tickets(StoreBuilder<Ticket> store) => Ticket.Plain(store)
        .Index(x => x.Assignee, Global)
        .Index(x => new { x.Status, x.Priority })
        .IndexEach(x => x.Tags)
        .IndexEach(x => x.Sprints, Global)
        .UniqueIndex(x => new { x.Assignee, x.Due })
        .LargeUnitsOfWork();

    private static Ticket NewTicket(int number, int round = 0) => new("p", $"t{number:000}")
    {
        Assignee = $"a{(number + round) % 7}",
        Status = (number + round) % 2 == 0 ? "open" : "done",
        Priority = number % 3,
        Due = new DateOnly(2026, 1, 1).AddDays(number),
        Tags = [$"g{number % 5}", round == 0 ? "first" : "second"],
        Sprints = [number % 4, 10 + round],
    };

    private async Task<int> RowsAsync(Func<TableRow, bool> match) => (await RawRowsAsync()).Count(match);

    [Fact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "I-23")]
    [Trait("Rule", "I-25")]
    public async Task Indexes_over_elements_several_properties_and_across_partitions_follow_a_large_unit()
    {
        var host = Host<Ticket>(Tickets);
        var store = host.Store<Ticket>();
        await store.AddAsync(new Ticket("other", "x") { Assignee = "a1", Sprints = [10] });
        var first = store.In("p").BeginUnitOfWork();
        for (var i = 0; i < 120; i++)
            first.Add(NewTicket(i));
        await first.CommitAsync();

        Check.Equal(120, await store.In("p").Query().Where(x => x.Tags!.Contains("first")).CountAsync(), "IndexEach in the partition.");
        Check.Equal(24, await store.In("p").Query().Where(x => x.Tags!.Contains("g3")).CountAsync(), "IndexEach in the partition, one of five values.");
        Check.Equal(20, await store.In("p").Query().Where(x => x.Status == "open" && x.Priority == 0).CountAsync(), "An index over two properties.");
        Check.Equal(121, await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(10)).CountAsync(), "IndexEach across partitions.");
        Check.Equal(18, await store.QueryAllPartitions().Where(x => x.Assignee == "a1").CountAsync(), "An index across partitions: 17 of the unit and one of another partition.");
        var globalRows = await RowsAsync(r => r.PartitionKey.StartsWith("~i", StringComparison.Ordinal));

        // Every record changes its values in every index, and ten go.
        var stored = (await store.In("p").Query().ToListAsync()).ToDictionary(t => t.Value.Id);
        var second = store.In("p").BeginUnitOfWork();
        for (var i = 0; i < 110; i++)
            second.Replace(NewTicket(i, round: 1), stored[$"t{i:000}"].ETag);
        for (var i = 110; i < 120; i++)
            second.Delete<Ticket>($"t{i:000}");
        await second.CommitAsync();

        Check.Equal(0, await store.In("p").Query().Where(x => x.Tags!.Contains("first")).CountAsync(), "No record has the old element any more.");
        Check.Equal(110, await store.In("p").Query().Where(x => x.Tags!.Contains("second")).CountAsync(), "All have the new one.");
        Check.Equal(1, await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(10)).CountAsync(), "Across partitions only the other partition has the old element.");
        Check.Equal(110, await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(11)).CountAsync(), "The new element across partitions.");
        Check.Sequence(
            Enumerable.Range(0, 110).Where(i => (i + 1) % 7 == 1).Select(i => $"t{i:000}").Append("x").Order(StringComparer.Ordinal),
            (await store.QueryAllPartitions().Where(x => x.Assignee == "a1").ToListAsync()).Select(t => t.Value.Id).Order(StringComparer.Ordinal),
            "The index across partitions after the change.");
        Check.Equal(
            globalRows - 20 - 10,
            await RowsAsync(r => r.PartitionKey.StartsWith("~i", StringComparison.Ordinal)),
            "I-26: the rows of the old values are gone: two per deleted record, and the element 'sprint' rows of the changed ones are replaced one for one.");

        // The unique index over two properties holds in a large unit too.
        var clash = store.In("p").BeginUnitOfWork();
        for (var i = 200; i < 320; i++)
            clash.Add(NewTicket(i) with { Due = new DateOnly(2030, 1, 1).AddDays(i) });
        clash.Add(new Ticket("p", "dup") { Assignee = "a1", Due = new DateOnly(2026, 1, 1) });
        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => clash.CommitAsync(), "t000 has this assignee and day.");
        Check.Equal("Assignee_Due", exception.IndexName, "The index that rejects the unit.");
        Check.Equal(110, await store.In("p").Query().CountAsync(), "U-6: nothing of the rejected unit is there.");
    }

    [Fact]
    [Trait("Rule", "U-10")]
    [Trait("Rule", "E-3")]
    [Trait("Rule", "E-5")]
    public async Task Expired_records_make_way_for_a_large_unit_and_its_records_expire()
    {
        var host = Host<Session>(s =>
        {
            Session.Declare(s);
            s.LargeUnitsOfWork();
        });
        var store = host.Store<Session>();
        var hour = TimeSpan.FromHours(1);
        await store.AddAsync(new Session("u", "s000", Time.GetUtcNow() + hour) { Token = "tok0", Slot = "slot0", Tag = "old" });
        await store.AddAsync(new Session("u", "old", Time.GetUtcNow() + hour) { Token = "tok7", Slot = "slot7", Tag = "old" });
        Time.Advance(2 * hour);

        // The key of one expired record and the unique values of both are taken again.
        var unit = store.In("u").BeginUnitOfWork();
        for (var i = 0; i < 120; i++)
            unit.Add(new Session("u", $"s{i:000}", Time.GetUtcNow() + hour) { Token = $"tok{i}", Slot = $"slot{i}", Tag = "new" });
        await unit.CommitAsync();

        Check.Equal(120, await store.In("u").Query().CountAsync(), "The records of the unit.");
        Check.Equal(120, await store.In("u").Query().Where(s => s.Tag == "new").CountAsync(), "By index: the expired records left no row.");
        Check.Equal("s007", (await store.FindByUniqueAsync("Token", "tok7"))?.Value.Id, "The value across partitions of the expired record belongs to the new one.");
        Check.Equal("s000", (await store.In("u").FindByUniqueAsync("Slot", "slot0"))?.Value.Id, "The value in the partition too.");
        Check.Equal(120, (await store.In("u").LatestAsync(200)).Items.Count, "N-1: newest first knows them all.");

        Time.Advance(2 * hour);
        Check.Equal(0, await store.In("u").Query().CountAsync(), "E-1: after their time none is visible.");
        Check.Equal(120, await host.Services.GetRequiredService<IExpiredRecords>().PurgeAsync(), "E-5: the purge finds the records of a large unit by their expiry rows.");
        Check.Sequence(
            ["u/~wg", "u/~wj"],
            (await RawRowsAsync()).Select(r => $"{r.PartitionKey}/{r.RowKey}"),
            "Only gate and journal are left: no record, index row, claim, newest-first row or expiry row.");
    }

    [Fact]
    [Trait("Rule", "U-17")]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "K-10")]
    public async Task A_confined_store_with_raw_keys_keeps_its_protocol_rows_in_its_partitions()
    {
        await WriteRawAsync("a-first", "u-1", ("Name", "foreign before"));
        await WriteRawAsync("tenant;", "u-7", ("Name", "foreign behind the tenants"));
        await WriteRawAsync("zz", "~wj", ("State", "locked"), ("Gen", 4L), ("Unit", "ffff"), ("At", Time.GetUtcNow()));
        await WriteRawAsync("~w", "ffff", ("P", "zz"), ("At", Time.GetUtcNow()));
        var foreign = await ForeignAsync();
        var host = Host<TenantRow>(TenantRow.Declare);
        var store = host.Store<TenantRow>();
        Time.Advance(TimeSpan.FromHours(1));

        var unit = store.In("t1").BeginUnitOfWork();
        for (var i = 0; i < 150; i++)
            unit.Add(new TenantRow("t1", $"k {i:000}|a") { Name = $"n{i % 3}", Mail = $"{i}@example.org" });
        await unit.CommitAsync();
        await store.AddAsync(new TenantRow("t2", "single") { Name = "n0", Mail = "0@example.org" });

        Check.Equal(150, await store.In("t1").Query().CountAsync(), "The records of the unit.");
        Check.Equal(51, await store.QueryAllPartitions().Where(x => x.Name == "n0").AllowScan().CountAsync(), "Q-21: a scan of the partitions of the store sees no protocol row.");
        Check.Equal("k 149|a", (await store.In("t1").FindByUniqueAsync("Mail", "149@example.org"))?.Value.Id, "A unique value of the unit.");
        Assert.All(await RawRowsAsync(), row => Assert.True(
            row.PartitionKey == "tenant:t1" || row.PartitionKey == "tenant:t2" || foreign.Contains(Describe(row)),
            $"K-10: a row outside the partitions of the store that was not there before: {Describe(row)}"));
        Check.Sequence(
            ["tenant:t1/~wg", "tenant:t1/~wj", "tenant:t2/~wg", "tenant:t2/~wj"],
            (await RawRowsAsync()).Where(r => r.RowKey.StartsWith("~w", StringComparison.Ordinal) && r.PartitionKey.StartsWith("tenant:", StringComparison.Ordinal)).Select(r => $"{r.PartitionKey}/{r.RowKey}"),
            "U-17: gate and journal of the partitions the store wrote to.");

        Check.Equal(0, await host.Services.GetRequiredService<IUnitRecovery>().RecoverAsync(), "U-19: nothing of this store is left to recover.");
        Check.Sequence(foreign, await ForeignAsync(), "K-10: the unit of other code in a partition outside the confinement is not recovered, taken over or cleaned up.");

        await Check.ThrowsAsync<ArgumentException>(() => store.In("t1").GetAsync("~wg"), "K-7: no raw key can be the gate.");
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new TenantRow("t1", "~wj")), "K-7: no raw key can be the journal.");
    }

    private async Task<List<string>> ForeignAsync() =>
        [.. (await RawRowsAsync()).Where(r => !r.PartitionKey.StartsWith("tenant:", StringComparison.Ordinal)).Select(Describe)];

    private static string Describe(TableRow row) =>
        $"{row.PartitionKey}/{row.RowKey} {row.ETag} {string.Join(",", row.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}";

    [Fact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "N-11")]
    [Trait("Rule", "N-13")]
    public async Task Newest_first_by_a_property_follows_a_large_unit_also_when_the_time_moves()
    {
        var host = Host<Occurrence>(s =>
        {
            Occurrence.Declare(s);
            s.LargeUnitsOfWork();
        });
        var store = host.Store<Occurrence>();
        var origin = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await store.AddAsync(new Occurrence("other", "x", origin.AddMinutes(60.5)));
        var unit = store.In("s").BeginUnitOfWork();
        for (var i = 0; i < 120; i++)
            unit.Add(new Occurrence("s", $"e{i:000}", origin.AddMinutes(i)) { Slug = $"slug{i}" });
        await unit.CommitAsync();

        Check.Sequence(
            Enumerable.Range(0, 120).Reverse().Select(i => $"e{i:000}"),
            (await store.In("s").LatestAsync(200)).Items.Select(e => e.Value.Id), "N-11: in the partition by the property, newest first.");
        var across = (await store.LatestAsync(200)).Items.Select(e => e.Value.Id).ToList();
        Check.Equal((121, "e061", "x", "e060"), (across.Count, across[58], across[59], across[60]), "Across partitions the record of the other partition lies between.");

        // N-13: every second record moves a year ahead, in reverse order.
        var stored = (await store.In("s").Query().ToListAsync()).ToDictionary(e => e.Value.Id);
        var move = store.In("s").BeginUnitOfWork();
        for (var i = 0; i < 120; i += 2)
            move.Replace(stored[$"e{i:000}"].Value with { OccurredAt = origin.AddYears(1).AddMinutes(-i) }, stored[$"e{i:000}"].ETag);
        for (var i = 1; i < 120; i += 2)
            move.Replace(stored[$"e{i:000}"].Value with { Text = "stays" }, stored[$"e{i:000}"].ETag);
        await move.CommitAsync();

        var expected = Enumerable.Range(0, 60).Select(i => $"e{2 * i:000}").Concat(Enumerable.Range(0, 60).Select(i => $"e{119 - (2 * i):000}")).ToList();
        Check.Sequence(expected, (await store.In("s").LatestAsync(200)).Items.Select(e => e.Value.Id), "N-13: moved records come first, the others keep their place.");
        var pages = new List<string>();
        string? cursor = null;
        do
        {
            var page = await store.LatestAsync(50, cursor);
            pages.AddRange(page.Items.Select(e => e.Value.Id));
            cursor = page.Cursor;
        }
        while (cursor is not null);
        Check.Sequence(
            expected.Take(90).Append("x").Concat(expected.Skip(90)),
            pages, "Across partitions every record once, at its new place.");
    }

    [Fact]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "Q-17")]
    public async Task A_numbered_page_shows_a_committed_unit_as_a_whole()
    {
        var writer = Host<Note>(s =>
        {
            Note.Declare(s);
            s.LargeUnitsOfWork();
        });
        var reader = Host<Note>(s =>
        {
            Note.Declare(s);
            s.LargeUnitsOfWork();
        });
        await writer.Store<Note>().AddAsync(new Note("f", "a"));
        Check.Equal((long?)1, (await reader.Store<Note>().In("f").Query().PageAtAsync(1, 10)).TotalCount, "Before the unit; the reader knows the partition.");

        // The writer dies right after the commit: nothing of the unit is applied.
        var unit = writer.Store<Note>().In("f").BeginUnitOfWork();
        for (var i = 0; i < 150; i++)
            unit.Add(new Note("f", $"n{i:000}", Count: i));
        writer.Fake.CrashAfter(CommitsJournal);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), "The crash.");
        Check.Equal(1, await RowsAsync(r => r.PartitionKey == "f" && !r.RowKey.StartsWith('~')), "Nothing of the unit is applied yet.");

        var page = await reader.Store<Note>().In("f").Query().PageAtAsync(2, 50);

        Check.Equal((long?)151, page.TotalCount, "U-15: the count covers the whole unit.");
        Check.Sequence(Enumerable.Range(49, 50).Select(i => $"n{i:000}"), page.Items.Select(n => n.Value.Id), "U-15: the page comes from the whole unit.");
    }

    [Fact]
    [Trait("Rule", "U-13")]
    [Trait("Rule", "S-1")]
    public async Task The_journal_lies_in_the_renamed_container_and_table()
    {
        static void Configure(SentinelStorageOptions options)
        {
            options.NamePrefix = "dev";
            options.NameSuffix = "x";
            options.NameScope = NameScope.All;
        }

        static void Declare(StoreBuilder<Note> store)
        {
            Note.Declare(store);
            store.LargeUnitsOfWork();
        }

        var writer = Host<Note>(Declare, Configure);
        var unit = writer.Store<Note>().In("f").BeginUnitOfWork();
        for (var i = 0; i < 150; i++)
            unit.Add(new Note("f", $"n{i:000}"));
        writer.Fake.CrashAfter(CommitsJournal);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), "The crash.");

        var table = $"dev{Table}x";
        var blob = Assert.Single(Storage.BlobNames);
        Assert.True(blob.StartsWith($"dev{Env.OverflowContainer}x/unit-", StringComparison.Ordinal), $"S-1: the journal blob lies in the renamed overflow container, it is {blob}.");
        Check.Sequence([table], Storage.TableNames, "S-1: marker, gate and journal lie in the renamed table.");
        Check.Sequence(["f/~wj", "~w/" + blob[(blob.IndexOf("unit-", StringComparison.Ordinal) + 5)..]], Storage.Rows(table).Select(r => $"{r.PartitionKey}/{r.RowKey}"), "The rows of a unit that is committed and not applied.");

        var other = Host<Note>(Declare, Configure);
        Check.Equal(1, await other.Services.GetRequiredService<IUnitRecovery>().RecoverAsync(), "U-19: another instance with the same names completes the unit.");
        Check.Equal(150, await other.Store<Note>().In("f").Query().CountAsync(), "The unit.");
        Check.Sequence([], Storage.BlobNames, "U-20: the journal blob is gone.");
        Check.Sequence([table], Storage.TableNames, "Nothing was written under another name.");
    }

    [Fact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "J-15")]
    public async Task A_raw_message_of_a_large_unit_is_sent_once_after_the_commit()
    {
        var host = Host<Note>(
            s =>
            {
                Note.Declare(s);
                s.LargeUnitsOfWork();
            },
            o => o.OutboxCheckQueue = Env.Queue);
        var unit = host.Store<Note>().In("f").BeginUnitOfWork();
        for (var i = 0; i < 120; i++)
            unit.Add(new Note("f", $"n{i:000}"));
        unit.EnqueueRaw(Env.OtherQueue, "for the old consumer");

        await unit.CommitAsync();

        Check.Sequence(["for the old consumer"], QueueStorage.Messages(Env.OtherQueue).Select(m => m.Text), "J-15: the text is in its queue, once.");
        Check.Equal(1, QueueStorage.Messages(Env.Queue).Count, "J-9: the check message.");
        Check.Equal(0, await RowsAsync(r => r.RowKey.StartsWith("~o", StringComparison.Ordinal)), "J-8: the outbox row is gone after the send.");
        Check.Equal(120, await host.Store<Note>().In("f").Query().CountAsync(), "The records.");
    }

    [Fact]
    [Trait("Rule", "Q-25")]
    [Trait("Rule", "U-9")]
    public async Task DeleteAll_fills_a_batch_up_to_98_records_and_never_takes_the_large_unit_route_when_they_fit()
    {
        // No index: one operation per record, so 100 records are two batches (98 and 2), not one large unit of 100.
        var host = Host<Ticket>(store => Ticket.Plain(store).LargeUnitsOfWork());
        var store = host.Store<Ticket>();
        for (var i = 0; i < 100; i += 50)
        {
            var unit = store.In("p").BeginUnitOfWork();
            for (var j = i; j < i + 50; j++)
                unit.Add(new Ticket("p", $"t{j:000}"));
            await unit.CommitAsync();
        }

        host.Fake.ClearLog();
        var result = await store.In("p").Query().DeleteAllAsync();

        var calls = host.Fake.Calls;
        var executes = calls.Where(c => c.Kind == CallKind.Execute).ToList();
        Check.Equal(new DeleteAllResult(100, null), result, "All records deleted.");
        Check.Equal(0, await store.In("p").Query().CountAsync(), "Nothing is left.");
        Check.Equal(0, calls.Count(c => c.Kind == CallKind.WriteBlob || c.Operations.Any(o => o.PartitionKey == "~w")), "No marker and no blob: the large unit route was not taken.");
        Check.Equal(0, executes.Count(c => c.Operations.Any(o => o.RowKey == "~wj" && o.Columns?.GetValueOrDefault("State") is "committed")), "The journal never commits a unit.");
        Check.Sequence([3, 99], executes.Select(c => c.Operations.Count).Order(), "Two ordinary batches of 98 and 2 records, each with the gate row.");
    }
}

/// <summary>Backups and large units of work: a snapshot taken while a unit is under way restores to a state the library completes or drops as a whole.</summary>
[Trait("Area", "LargeUnits")]
[Trait("Area", "Backups")]
public sealed class LargeUnitBackupTests() : BackupTestBase(new FakeEnvironment())
{
    private FakeStorage Storage => ((FakeEnvironment)Env).Storage;

    private TestHost NewHost() => BackupHost(stores: services => services.AddStore<Member>(Table, store =>
    {
        Member.Declare(store);
        store.LargeUnitsOfWork();
    }));

    private static Member Person(int number) => new("t", $"m{number:000}")
    {
        City = number % 2 == 0 ? "Ulm" : "Bonn",
        Score = number,
        Email = $"m{number}@example.org",
        Passport = number % 25 == 0 ? $"P{number}" : null,
        Biography = number == 3 ? new string('b', 40_000) : null,
    };

    private static IUnitRecovery Recovery(TestHost host) => host.Services.GetRequiredService<IUnitRecovery>();

    /// <summary>Five records, then a unit that changes two of them, deletes one and adds 150; the process dies at <paramref name="crash"/>.</summary>
    private async Task<SnapshotInfo> SnapshotOfCrashAsync(Func<BackendCall, bool> crash, bool after)
    {
        var host = NewHost();
        var store = host.Store<Member>();
        for (var i = 0; i < 5; i++)
            await store.AddAsync(Person(i));
        await Env.SettleAsync();

        var stored = (await store.In("t").Query().ToListAsync()).ToDictionary(m => m.Value.Id);
        var unit = store.In("t").BeginUnitOfWork();
        unit.Replace(stored["m000"].Value with { City = "Kiel" }, stored["m000"].ETag);
        unit.Replace(stored["m003"].Value with { Biography = new string('c', 50_000) }, stored["m003"].ETag);
        unit.Delete<Member>("m004");
        for (var i = 100; i < 250; i++)
            unit.Add(Person(i));
        if (after)
            host.Fake.CrashAfter(crash);
        else
            host.Fake.CrashBefore(crash);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), "The process dies in the unit.");

        var snapshot = (await BackUpAsync(NewHost())).Snapshot!;
        Check.Equal(SnapshotConsistency.Consistent, snapshot.Consistency, "BK-10: nothing wrote during the capture.");
        return snapshot;
    }

    private static bool CommitsJournal(BackendCall call) =>
        call.Kind == CallKind.Execute && call.Operations.Any(o => o.RowKey == "~wj" && o.Columns?.GetValueOrDefault("State") is "committed" && o.Columns.GetValueOrDefault("Next") is 0 or 0L);

    private async Task CheckUnitIsThereOnceAsync(TestHost host, string because)
    {
        var store = host.Store<Member>();
        var all = await store.In("t").Query().ToListAsync();
        Check.Sequence(
            new[] { 0, 1, 2, 3 }.Concat(Enumerable.Range(100, 150)).Select(i => $"m{i:000}"), all.Select(m => m.Value.Id), $"{because}: the records after the unit.");
        Check.Equal("Kiel", all[0].Value.City, $"{because}: the change of the unit.");
        Check.Equal(new string('c', 50_000), all[3].Value.Biography, $"{because}: the long value of the unit, from its blob.");
        Check.Equal(75, await store.In("t").Query().Where(m => m.City == "Bonn" && m.Score >= 100).CountAsync(), $"{because}: by index.");
        Check.Equal("m125", (await store.FindByUniqueAsync("Passport", "P125"))?.Value.Id, $"{because}: by a unique value across partitions.");

        // Per record: itself and the rows of City, Score and Email; four have a Passport, whose claims lie elsewhere. And gate and journal.
        var rows = await RawRowsAsync();
        Check.Equal((154 * 4) + 2, rows.Count(r => r.PartitionKey == "t"), $"{because}: rows in the partition: no index row is missing or left over.");
        var journal = rows.Single(r => r is { PartitionKey: "t", RowKey: "~wj" });
        Check.Equal(("idle", 1L), (journal.Columns["State"], journal.Columns["Gen"]), $"{because}: the journal counts one unit.");
        Assert.Contains(rows, r => r is { PartitionKey: "t", RowKey: "~wg" });
        Check.Equal(0, await Recovery(host).RecoverAsync(), $"{because}: nothing is left to recover.");
        Check.Equal(0, (await RawRowsAsync()).Count(r => r.PartitionKey == "~w"), $"{because}: no marker is left.");
        Assert.DoesNotContain(Storage.BlobNames, name => name.Contains("/unit-", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "BK-11")]
    [Trait("Rule", "BK-13")]
    [Trait("Rule", "BK-38")]
    public async Task A_snapshot_of_a_committed_unit_that_was_not_applied_restores_to_the_whole_unit()
    {
        Env.TrackFlow();
        var snapshot = await SnapshotOfCrashAsync(CommitsJournal, after: true);
        Check.Equal(3L, snapshot.Blobs, "BK-11: the snapshot holds the long value from before the unit, the one of the unit, and the journal of the unit.");
        Time.Advance(TimeSpan.FromHours(1));
        await WipeAsync();
        var host = NewHost();

        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Integrity.Errors, "BK-38: a unit that is committed and not applied is no damage.");
        Check.Sequence([], restored.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"), "Warnings of the restore.");
        Check.Equal((snapshot.Rows, 3L, 0L), (restored.RowsRestored, restored.BlobsRestored, restored.Integrity.IndexRowsRepaired), "BK-37, BK-38: everything is restored as it was, and completing the unit counts as no repair.");
        await CheckUnitIsThereOnceAsync(host, "After the restore");

        // A writer goes on as if nothing had happened, also one that knows nothing of the partition yet.
        await NewHost().Store<Member>().AddAsync(Person(300));
        Check.Equal(155, await host.Store<Member>().In("t").Query().CountAsync(), "A write after the restore.");
    }

    /// <summary>The position a batch of a committed unit moves the journal to and the number of its batches; null for any other call.</summary>
    private static (int Next, int Chunks)? Position(BackendCall call) =>
        call.Kind == CallKind.Execute && call.Operations.FirstOrDefault(o => o is { RowKey: "~wj", Kind: RowOperationKind.Replace } && o.Columns?.GetValueOrDefault("State") is "committed") is { } journal
            ? (Convert.ToInt32(journal.Columns!["Next"]), Convert.ToInt32(journal.Columns["Chunks"]))
            : null;

    /// <summary>The batch after which <paramref name="applied"/> batches of the unit are in the table; -1 stands for all of them, with the gate still closed.</summary>
    private static bool AppliesBatch(BackendCall call, int applied) =>
        Position(call) is var (next, chunks) && next > 0 && next == (applied < 0 ? chunks : applied);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(-1)]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "BK-11")]
    [Trait("Rule", "BK-13")]
    [Trait("Rule", "BK-38")]
    public async Task A_snapshot_of_a_unit_that_was_half_applied_restores_to_the_whole_unit_applied_once(int applied)
    {
        Env.TrackFlow();
        // The process dies while it applies the unit: some batches are in the table, the others only in the journal blob; in the
        // last case all are in the table and only the gate is still closed.
        var snapshot = await SnapshotOfCrashAsync(call => AppliesBatch(call, applied), after: true);
        var captured = await RawRowsAsync();
        var journal = captured.Single(r => r is { PartitionKey: "t", RowKey: "~wj" });
        var (next, chunks) = ((int)journal.Columns["Next"], (int)journal.Columns["Chunks"]);
        Check.Equal(("committed", applied < 0 ? chunks : applied), (journal.Columns["State"], next), "The snapshot is taken with the unit under way, at this batch.");
        Assert.True(chunks > 4, $"The unit has {chunks} batches; the cases need more than four.");
        Assert.DoesNotContain(captured, r => r is { PartitionKey: "t", RowKey: "~wg" });
        var before = captured.Count(r => r.PartitionKey == "t");
        Assert.True(before > 5 * 4 + 1 && (next == chunks) == (before == (154 * 4) + 1), $"U-11: {before} rows lie in the partition after {next} of {chunks} batches.");

        Time.Advance(TimeSpan.FromHours(1));
        await WipeAsync();
        var host = NewHost();

        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Integrity.Errors, "BK-38: a unit that is committed and half applied is no damage.");
        Check.Sequence([], restored.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"), "Warnings of the restore.");
        Check.Equal((snapshot.Rows, snapshot.Blobs, 0L), (restored.RowsRestored, restored.BlobsRestored, restored.Integrity.IndexRowsRepaired), "BK-37, BK-38: everything is restored as it was, and completing the unit counts as no repair.");
        await CheckUnitIsThereOnceAsync(host, $"After the restore of a unit with {next} of {chunks} batches applied");

        // U-11: the restore applies the batches that were left, each once and in their order, and none of those before the snapshot.
        Check.Sequence(
            Enumerable.Range(next + 1, chunks - next), host.Fake.Calls.Select(Position).Where(p => p is not null).Select(p => p!.Value.Next),
            $"U-11: the batches the restore applies after {next} of {chunks}.");

        // Writers go on as if nothing had happened, also one that knows nothing of the partition yet.
        var store = host.Store<Member>();
        var last = Check.NotNull(await store.In("t").GetAsync("m249"), "The last record of the unit.");
        await store.ReplaceAsync(last.Value with { City = "Kiel" }, last.ETag);
        await NewHost().Store<Member>().AddAsync(Person(300));
        Check.Equal(155, await store.In("t").Query().CountAsync(), "Writes after the restore.");
        Check.Equal(2, await store.In("t").Query().Where(m => m.City == "Kiel").CountAsync(), "By index after the writes.");
    }

    [Fact]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "BK-38")]
    public async Task A_restore_completes_units_in_the_tables_of_the_snapshot_only()
    {
        Env.TrackFlow();
        var snapshot = await SnapshotOfCrashAsync(CommitsJournal, after: true);
        Time.Advance(TimeSpan.FromHours(1));
        await WipeAsync();

        // Since the snapshot the app has got another table with large units. The snapshot does not hold it, so the restore has
        // nothing to complete there and must not read it, which would create it or fail where it does not exist.
        var later = Env.NewTable();
        var host = BackupHost(stores: services =>
        {
            services.AddStore<Member>(Table, store =>
            {
                Member.Declare(store);
                store.LargeUnitsOfWork();
            });
            services.AddStore<Note>(later, store =>
            {
                Note.Declare(store);
                store.LargeUnitsOfWork();
            });
        });

        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Integrity.Errors, "BK-38: errors of the restore.");
        Check.Sequence([], host.Fake.Calls.Where(c => c.Target == later).Select(c => $"{c.Kind} {c.PartitionKey}"), "BK-38: calls of the restore to the table that the snapshot does not hold.");
        await CheckUnitIsThereOnceAsync(host, "After the restore by an app with one more table");
    }

    [Fact]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-18")]
    [Trait("Rule", "BK-13")]
    public async Task A_copy_of_a_committed_unit_that_was_not_applied_is_completed_once_by_the_first_readers()
    {
        // What a restore writes before it checks anything: the rows and blobs as they were when the process died.
        var host = NewHost();
        var store = host.Store<Member>();
        for (var i = 0; i < 5; i++)
            await store.AddAsync(Person(i));
        var stored = (await store.In("t").Query().ToListAsync()).ToDictionary(m => m.Value.Id);
        var unit = store.In("t").BeginUnitOfWork();
        unit.Replace(stored["m000"].Value with { City = "Kiel" }, stored["m000"].ETag);
        unit.Replace(stored["m003"].Value with { Biography = new string('c', 50_000) }, stored["m003"].ETag);
        unit.Delete<Member>("m004");
        for (var i = 100; i < 250; i++)
            unit.Add(Person(i));
        host.Fake.CrashAfter(CommitsJournal);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), "The process dies in the unit.");
        var rows = await RawRowsAsync();
        var blobs = new Dictionary<string, BinaryData>();
        foreach (var name in Storage.BlobNames.Select(n => n[(n.IndexOf('/') + 1)..]))
            blobs[name] = Check.NotNull(await Raw.ReadBlobAsync(Env.OverflowContainer, name), $"The blob {name}.");
        await WipeAsync();
        Time.Advance(TimeSpan.FromHours(1));
        foreach (var (name, content) in blobs)
            await Raw.WriteBlobAsync(Env.OverflowContainer, name, content);
        foreach (var partition in rows.GroupBy(r => r.PartitionKey))
        {
            foreach (var chunk in partition.Chunk(100))
                await Raw.ExecuteAsync(Table, [.. chunk.Select(r => new RowOperation(RowOperationKind.Upsert, r.PartitionKey, r.RowKey, r.Columns))]);
        }

        // U-18: two instances that never saw the partition read at once.
        var (first, second) = (NewHost(), NewHost());
        var reads = await Task.WhenAll(first.Store<Member>().In("t").GetAsync("m249"), second.Store<Member>().In("t").GetAsync("m004"));

        Check.Equal((true, true), (reads[0] is not null, reads[1] is null), "U-15: both readers see the unit: its last record is there, the deleted one is gone.");
        await CheckUnitIsThereOnceAsync(first, "After the first reads");
    }

    [Fact]
    [Trait("Rule", "U-16")]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "BK-13")]
    public async Task A_snapshot_of_a_unit_that_was_locked_and_not_committed_restores_to_the_state_before_it()
    {
        Env.TrackFlow();
        var snapshot = await SnapshotOfCrashAsync(CommitsJournal, after: false);
        Time.Advance(TimeSpan.FromHours(1));
        await WipeAsync();
        var host = NewHost();

        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Integrity.Errors, "BK-38: a locked partition is no damage.");
        var store = host.Store<Member>();
        Check.Sequence(["m000", "m001", "m002", "m003", "m004"], (await store.In("t").Query().ToListAsync()).Select(m => m.Value.Id), "U-15: readers see the state before the unit.");
        Check.Equal(new string('b', 40_000), (await store.In("t").GetAsync("m003"))?.Value.Biography, "The long value from before the unit.");

        // U-16: the lock of the dead unit is long over; the first writer takes the partition over.
        await store.AddAsync(Person(300));
        Check.Equal(6, await store.In("t").Query().CountAsync(), "A write after the restore.");
        await Recovery(host).RecoverAsync();
        var rows = await RawRowsAsync();
        Check.Equal(("idle", 0), (rows.Single(r => r is { PartitionKey: "t", RowKey: "~wj" }).Columns["State"], rows.Count(r => r.PartitionKey == "~w")), "U-19: the journal is idle and the marker of the dead unit is gone.");
        Check.Equal((6 * 4) + 2, rows.Count(r => r.PartitionKey == "t"), "Rows in the partition: no index row is missing or left over.");
        Check.Sequence(["m300", "m004", "m003"], (await store.In("t").Query().OrderByDescending(m => m.Score).ToListAsync()).Take(3).Select(m => m.Value.Id), "By index.");
    }
}
