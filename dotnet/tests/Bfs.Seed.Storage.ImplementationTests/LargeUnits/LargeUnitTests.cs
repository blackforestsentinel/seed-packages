namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>SPEC U-8 to U-12: units of work beyond one batch, without faults.</summary>
[Trait("Area", "LargeUnits")]
public sealed class LargeUnitTests
{
    private static async Task<IReadOnlyList<Stored<Entry>>> AllAsync(Env env, string tenant = "t") =>
        await env.Store<Entry>().In(tenant).Query().ToListAsync();

    private static IUnitOfWork Unit(Env env, string tenant = "t") => env.Store<Entry>().In(tenant).BeginUnitOfWork();

    private static void Clean(Env env)
    {
        Assert.Null(Ledger.Problem(env));
        Assert.Null(Ledger.Leftovers(env));
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "U-11")]
    public async Task A_unit_of_150_records_with_600_index_rows_commits_as_a_whole()
    {
        var env = Ledger.Start();
        var unit = Unit(env).Add(new RunHead("t", "r1", "s1", 150));
        for (var i = 0; i < 150; i++)
            unit.Add(Ledger.Item(i, stamp: "s1") with { Slot = $"slot{i}" });

        await unit.CommitAsync();

        var all = await AllAsync(env);
        Assert.Equal(Enumerable.Range(0, 150).Select(Ledger.Key), all.Select(e => e.Value.Id));
        Assert.All(all, e => Assert.Equal("s1", e.Value.Stamp));
        Assert.Equal(150, await env.Store<Entry>().In("t").Query().Where(e => e.Run == "r1").CountAsync());
        Assert.Equal("e0077", (await env.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot77"))!.Value.Id);
        Assert.Equal(150, (await env.Store<RunHead>().In("t").GetAsync("r1"))!.Value.Items);
        Clean(env);

        // Every batch stays within the limits of Table Storage (B-2); the fake rejects any that does not.
        var batches = env.Faults.Calls.Where(c => c.Method == "Execute" && c.Table == Ledger.Table && c.Operations!.Count > 2).ToList();
        Assert.True(batches.Count >= 8, $"{batches.Count} batches");
        Assert.All(batches, b => Assert.InRange(b.Operations!.Count, 1, 100));
    }

    [Theory]
    [InlineData(98, false)]
    [InlineData(99, true)]
    [Trait("Rule", "U-9")]
    public async Task Up_to_98_operations_are_one_batch_as_before_and_more_go_through_the_journal(int count, bool large)
    {
        var env = Ledger.Start();
        var store = env.Store<Bare>();
        await store.AddAsync(new Bare("p", "first"));
        env.Faults.Reset();

        var unit = store.In("p").BeginUnitOfWork();
        for (var i = 0; i < count; i++)
            unit.Add(new Bare("p", $"b{i:000}", i));
        await unit.CommitAsync();

        var calls = env.Faults.Calls.Where(c => c.Table == Ledger.BareTable).ToList();
        if (large)
        {
            Assert.Contains(calls, c => c.Method == "Execute" && c.Detail.Contains("Delete p|~wg"));
            Assert.Equal(2L, Ledger.Protocol(env, "p", Ledger.BareTable).Journal is { } journal ? 1L + (long)journal.Columns["Gen"] : 0);
        }
        else
        {
            var call = Assert.Single(calls);
            Assert.Equal(count + 1, call.Operations!.Count);
            Assert.Equal("Replace p|~wg", call.Detail.Split("; ")[0]);
        }

        Assert.Equal(count + 1, await store.In("p").Query().CountAsync());
        Assert.Null(Ledger.Leftovers(env, Ledger.BareTable));
    }

    [Fact]
    [Trait("Rule", "U-3")]
    [Trait("Rule", "U-8")]
    public async Task Without_the_declaration_nothing_changes_101_operations_are_too_many_and_no_row_is_added()
    {
        var env = Ledger.Start(large: false);
        var store = env.Store<Bare>();
        await store.AddAsync(new Bare("p", "one"));
        await store.In("p").GetAsync("one");

        // W-2: one call with one operation; a read is one call.
        Assert.Equal(["Execute Insert p|one", "Get p|one"], env.Faults.Calls.Select(c => $"{c.Method} {c.Detail}"));

        var unit = store.In("p").BeginUnitOfWork();
        for (var i = 0; i < 101; i++)
            unit.Add(new Bare("p", $"b{i:000}"));
        var failure = await Assert.ThrowsAsync<UnitOfWorkTooLargeException>(() => unit.CommitAsync());
        Assert.Equal(101, failure.OperationCount);
        Assert.Equal(["one"], env.Tables.Rows(Ledger.BareTable).Select(r => r.RowKey));
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "U-16")]
    public async Task The_declaration_of_one_type_holds_for_every_type_of_the_table_and_the_first_write_of_a_partition_creates_gate_and_journal()
    {
        var env = Ledger.Start();
        await env.Store<RunHead>().AddAsync(new RunHead("t", "r1", "s", 0));
        await env.Store<RunHead>().AddAsync(new RunHead("t", "r2", "s", 0));

        // The first write meets no gate, looks for a journal and creates both with the record; later ones need one call.
        Assert.Equal(
            ["Execute Replace t|~wg; Insert t|(Run)r1", "Get t|~wj", "Execute Insert t|~wg; Insert t|~wj; Insert t|(Run)r1", "Execute Replace t|~wg; Insert t|(Run)r2"],
            env.Faults.Calls.Select(c => $"{c.Method} {c.Detail}"));
        Assert.Equal("idle", Ledger.State(env));
        Assert.Equal(["r1", "r2"], (await env.Store<RunHead>().In("t").Query().ToListAsync()).Select(r => r.Value.Id));
    }

    [Fact]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "K-5")]
    public async Task Gate_journal_and_marker_never_show_in_results_and_a_read_costs_one_more_point_read()
    {
        var env = Ledger.Start();
        var unit = Unit(env);
        for (var i = 0; i < 120; i++)
            unit.Add(Ledger.Item(i));
        await unit.CommitAsync();
        var store = env.Store<Entry>();

        Assert.Equal(120, (await store.QueryAllPartitions().AllowScan().ToListAsync()).Count);
        Assert.Equal(120, await store.In("t").Query().CountAsync());
        Assert.Equal(120, (await store.LatestAsync(1000)).Items.Count);

        env.Faults.Reset();
        Assert.NotNull(await store.In("t").GetAsync(Ledger.Key(5)));
        Assert.Equal(["Get t|(Entry)e0005", "Get t|~wj"], env.Faults.Calls.Select(c => $"{c.Method} {c.Detail}"));

        // Another instance has to learn the state of the partition once.
        var other = env.Another();
        env.Faults.Reset();
        await other.Store<Entry>().In("t").GetAsync(Ledger.Key(5));
        await other.Store<Entry>().In("t").GetAsync(Ledger.Key(6));
        Assert.Equal(["Get t|~wj", "Get t|(Entry)e0005", "Get t|~wj", "Get t|(Entry)e0006", "Get t|~wj"], env.Faults.Calls.Select(c => $"{c.Method} {c.Detail}"));
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "N-2")]
    [Trait("Rule", "N-7")]
    public async Task Creation_order_is_the_order_of_the_calls_also_across_batches_and_across_partitions()
    {
        var env = Ledger.Start();
        var unit = Unit(env);
        for (var i = 0; i < 230; i++)
            unit.Add(Ledger.Item(229 - i));
        await unit.CommitAsync();
        await env.Store<Entry>().AddAsync(Ledger.Item(1, tenant: "u"));

        var expected = Enumerable.Range(0, 230).Select(Ledger.Key).ToList();
        Assert.Equal(expected, (await env.Store<Entry>().In("t").LatestAsync(1000)).Items.Select(e => e.Value.Id));
        var latest = await env.Store<Entry>().LatestAsync(1000);
        Assert.Equal(["u", .. Enumerable.Repeat("t", 230)], latest.Items.Select(e => e.Value.Tenant));
        Assert.Equal(expected, latest.Items.Skip(1).Select(e => e.Value.Id));
        Assert.All(latest.Items, e => Assert.NotNull(e.AddedAt));
        Assert.Equal(231, env.Tables.Rows(Ledger.Table).Count(r => r.PartitionKey == "~n(Entry)"));
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "U-6")]
    [Trait("Rule", "I-1")]
    public async Task Adds_replaces_upserts_and_deletes_mix_and_unique_values_move_between_records_of_the_unit()
    {
        var env = Ledger.Start();
        var first = Unit(env);
        for (var i = 0; i < 200; i++)
            first.Add(Ledger.Item(i) with { Slot = $"slot{i}", Code = i % 10 == 0 ? $"code{i}" : null });
        await first.CommitAsync();
        var before = (await AllAsync(env)).ToDictionary(e => e.Value.Id);

        // 0..59 deleted, 60..119 replaced with the slot of the next one (a ring, U-6), 120..159 upserted, 300..359 new with the slots of the deleted.
        var unit = Unit(env);
        for (var i = 0; i < 60; i++)
            unit.Delete<Entry>(Ledger.Key(i), i % 2 == 0 ? before[Ledger.Key(i)].ETag : null);
        for (var i = 60; i < 120; i++)
            unit.Replace(before[Ledger.Key(i)].Value with { Stamp = "s1", Slot = $"slot{(i == 119 ? 60 : i + 1)}" }, before[Ledger.Key(i)].ETag);
        for (var i = 120; i < 160; i++)
            unit.Upsert(Ledger.Item(i, run: "r2", stamp: "s1"));
        for (var i = 300; i < 360; i++)
            unit.Add(Ledger.Item(i, stamp: "s1") with { Slot = $"slot{i - 300}", Code = i % 10 == 0 ? $"code{i}" : null });
        unit.Delete<Entry>("never-there");
        await unit.CommitAsync();

        var all = (await AllAsync(env)).ToDictionary(e => e.Value.Id, e => e.Value);
        Assert.Equal(200, all.Count);
        Assert.DoesNotContain(Ledger.Key(0), all.Keys);
        Assert.Equal("slot61", all[Ledger.Key(60)].Slot);
        Assert.Equal(Ledger.Key(118), (await env.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot119"))!.Value.Id);
        Assert.Equal(Ledger.Key(119), (await env.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot60"))!.Value.Id);
        Assert.Equal(Ledger.Key(300), (await env.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot0"))!.Value.Id);
        Assert.Equal(Ledger.Key(310), (await env.Store<Entry>().FindByUniqueAsync("Code", "code310"))!.Value.Id);
        Assert.Null(await env.Store<Entry>().FindByUniqueAsync("Code", "code10"));
        Assert.Null(await env.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot130"));
        Assert.Equal(40, await env.Store<Entry>().In("t").Query().Where(e => e.Run == "r2").CountAsync());
        Assert.Equal(160, await env.Store<Entry>().In("t").Query().Where(e => e.Stamp == "s1").CountAsync());
        Clean(env);

        // I-9, I-10: one claim per code that a record has, none for the values given up.
        Assert.Equal(all.Values.Count(e => e.Code is not null), env.Tables.Rows(Ledger.Table).Count(r => r.PartitionKey.StartsWith("~u")));
        Assert.Equal(200, env.Tables.Rows(Ledger.Table).Count(r => r.PartitionKey == "~n(Entry)"));
    }

    [Theory]
    [InlineData("add of an existing key", typeof(DuplicateKeyException))]
    [InlineData("stale replace", typeof(ConcurrencyException))]
    [InlineData("replace of a missing record", typeof(ConcurrencyException))]
    [InlineData("stale delete", typeof(ConcurrencyException))]
    [InlineData("conditional delete of a missing record", typeof(ConcurrencyException))]
    [InlineData("taken slot", typeof(UniqueConstraintException))]
    [InlineData("taken code", typeof(UniqueConstraintException))]
    [InlineData("slot twice in the unit", typeof(UniqueConstraintException))]
    [InlineData("taken key and taken slot", typeof(DuplicateKeyException))]
    [Trait("Rule", "U-10")]
    [Trait("Rule", "U-2")]
    [Trait("Rule", "I-7")]
    public async Task A_conflict_names_the_record_nothing_is_written_and_the_partition_is_open_again(string what, Type expected)
    {
        var env = Ledger.Start();
        var store = env.Store<Entry>();
        var stale = await store.AddAsync(Ledger.Item(900) with { Slot = "taken", Code = "taken" });
        var current = await store.ReplaceAsync(stale.Value with { Touched = 1 }, stale.ETag);
        List<(string, string, Azure.ETag)> Rows() => [.. env.Tables.Rows(Ledger.Table).Where(r => r.RowKey is not ("~wg" or "~wj")).Select(r => (r.PartitionKey, r.RowKey, r.ETag))];
        var rowsBefore = Rows();
        var blobsBefore = env.Tables.Blobs.Count;

        var unit = Unit(env);
        for (var i = 0; i < 140; i++)
            unit.Add(Ledger.Item(i) with { Code = $"c{i}", Text = i == 3 ? new string('x', 40_000) : null });
        var key = Ledger.Key(900);
        switch (what)
        {
            case "add of an existing key": unit.Add(Ledger.Item(900)); break;
            case "stale replace": unit.Replace(stale.Value, stale.ETag); break;
            case "replace of a missing record": unit.Replace(Ledger.Item(901), current.ETag); key = Ledger.Key(901); break;
            case "stale delete": unit.Delete<Entry>(key, stale.ETag); break;
            case "conditional delete of a missing record": unit.Delete<Entry>(key = Ledger.Key(901), current.ETag); break;
            case "taken slot": unit.Add(Ledger.Item(901) with { Slot = "taken" }); key = Ledger.Key(901); break;
            case "taken code": unit.Add(Ledger.Item(901) with { Code = "taken" }); key = Ledger.Key(901); break;
            case "slot twice in the unit": unit.Add(Ledger.Item(901) with { Slot = "new" }).Add(Ledger.Item(902) with { Slot = "new" }); key = Ledger.Key(902); break;
            default: unit.Add(Ledger.Item(900) with { Slot = "taken" }); break;
        }

        var failure = (StorageConflictException)await Assert.ThrowsAsync(expected, () => unit.CommitAsync());

        Assert.Equal((Ledger.Table, "t", "(Entry)" + key), (failure.Table, failure.PartitionKey, failure.RowKey));
        Assert.Equal(rowsBefore, Rows());
        Assert.Equal(blobsBefore, env.Tables.Blobs.Count);
        Clean(env);

        // The partition takes writes at once, and the unit of work is finished (U-5).
        await store.AddAsync(Ledger.Item(0) with { Code = "c0" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.CommitAsync());
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "M-6")]
    public async Task Large_values_of_many_records_go_to_blobs_and_the_old_blobs_go_when_the_unit_replaces_them()
    {
        var env = Ledger.Start();
        var unit = Unit(env);
        for (var i = 0; i < 110; i++)
            unit.Add(Ledger.Item(i) with { Text = new string((char)('a' + i % 26), 33_000 + i) });
        await unit.CommitAsync();
        var blobs = env.Tables.Blobs.Keys.ToHashSet();
        Assert.Equal(110, blobs.Count);

        var all = await AllAsync(env);
        Assert.All(all, e => Assert.Equal(33_000 + int.Parse(e.Value.Id[1..]), e.Value.Text!.Length));
        var change = Unit(env);
        foreach (var entry in all)
            change.Replace(entry.Value with { Text = entry.Value.Id == Ledger.Key(0) ? null : new string('z', 40_000) }, entry.ETag);
        await change.CommitAsync();

        Assert.Equal(109, env.Tables.Blobs.Count);
        Assert.Empty(env.Tables.Blobs.Keys.Intersect(blobs));
        Assert.All(await AllAsync(env), e => Assert.Equal(e.Value.Id == Ledger.Key(0) ? null : 40_000, e.Value.Text?.Length));
        Clean(env);
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "B-3")]
    public async Task Batches_are_cut_by_size_too_so_a_unit_of_many_megabytes_fits()
    {
        var env = Ledger.Start();
        var unit = Unit(env);

        // 30,000 characters outside the plain ones count six bytes each in a batch (B-3): 180 KB a row, 22 rows a batch.
        for (var i = 0; i < 120; i++)
            unit.Add(Ledger.Item(i) with { Text = new string('ä', 30_000) });
        await unit.CommitAsync();

        Assert.All(await AllAsync(env), e => Assert.Equal(30_000, e.Value.Text!.Length));
        Assert.Empty(env.Tables.Blobs);
        var applied = env.Faults.Calls.Count(c => c.Method == "Execute" && c.Detail.Contains("Upsert t|(Entry)"));
        Assert.InRange(applied, 6, 12);
        Clean(env);
    }

    [Fact]
    [Trait("Rule", "U-12")]
    public async Task More_than_5000_operations_or_32_megabytes_are_too_large_and_nothing_is_written()
    {
        var env = Ledger.Start();
        var bare = env.Store<Bare>().In("p").BeginUnitOfWork();
        for (var i = 0; i < 5001; i++)
            bare.Add(new Bare("p", $"b{i}"));
        var count = await Assert.ThrowsAsync<UnitOfWorkTooLargeException>(() => bare.CommitAsync());
        Assert.Equal(5001, count.OperationCount);
        Assert.Contains("5000", count.Message);
        Assert.DoesNotContain(env.Tables.Rows(Ledger.BareTable), r => !r.RowKey.StartsWith('~'));
        Assert.Null(Ledger.Leftovers(env, Ledger.BareTable));
        Assert.Equal("idle", Ledger.State(env, "p", Ledger.BareTable));

        var heavy = Unit(env);
        for (var i = 0; i < 200; i++)
            heavy.Add(Ledger.Item(i) with { Text = new string('ä', 30_000) });
        var size = await Assert.ThrowsAsync<UnitOfWorkTooLargeException>(() => heavy.CommitAsync());
        Assert.Contains("bytes", size.Message);
        Assert.Empty(await AllAsync(env));
        Clean(env);

        // 5,000 operations are fine.
        var fits = env.Store<Bare>().In("p").BeginUnitOfWork();
        for (var i = 0; i < 5000; i++)
            fits.Add(new Bare("p", $"b{i}"));
        await fits.CommitAsync();
        Assert.Equal(5000, await env.Store<Bare>().In("p").Query().CountAsync());
    }

    [Fact]
    [Trait("Rule", "U-4")]
    [Trait("Rule", "U-5")]
    public async Task A_large_unit_stays_within_its_partition_and_an_empty_or_finished_one_behaves_as_before()
    {
        var env = Ledger.Start();
        var unit = Unit(env);
        Assert.Throws<ArgumentException>(() => unit.Add(Ledger.Item(1, tenant: "other")));
        Assert.Throws<InvalidOperationException>(() => unit.Add(new Bare("t", "x")));
        unit.Add(Ledger.Item(1));
        Assert.Throws<InvalidOperationException>(() => unit.Upsert(Ledger.Item(1)));

        await Unit(env).CommitAsync();
        Assert.Empty(env.Faults.Calls);

        // Deletes of records that do not exist write nothing, however many they are.
        var nothing = Unit(env);
        for (var i = 0; i < 150; i++)
            nothing.Delete<Entry>(Ledger.Key(i));
        await nothing.CommitAsync();
        Assert.Empty(await AllAsync(env));
        Assert.Null(Ledger.Leftovers(env));
        Assert.Null(Ledger.Problem(env));
    }

    [Fact]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-9")]
    public async Task Files_are_attached_and_dropped_by_a_large_unit()
    {
        var env = Ledger.Start();
        var files = new List<FileRef>();
        for (var i = 0; i < 6; i++)
            files.Add(await env.Files.UploadTextAsync($"file {i}"));
        var unit = Unit(env);
        for (var i = 0; i < 130; i++)
            unit.Add(Ledger.Item(i) with { Receipt = i < 3 ? files[i] : null });
        await unit.CommitAsync();

        await Assert.ThrowsAsync<FileInUseException>(() => env.Files.DeleteAsync(files[0]));
        var all = await AllAsync(env);
        var change = Unit(env);
        foreach (var entry in all)
            change.Replace(entry.Value with { Stamp = "s1", Receipt = entry.Value.Id == Ledger.Key(0) ? files[3] : entry.Value.Id == Ledger.Key(1) ? null : entry.Value.Receipt }, entry.ETag);
        await change.CommitAsync();

        Assert.Equal("file 3", await env.Files.ReadTextAsync((await env.Store<Entry>().In("t").GetAsync(Ledger.Key(0)))!.Value.Receipt!));
        await Assert.ThrowsAsync<FileNotFoundException>(() => env.Files.ReadTextAsync(files[0]));
        await Assert.ThrowsAsync<FileNotFoundException>(() => env.Files.ReadTextAsync(files[1]));
        Assert.Equal("file 2", await env.Files.ReadTextAsync(files[2]));

        // A file of another record of the unit is refused before anything is written.
        var clash = Unit(env).Add(Ledger.Item(500) with { Receipt = files[4] });
        for (var i = 501; i < 640; i++)
            clash.Add(Ledger.Item(i) with { Receipt = i == 639 ? files[4] : null });
        await Assert.ThrowsAsync<FileInUseException>(() => clash.CommitAsync());
        Assert.Equal(130, (await AllAsync(env)).Count);
        Clean(env);
    }
}
