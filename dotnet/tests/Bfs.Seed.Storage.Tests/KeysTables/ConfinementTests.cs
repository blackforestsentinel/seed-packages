using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>SPEC K-10 and K-11: a store confined to its partitions shares a table with other stores and with rows of other code.</summary>
[Trait("Area", "Confinement")]
public abstract class ConfinementTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static void Both(IServiceCollection services, string table) => services
        .AddStore<GlobalUser>(table, GlobalUser.Declare)
        .AddStore<TenantUser>(table, TenantUser.Declare);

    /// <summary>A users table of a typical app: users in partition "global", copies of them with the same RowKey in "tenant:{id}", and rows of something else before and behind.</summary>
    private async Task ArrangeUsersTableAsync()
    {
        await WriteRawAsync("a-first", "u-1", ("Name", "foreign before"), ("EMail", "x@example.com"));
        await WriteRawAsync("global", "u-1", ("Name", "Ann"), ("EMail", "ann@example.com"));
        await WriteRawAsync("global", "u-2", ("Name", "Bob"), ("EMail", "bob@example.com"));
        await WriteRawAsync("globalx", "u-9", ("Name", "foreign behind global"), ("EMail", "ann@example.com"));
        await WriteRawAsync("tenant:t1", "u-1", ("Name", "Ann"), ("EMail", "ann@example.com"));
        await WriteRawAsync("tenant:t1", "u-2", ("Name", "Bob"), ("EMail", "bob@example.com"));
        await WriteRawAsync("tenant:t2", "u-1", ("Name", "Ann"), ("EMail", "ann@example.com"));
        await WriteRawAsync("tenant;", "u-7", ("Name", "foreign behind the tenants"), ("EMail", "y@example.com"));
        await WriteRawAsync("zz", "~odd", ("Name", "a foreign row that looks like one of the library"));
    }

    private async Task<List<string>> SnapshotAsync(Func<TableRow, bool> rows) =>
        [.. (await RawRowsAsync()).Where(rows).Select(r => $"{r.PartitionKey}/{r.RowKey} {r.ETag} {string.Join(",", r.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}")];

    [StorageFact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "Q-6")]
    public async Task A_confined_store_reads_only_its_partitions()
    {
        await ArrangeUsersTableAsync();
        var host = Host(s => Both(s, Table));
        var users = host.Store<GlobalUser>();
        var copies = host.Store<TenantUser>();

        Check.Sequence(["u-1", "u-2"], (await users.QueryAllPartitions().AllowScan().ToListAsync()).Select(u => u.Value.Id), "A scan of the store of partition global.");
        Check.Equal(2, await users.QueryAllPartitions().AllowScan().CountAsync(), "Its CountAsync.");
        Check.Sequence(["u-1"], (await users.QueryAllPartitions().Where(u => u.EMail == "ann@example.com").AllowScan().ToListAsync()).Select(u => u.Value.Id), "A condition that rows of other partitions match too.");
        Check.Sequence(
            [("t1", "u-1"), ("t1", "u-2"), ("t2", "u-1")],
            (await copies.QueryAllPartitions().AllowScan().AllPagesAsync(1)).Select(u => (u.Value.TenantId, u.Value.Id)), "A scan of the store of the partitions starting with tenant:, page by page.");
        Check.Equal(3, await copies.QueryAllPartitions().AllowScan().CountAsync(), "Its CountAsync.");
        Check.Sequence(["t2"], (await copies.QueryAllPartitions().Where(u => u.TenantId == "t2").AllowScan().ToListAsync()).Select(u => u.Value.TenantId), "A partition inside the confinement.");
        Check.Equal(0, (await copies.QueryAllPartitions().Where(u => string.CompareOrdinal(u.Name, "a") > 0).AllowScan().ToListAsync()).Count, "No row of another partition matches: all names of the tenants start upper-case.");

        // What an unconfined store of the same shape would do, and why K-10 exists.
        var unconfined = Host(s => s.AddStore<GlobalUser>(Table, GlobalUser.DeclareUnconfined)).Store<GlobalUser>();
        Check.Equal(8, await unconfined.QueryAllPartitions().AllowScan().CountAsync(), "Without confinement every row of the table that is not reserved (K-5) is a record of the store.");
    }

    [StorageFact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "G-5")]
    public async Task ReindexAsync_of_a_confined_store_reads_and_writes_only_its_partitions()
    {
        await ArrangeUsersTableAsync();
        var foreign = await SnapshotAsync(r => r.PartitionKey != "global" && !r.PartitionKey.StartsWith('~'));

        Check.Equal(2, await Env.ReindexAsync<GlobalUser>(s => Both(s, Table)), "ReindexAsync returns the number of records of the store, not of the table.");

        Check.Sequence(foreign, await SnapshotAsync(r => r.PartitionKey != "global" && !r.PartitionKey.StartsWith('~')), "No row outside partition global was changed, not even its ETag.");
        var host = Host(s => Both(s, Table));
        Check.Equal("u-1", (await host.Store<GlobalUser>().FindByUniqueAsync("EMail", "ann@example.com"))?.Value.Id, "The claim of ann@example.com belongs to the user in global, although five other rows have the address.");
        Check.Equal("u-2", (await host.Store<GlobalUser>().FindByUniqueAsync("EMail", "bob@example.com"))?.Value.Id, "The claim of bob@example.com.");
        Check.Null(await host.Store<GlobalUser>().FindByUniqueAsync("EMail", "x@example.com"), "An address only rows of other partitions have is not claimed.");
        Check.Equal(2, (await RawRowsAsync()).Count(r => r.PartitionKey.StartsWith('~')), "Two claims and nothing else were added.");

        Check.Equal(3, await Env.ReindexAsync<TenantUser>(s => Both(s, Table)), "ReindexAsync of the copies.");
        Check.Sequence(["u-1"], (await host.Store<TenantUser>().In("t2").Query().Where(u => u.Name == "Ann").ToListAsync()).Select(u => u.Value.Id), "The index rows of the copies.");
        Check.Equal("u-1", (await host.Store<GlobalUser>().FindByUniqueAsync("EMail", "ann@example.com"))?.Value.Id, "The claims of the other store are still there.");
        var after = await SnapshotAsync(_ => true);
        Check.Equal(2, await Env.ReindexAsync<GlobalUser>(s => Both(s, Table)), "A second ReindexAsync of the users.");
        Check.Equal(3, await Env.ReindexAsync<TenantUser>(s => Both(s, Table)), "A second ReindexAsync of the copies.");
        Check.Sequence(after, await SnapshotAsync(_ => true), "Running both again changes no row (G-5).");
    }

    [StorageFact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "G-5")]
    public async Task ReindexAsync_removes_stale_rows_of_its_own_store_only()
    {
        var host = Host(s => s
            .AddStore<RawRow>(Table, b => b.RawKeys().Partition(x => x.Pk).Key(x => x.Rk).ConfineToPartitions("a:").Index(x => x.City).UniqueIndex(x => x.Mail, IndexScope.Global).TrackAdded(acrossPartitions: true))
            .AddStore<GlobalUser>(Table, GlobalUser.Declare));
        await host.Store<GlobalUser>().AddAsync(new GlobalUser("u-1", "Ann", "ann@example.com"));
        var others = await SnapshotAsync(_ => true);
        await host.Store<RawRow>().AddAsync(new RawRow("a:1", "r1") { City = "Ulm", Mail = "a@example.com" });
        Check.Equal(others.Count + 5, (await RawRowsAsync()).Count, "The record of the raw store, its index row (I-1), its claim (I-10) and its rows of N-6 and N-7.");

        // The record of the raw store disappears past the library: its index rows and its claim are stale.
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Delete, "a:1", "r1", new Dictionary<string, object>(), Azure.ETag.All)]);
        Time.Advance(TimeSpan.FromMinutes(6)); // past ClaimTimeout: a younger claim could belong to a write in progress (I-11)

        Check.Equal(0, await Env.ReindexAsync<RawRow>(s => s
            .AddStore<RawRow>(Table, b => b.RawKeys().Partition(x => x.Pk).Key(x => x.Rk).ConfineToPartitions("a:").Index(x => x.City).UniqueIndex(x => x.Mail, IndexScope.Global).TrackAdded(acrossPartitions: true))
            .AddStore<GlobalUser>(Table, GlobalUser.Declare)), "ReindexAsync of the raw store, which has no record left.");

        Check.Sequence(others, await SnapshotAsync(_ => true), "Its stale rows are gone; the record and the claim of the other store are untouched.");
    }

    [StorageFact]
    [Trait("Rule", "K-10")]
    public async Task Keys_outside_the_confinement_are_an_ArgumentException_and_nothing_is_read_or_written()
    {
        await WriteRawAsync("user:u-1", "r", ("Text", "foreign"));
        var host = Host<RawRow>(b => b.RawKeys().Partition(x => x.Pk).Key(x => x.Rk).ConfineToPartitions("tenant:"));
        var rows = host.Store<RawRow>();

        Check.Throws<ArgumentException>(() => rows.In("user:u-1"), "In() with a partition outside the confinement.");
        Check.Throws<ArgumentException>(() => rows.In("tenant"), "In() with the prefix cut short.");
        Check.Throws<ArgumentException>(() => rows.In("Tenant:1"), "In() with another case (K-6).");
        await Check.ThrowsAsync<ArgumentException>(() => rows.AddAsync(new RawRow("user:u-1", "r")), "AddAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => rows.UpsertAsync(new RawRow("user:u-1", "r")), "UpsertAsync.");
        Check.Throws<ArgumentException>(() => rows.In("tenant:1").BeginUnitOfWork().Add(new RawRow("user:u-1", "r")), "A unit of work.");
        if (Env is FakeEnvironment)
        {
            Check.Equal(0, host.Fake.Calls.Count, "Nothing reached the backend.");
        }

        Check.Equal(0, (await rows.QueryAllPartitions().Where(r => r.Pk == "user:u-1").AllowScan().ToListAsync()).Count, "A condition on a partition outside the confinement matches nothing.");
        Check.Equal(0, (await rows.QueryAllPartitions().Where(r => r.Pk == "user:u-1").AllowScan().DeleteAllAsync()).Deleted, "Nor does deleting by such a condition delete anything (Q-23).");
        Check.Equal(0, (await rows.QueryAllPartitions().Where(r => new[] { "user:u-1", "tenant:9" }.Contains(r.Pk)).ToListAsync()).Count, "A list of partitions reads only those inside (Q-21).");
        await rows.AddAsync(new RawRow("tenant:", "r"));
        await rows.AddAsync(new RawRow("tenant:1", "r"));
        Check.Sequence(["tenant:", "tenant:1"], (await rows.QueryAllPartitions().AllowScan().ToListAsync()).Select(r => r.Value.Pk), "The prefix itself and partitions that start with it are inside.");
        Check.Equal("foreign", (await Raw.GetRowAsync(Table, "user:u-1", "r"))?.Columns["Text"], "The foreign row is as it was.");
    }

    [StorageFact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "I-10")]
    public async Task Two_confined_stores_in_one_table_keep_their_records_indexes_and_listings_apart()
    {
        var host = Host(s => s
            .AddStore<GlobalUser>(Table, b => b.SinglePartition("global").Key(x => x.Id).UniqueIndex(x => x.EMail, IndexScope.Global).TrackAdded(acrossPartitions: true).ConfineToPartitions())
            .AddStore<TenantUser>(Table, b => b.RawKeys().PartitionFormat("tenant:{0}", x => x.TenantId).Key(x => x.Id).Index(x => x.Name).UniqueIndex(x => x.EMail, IndexScope.Global, name: "CopyMail").TrackAdded().ConfineToPartitions()));
        var users = host.Store<GlobalUser>();
        var copies = host.Store<TenantUser>();
        foreach (var id in new[] { "u-1", "u-2", "u-3" })
        {
            await users.AddAsync(new GlobalUser(id, $"Name {id}", $"{id}@example.com"));
            Time.Advance(TimeSpan.FromSeconds(1));
            await copies.AddAsync(new TenantUser("t1", id, $"Name {id}", $"{id}@example.com"));
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        Check.Sequence(["u-3", "u-2", "u-1"], (await users.QueryAllPartitions().NewestFirst().AllPagesAsync(2)).Select(u => u.Value.Id), "Newest users across partitions (N-7): three, none of the copies.");
        Check.Sequence(["u-3", "u-2", "u-1"], (await copies.In("t1").LatestAsync(10)).Items.Select(u => u.Value.Id), "Newest copies of the tenant.");
        Check.Equal("global", (await users.FindByUniqueAsync("EMail", "u-2@example.com")) is { } user ? "global" : null, "The user of an address.");
        Check.Equal("t1", (await copies.FindByUniqueAsync("CopyMail", "u-2@example.com"))?.Value.TenantId, "The copy of the same address: its index has another name (K-11).");
        await Check.ThrowsAsync<UniqueConstraintException>(() => copies.AddAsync(new TenantUser("t2", "u-9", "x", "u-2@example.com")), "The address is taken among the copies (I-10).");

        await users.In("global").DeleteAsync("u-2");

        Check.Null(await users.FindByUniqueAsync("EMail", "u-2@example.com"), "The user is gone.");
        Check.Equal("u-2", (await copies.In("t1").GetAsync("u-2"))?.Value.Id, "The copy with the same RowKey in another partition is still there.");
        Check.Equal("t1", (await copies.FindByUniqueAsync("CopyMail", "u-2@example.com"))?.Value.TenantId, "And so is its claim.");
        Check.Equal(2, await users.QueryAllPartitions().AllowScan().CountAsync(), "Users.");
        Check.Equal(3, await copies.QueryAllPartitions().AllowScan().CountAsync(), "Copies.");
    }

    [StorageFact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "Q-16")]
    public async Task A_cursor_never_leads_outside_the_partitions_of_the_store()
    {
        await ArrangeUsersTableAsync();
        var unconfined = Host(s => s.AddStore<GlobalUser>(Table, GlobalUser.DeclareUnconfined)).Store<GlobalUser>();
        var confined = Host(s => Both(s, Table)).Store<GlobalUser>();

        // Cursors of the same query of an unconfined store: behind the first row of the table, which is foreign, and behind the last user.
        var first = await unconfined.QueryAllPartitions().AllowScan().PageAsync(1);
        Check.Equal("foreign before", Assert.Single(first.Items).Value.Name, "The first row of the table.");
        var third = await unconfined.QueryAllPartitions().AllowScan().PageAsync(3);
        Check.Equal("Bob", third.Items[^1].Value.Name, "The third row of the table is the last user.");

        var outside = await confined.QueryAllPartitions().AllowScan().PageAsync(10, first.Cursor);
        var inside = await confined.QueryAllPartitions().AllowScan().PageAsync(10, third.Cursor);

        Check.Equal((0, null), (outside.Items.Count, outside.Cursor), "A cursor that stands in a partition outside the store ends the query (K-10).");
        Check.Equal((0, null), (inside.Items.Count, inside.Cursor), "Behind the last user nothing follows, although the table has more rows.");
        var own = await confined.QueryAllPartitions().AllowScan().PageAsync(1);
        Check.Sequence(["u-2"], (await confined.QueryAllPartitions().AllowScan().PageAsync(10, own.Cursor)).Items.Select(u => u.Value.Id), "Its own cursor continues inside.");
    }

    [StorageFact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "G-2")]
    public async Task A_migration_reads_and_writes_a_confined_store_like_the_app()
    {
        await ArrangeUsersTableAsync();
        var foreign = await SnapshotAsync(r => r.PartitionKey != "global");
        var seen = new List<string>();
        var migrations = Env.NewTable();
        await using var host = new TestHost(Env, Time, s =>
        {
            Both(s, Table);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async context =>
            {
                var users = context.Store<GlobalUser>();
                foreach (var user in await users.QueryAllPartitions().AllowScan().ToListAsync())
                {
                    seen.Add(user.Value.Id);
                    await users.UpsertAsync(user.Value with { Name = user.Value.Name.ToUpperInvariant() });
                }
            }));
            s.AddMigration<FirstMigration>();
        }, o => o.MigrationsTable = migrations);

        await host.MigrateAsync();

        Check.Sequence(["u-1", "u-2"], seen, "The migration sees the records of the confined store only.");
        Check.Equal("ANN", (await Raw.GetRowAsync(Table, "global", "u-1"))?.Columns["Name"], "It changed them.");
        Check.Sequence(foreign, await SnapshotAsync(r => r.PartitionKey != "global" && !r.PartitionKey.StartsWith('~')), "Rows of other partitions are as they were.");
    }
}

public sealed class ConfinementTests_Fake() : ConfinementTests(new FakeEnvironment());

public sealed class ConfinementTests_FakeWithShortPages() : ConfinementTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Category", "Azurite")]
public sealed class ConfinementTests_Azurite() : ConfinementTests(new AzuriteEnvironment());
