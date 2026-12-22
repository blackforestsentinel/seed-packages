using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC G: migrations, their lock and their checkpoints.</summary>
[Trait("Area", "Migrations")]
public abstract class MigrationTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    private static readonly Action<IServiceCollection> First = s => s.AddMigration<FirstMigration>();

    private static readonly Action<IServiceCollection> FirstAndSecond = s => s.AddMigration<SecondMigration>().AddMigration<FirstMigration>();

    // G-1, G-6

    [StorageFact]
    [Trait("Rule", "G-1")]
    public async Task Migrations_run_once_in_ordinal_order_of_their_ids()
    {
        var script = new MigrationScript();
        Action<IServiceCollection> all = s => s.AddMigration<LowerCaseMigration>().AddMigration<ThirdMigration>().AddMigration<UpperCaseMigration>().AddMigration<FirstMigration>();
        var host = NewHost(script, all);
        string[] expected = [FirstMigration.Name, ThirdMigration.Name, "B-upper", "a-lower"];

        Check.Sequence(expected, await host.MigrateAsync(), "Ids returned by the first RunAsync, in the order they ran.");
        Check.Sequence(expected, script.Started, "Migrations that really ran.");
        Check.Sequence([], await host.MigrateAsync(), "The second RunAsync has nothing to do.");
        Check.Sequence([], await NewHost(script, all).MigrateAsync(), "Another instance has nothing to do either: once per storage account.");
        Check.Equal(4, script.Started.Count, "No migration may run twice.");
    }

    [StorageFact]
    [Trait("Rule", "G-1")]
    public async Task Without_migrations_nothing_runs() =>
        Check.Sequence([], await NewHost(new MigrationScript(), _ => { }).MigrateAsync(), "No migration is registered.");

    [StorageTheory]
    [InlineData("duplicate")]
    [InlineData("empty")]
    [Trait("Rule", "G-1")]
    public async Task Invalid_ids_are_rejected_before_anything_runs(string what)
    {
        var script = new MigrationScript();
        var host = NewHost(script, s =>
        {
            s.AddMigration<FirstMigration>().AddMigration<SecondMigration>();
            _ = what == "duplicate" ? s.AddMigration<DuplicateMigration>() : s.AddMigration<EmptyIdMigration>();
        });

        await Check.ThrowsAsync<InvalidOperationException>(() => host.MigrateAsync(), $"A {what} id.");

        Check.Sequence([], script.Started, "No migration may have run.");
    }

    [StorageFact]
    [Trait("Rule", "G-6")]
    public async Task A_migration_added_later_runs_even_if_its_id_is_before_completed_ones()
    {
        await NewHost(new MigrationScript(), s => s.AddMigration<FirstMigration>().AddMigration<ThirdMigration>()).MigrateAsync();

        var ran = await NewHost(new MigrationScript(), s => s.AddMigration<FirstMigration>().AddMigration<SecondMigration>().AddMigration<ThirdMigration>()).MigrateAsync();

        Check.Sequence([SecondMigration.Name], ran, "Only the new migration runs, although a later one has completed.");
    }

    // G-2

    [StorageFact]
    [Trait("Rule", "G-2")]
    public async Task A_failing_migration_stops_the_run_and_is_retried_with_its_checkpoint()
    {
        var error = new FormatException("broken data");
        var fails = true;
        var checkpoints = new List<string?>();
        var script = new MigrationScript().On(FirstMigration.Name, c => c.SaveCheckpointAsync("of the first")).On(SecondMigration.Name, async context =>
        {
            checkpoints.Add(context.Checkpoint);
            if (fails)
            {
                await context.SaveCheckpointAsync("page 1");
                await context.SaveCheckpointAsync("page 2 äöü \"'/");
                Check.Equal("page 2 äöü \"'/", context.Checkpoint, "Checkpoint gives the last one saved.");
                throw error;
            }
        });
        Action<IServiceCollection> all = s => s.AddMigration<FirstMigration>().AddMigration<SecondMigration>().AddMigration<ThirdMigration>();
        var host = NewHost(script, all);

        var exception = await Check.ThrowsAsync<MigrationFailedException>(() => host.MigrateAsync(), "The second migration throws.");
        Check.Equal(SecondMigration.Name, exception.MigrationId, "MigrationId of the exception.");
        Assert.Same(error, exception.InnerException);
        Check.Sequence([FirstMigration.Name, SecondMigration.Name], script.Started, "Migrations run so far; the third must not run.");

        fails = false;
        Check.Sequence([SecondMigration.Name, ThirdMigration.Name], await host.MigrateAsync(), "The next RunAsync, right away, runs the failed migration again and then the later one.");
        Check.Sequence([null, "page 2 äöü \"'/"], checkpoints, "Checkpoint in the first and the second run of the second migration.");
    }

    [StorageFact]
    [Trait("Rule", "G-2")]
    public async Task After_a_failure_another_instance_can_continue_at_once()
    {
        var failing = NewHost(new MigrationScript().On(FirstMigration.Name, async context =>
        {
            await context.SaveCheckpointAsync("half");
            throw new FormatException();
        }), First);
        await Check.ThrowsAsync<MigrationFailedException>(() => failing.MigrateAsync(), "The migration throws.");
        string? checkpoint = null;
        var next = NewHost(new MigrationScript().On(FirstMigration.Name, c => Task.FromResult(checkpoint = c.Checkpoint)), First, o => o.MigrationWait = TimeSpan.Zero);

        Check.Sequence([FirstMigration.Name], await next.MigrateAsync(), "The lock is released after a failure, so nobody has to wait.");
        Check.Equal("half", checkpoint, "The checkpoint of the failed run in the other instance.");
    }

    [StorageFact]
    [Trait("Rule", "G-2")]
    public async Task Cancellation_passes_through_and_releases_the_lock()
    {
        using var cancellation = new CancellationTokenSource();
        var host = NewHost(new MigrationScript().On(FirstMigration.Name, async (context, token) =>
        {
            await context.SaveCheckpointAsync("half", CancellationToken.None);
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
            Assert.Fail("The token given to UpAsync must be cancelled with that of RunAsync.");
        }), First);

        await Check.ThrowsAsync<OperationCanceledException>(() => host.MigrateAsync(cancellation.Token), "The token was cancelled during the migration; that is no MigrationFailedException.");

        string? checkpoint = null;
        var next = NewHost(new MigrationScript().On(FirstMigration.Name, c => Task.FromResult(checkpoint = c.Checkpoint)), First, o => o.MigrationWait = TimeSpan.Zero);
        Check.Sequence([FirstMigration.Name], await next.MigrateAsync(), "The lock is released, so another instance runs the migration at once.");
        Check.Equal("half", checkpoint, "The checkpoint of the cancelled run.");
    }

    // G-3, G-4, G-9. Time stands still unless the test advances it.

    [StorageFact]
    [Trait("Rule", "G-3")]
    [Trait("Rule", "G-9")]
    public async Task A_second_instance_waits_and_goes_on_without_running_them_again()
    {
        Env.TrackFlow();
        var blocked = new Blocked();
        var (script1, script2) = (new MigrationScript().On(FirstMigration.Name, blocked.RunAsync), new MigrationScript());
        var run1 = NewHost(script1, FirstAndSecond).MigrateAsync();
        await blocked.Started;

        var run2 = NewHost(script2, FirstAndSecond, o => o.MigrationWait = TimeSpan.FromMinutes(5)).MigrateAsync();
        await AdvanceAsync(run2, TimeSpan.FromSeconds(30));
        Assert.False(run2.IsCompleted, $"After 30 seconds the second instance must still wait for the first, MigrationWait is 5 minutes. {Outcome(run2)}");
        blocked.Continue();
        Check.Sequence([FirstMigration.Name, SecondMigration.Name], await run1, "The first instance runs both migrations.");
        await AdvanceAsync(run2, TimeSpan.FromMinutes(4), mustComplete: true);

        Assert.True(run2.IsCompleted, "The first instance is finished, so the second must go on within its MigrationWait: 4 of its 5 minutes have passed on the clock of the TimeProvider, and it has not returned.");
        Check.Sequence([], await run2, "The second instance has nothing left to run.");
        Check.Sequence([], script2.Started, "The second instance must not run a migration again.");
    }

    [StorageFact]
    [Trait("Rule", "G-3")]
    [Trait("Rule", "G-9")]
    public async Task A_second_instance_gives_up_after_MigrationWait()
    {
        Env.TrackFlow();
        var blocked = new Blocked();
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, blocked.RunAsync), First).MigrateAsync();
        await blocked.Started;
        var script2 = new MigrationScript();

        var run2 = NewHost(script2, First, o => o.MigrationWait = TimeSpan.FromMinutes(1)).MigrateAsync();
        await AdvanceAsync(run2, TimeSpan.FromSeconds(50));
        Assert.False(run2.IsCompleted, $"After 50 seconds the second instance must still wait, MigrationWait is a minute. {Outcome(run2)}");
        await AdvanceAsync(run2, TimeSpan.FromMinutes(2), mustComplete: true);

        Assert.True(run2.IsCompleted, "Almost 3 minutes have passed on the clock of the TimeProvider, MigrationWait is one, and the second instance has not given up.");
        await Check.ThrowsAsync<MigrationLockedException>(() => run2, "The first instance still runs.");
        Check.Sequence([], script2.Started, "The second instance must not run anything.");
        blocked.Continue();
        Check.Sequence([FirstMigration.Name], await run1, "The first instance is not disturbed.");
    }

    [StorageFact]
    [Trait("Rule", "G-3")]
    public async Task MigrationWait_zero_does_not_wait()
    {
        var blocked = new Blocked();
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, blocked.RunAsync), First).MigrateAsync();
        await blocked.Started;

        await Check.ThrowsAsync<MigrationLockedException>(() => NewHost(new MigrationScript(), First, NoWait).MigrateAsync().WaitAsync(TimeSpan.FromSeconds(30)), "The lock is held and MigrationWait is zero; a TimeoutException means that it waits nevertheless.");

        blocked.Continue();
        await run1;
    }

    [StorageFact]
    [Trait("Rule", "G-3")]
    public async Task With_nothing_left_to_run_nobody_waits()
    {
        await NewHost(new MigrationScript(), First).MigrateAsync();
        var blocked = new Blocked();
        var run1 = NewHost(new MigrationScript().On(SecondMigration.Name, blocked.RunAsync), FirstAndSecond).MigrateAsync();
        await blocked.Started;

        // This instance does not know the second migration, and the first is completed.
        var result = await NewHost(new MigrationScript(), First).MigrateAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Check.Sequence([], result, "Nothing to run; a TimeoutException means that it waits for the lock of the other instance.");
        blocked.Continue();
        await run1;
    }

    [StorageFact]
    [Trait("Rule", "G-3")]
    public async Task Instances_started_at_once_run_every_migration_once()
    {
        Env.TrackFlow();
        var scripts = Enumerable.Range(0, 4).Select(_ => new MigrationScript()).ToArray();

        // The clock runs a hundred times faster than real time while they wait, so the wait is long: the one that migrates needs real time.
        var runs = scripts.Select(s => NewHost(s, FirstAndSecond, o => (o.MigrationWait, o.MigrationLease) = (TimeSpan.FromHours(2), TimeSpan.FromHours(3))).MigrateAsync()).ToArray();
        await AdvanceAsync(Task.WhenAll(runs), TimeSpan.FromMinutes(30), mustComplete: true);
        Assert.True(runs.All(r => r.IsCompleted), $"Four instances were started at once with a MigrationWait of two hours. 30 minutes have passed on the clock of the TimeProvider, and {runs.Count(r => !r.IsCompleted)} of them have not returned.");
        var results = await Task.WhenAll(runs);

        Check.Sequence([FirstMigration.Name, SecondMigration.Name], scripts.SelectMany(s => s.Started).Order(StringComparer.Ordinal), "Migrations run by four instances together.");
        Check.Sequence([FirstMigration.Name, SecondMigration.Name], results.SelectMany(r => r).Order(StringComparer.Ordinal), "Ids returned by four instances together.");
    }

    [StorageFact]
    [Trait("Rule", "G-4")]
    public async Task A_lock_older_than_MigrationLease_is_taken_over_and_the_old_owner_cannot_save()
    {
        var blocked = new Blocked();
        Exception? saving = null;
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, async context =>
        {
            await context.SaveCheckpointAsync("from 1");
            await blocked.RunAsync(context);
            saving = await Check.Capture(() => context.SaveCheckpointAsync("too late"));
        }), First).MigrateAsync();
        await blocked.Started;
        string? checkpoint = null;
        var script2 = new MigrationScript().On(FirstMigration.Name, c => Task.FromResult(checkpoint = c.Checkpoint));

        Time.Advance(Lease - TimeSpan.FromMinutes(1));
        await Check.ThrowsAsync<MigrationLockedException>(() => NewHost(script2, First, NoWait).MigrateAsync(), "The lock is 9 minutes old, MigrationLease is 10.");
        Time.Advance(TimeSpan.FromMinutes(2));
        Check.Sequence([FirstMigration.Name], await NewHost(script2, First, NoWait).MigrateAsync(), "The lock is 11 minutes old, so the second instance takes it over.");
        Check.Equal("from 1", checkpoint, "It continues at the checkpoint of the first.");
        blocked.Continue();
        await Check.Capture(() => run1);

        Assert.True(saving is not null, "The first instance lost its lock, so its SaveCheckpointAsync must throw.");
        Check.Sequence([], await NewHost(new MigrationScript(), First, NoWait).MigrateAsync(), "The migration was completed by the second instance and stays so.");
    }

    [StorageFact]
    [Trait("Rule", "G-4")]
    public async Task An_instance_that_lost_its_lock_does_not_complete_its_migration()
    {
        var blocked = new Blocked();
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, blocked.RunAsync), FirstAndSecond).MigrateAsync();
        await blocked.Started;
        Time.Advance(Lease + TimeSpan.FromMinutes(1));
        var failing = NewHost(new MigrationScript().On(FirstMigration.Name, _ => throw new FormatException()), First, NoWait);
        await Check.ThrowsAsync<MigrationFailedException>(() => failing.MigrateAsync(), "The second instance takes the lock over, but its run fails.");

        blocked.Continue();
        await Check.Capture(() => run1);

        // The run of the first instance does not count any more, that of the second failed.
        Check.Sequence([FirstMigration.Name], (await NewHost(new MigrationScript(), First, NoWait).MigrateAsync()), "A third instance must run the migration again.");
    }

    [StorageFact]
    [Trait("Rule", "G-4")]
    public async Task A_checkpoint_extends_the_lock()
    {
        var (before, after) = (new Blocked(), new Blocked());
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, async context =>
        {
            await before.RunAsync(context);
            await context.SaveCheckpointAsync("x");
            await after.RunAsync(context);
        }), First).MigrateAsync();
        await before.Started;
        Time.Advance(TimeSpan.FromMinutes(9));
        before.Continue();
        await after.Started;

        Time.Advance(TimeSpan.FromMinutes(6));
        await Check.ThrowsAsync<MigrationLockedException>(() => NewHost(new MigrationScript(), First, NoWait).MigrateAsync(), "The migration started 15 minutes ago, but saved a checkpoint 6 minutes ago; MigrationLease is 10.");
        after.Continue();
        Check.Sequence([FirstMigration.Name], await run1, "The first instance keeps its lock and completes.");
    }

    [StorageFact]
    [Trait("Rule", "G-4")]
    public async Task The_start_of_the_next_migration_extends_the_lock()
    {
        var (first, second) = (new Blocked(), new Blocked());
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, first.RunAsync).On(SecondMigration.Name, second.RunAsync), FirstAndSecond).MigrateAsync();
        await first.Started;
        Time.Advance(TimeSpan.FromMinutes(9));
        first.Continue();
        await second.Started;

        Time.Advance(TimeSpan.FromMinutes(6));
        await Check.ThrowsAsync<MigrationLockedException>(() => NewHost(new MigrationScript(), FirstAndSecond, NoWait).MigrateAsync(), "The run started 15 minutes ago, but its second migration 6 minutes ago; MigrationLease is 10.");
        second.Continue();
        Check.Sequence([FirstMigration.Name, SecondMigration.Name], await run1, "The first instance keeps its lock and completes.");
    }

    [StorageFact]
    [Trait("Rule", "G-4")]
    public async Task A_waiting_instance_takes_the_lock_over_when_it_expires()
    {
        Env.TrackFlow();
        var blocked = new Blocked();
        var run1 = NewHost(new MigrationScript().On(FirstMigration.Name, blocked.RunAsync), First).MigrateAsync();
        await blocked.Started;

        var run2 = NewHost(new MigrationScript(), First, o => o.MigrationWait = TimeSpan.FromMinutes(30)).MigrateAsync();
        await AdvanceAsync(run2, TimeSpan.FromMinutes(9), TimeSpan.FromSeconds(10));
        Assert.False(run2.IsCompleted, $"The lock is 9 minutes old, MigrationLease is 10. {Outcome(run2)}");
        await AdvanceAsync(run2, TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(10), mustComplete: true);

        Assert.True(run2.IsCompleted, "The lock expired while the second instance was waiting, so it must take it over: the lock is 24 minutes old on the clock of the TimeProvider, MigrationLease is 10.");
        Check.Sequence([FirstMigration.Name], await run2, "The second instance runs the migration.");
        blocked.Continue();
        await Check.Capture(() => run1);
    }

    // G-5

    [StorageFact]
    [Trait("Rule", "G-5")]
    public async Task Reindex_adds_the_index_rows_of_records_written_before_the_index()
    {
        var store = Host<Member>(s => Member.DeclareWithoutIndexes(s)).Store<Member>();
        for (var team = 0; team < 3; team++)
        {
            await QueryTests.AddAllAsync(store.In($"t{team}"), Enumerable.Range(0, 40).Select(i => new Member($"t{team}", $"{i:D2}")
            {
                City = i % 4 == 0 ? null : $"City{i % 7}", Score = i % 5 == 0 ? null : i % 6, Email = i % 3 == 0 ? null : $" M{i}@x", Badge = i % 2 == 0 ? null : $"{i}", Passport = i % 3 == 0 ? $"P{team}-{i}" : null,
            }));
        }

        Check.Equal(120, await ReindexAsync(), "ReindexAsync returns the number of records read.");
        await MemberIndexes.AssertConsistentAsync(Host<Member>(Member.Declare), "After ReindexAsync of records written without indexes");
        var before = await SnapshotAsync();
        Check.Equal(120, await ReindexAsync(), "Second ReindexAsync.");
        Check.Sequence(before, await SnapshotAsync(), "Running ReindexAsync twice must change nothing.");

        var indexed = Host<Member>(Member.Declare).Store<Member>();
        await Check.ThrowsAsync<UniqueConstraintException>(() => indexed.AddAsync(new Member("t0", "new") { Badge = "1" }), "The unique index Badge is enforced for the old records.");
        Time.Advance(TimeSpan.FromDays(1));
        await Check.ThrowsAsync<UniqueConstraintException>(() => indexed.AddAsync(new Member("t9", "new") { Passport = "P1-3" }), "The global index Passport is enforced for the old records.");
    }

    [StorageFact]
    [Trait("Rule", "G-5")]
    public async Task Reindex_removes_orphans_and_corrects_outdated_rows()
    {
        var indexed = Host<Member>(Member.Declare).Store<Member>();
        for (var i = 0; i < 8; i++)
        {
            await indexed.AddAsync(new Member("t", $"{i}") { City = "Ulm", Score = i, Email = $"{i}@x", Badge = $"{i}", Passport = $"P{i}" });
        }

        // An instance that does not know the indexes changes and deletes records.
        var unaware = Host<Member>(s => Member.DeclareWithoutIndexes(s)).Store<Member>();
        await unaware.In("t").DeleteAsync("0");
        await unaware.In("t").DeleteAsync("1");
        await unaware.UpsertAsync(new Member("t", "2") { City = "Bonn", Score = -2, Badge = "0", Passport = "P1" });
        await unaware.UpsertAsync(new Member("t", "3"));
        await unaware.UpsertAsync(new Member("t", "4") { City = "Ulm", Score = 4, Email = "5@x", Badge = "5", Passport = "P5" });
        await unaware.UpsertAsync(new Member("t", "5") { City = "Ulm", Score = 5, Email = "4@x", Badge = "4", Passport = "P4" });
        Time.Advance(TimeSpan.FromDays(1));

        Check.Equal(6, await ReindexAsync(), "ReindexAsync returns the number of records read.");

        await MemberIndexes.AssertConsistentAsync(Host<Member>(Member.Declare), "After ReindexAsync with orphaned and outdated index rows and claims", exactRows: true, "0@x", "1@x", "P0", "P2");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Email")]
    [InlineData("Passport")]
    [Trait("Rule", "G-5")]
    public async Task Reindex_reports_existing_duplicates_of_a_unique_value(string index)
    {
        var store = Host<Member>(s => Member.DeclareWithoutIndexes(s)).Store<Member>();
        var member = new Member("t", "a") { Badge = index == "Badge" ? "1" : null, Email = index == "Email" ? "A@x" : null, Passport = index == "Passport" ? "P" : null };
        await store.AddAsync(member);
        await store.AddAsync(member with { Id = "b", Email = member.Email?.ToLowerInvariant(), Team = index == "Passport" ? "u" : "t" });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => ReindexAsync(), $"Two records share the value of {index}.");

        Check.Equal(index, exception.IndexName, "Index named by the exception.");
        Check.Equal(2, (await store.QueryAllPartitions().AllowScan().ToListAsync()).Count, "Both records are still there.");
    }

    [StorageFact]
    [Trait("Rule", "G-5")]
    public async Task Reindex_works_on_rows_from_before_the_library()
    {
        for (var i = 0; i < 5; i++)
        {
            await WriteRawAsync("team@example.com", $"{i}", ("City", $"City{i % 2}"), ("Score", i), ("Badge", $"{i}"), ("Passport", $"P{i}"), ("Legacy", "x"));
        }

        Check.Equal(5, await ReindexAsync(), "Records read; their rows have no columns Team and Id.");

        await MemberIndexes.AssertConsistentAsync(Host<Member>(Member.Declare), "After ReindexAsync of rows from before the library");
        Check.Equal("x", (await Raw.GetRowAsync(Table, "team@example.com", "3"))!.Columns.GetValueOrDefault("Legacy"), "Columns that belong to no property are kept.");
    }

    [StorageFact]
    [Trait("Rule", "G-5")]
    public async Task Reindex_does_not_touch_other_kinds()
    {
        var host = Host(s => s.AddShop(Table).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => Check.Equal(1, await c.ReindexAsync<Order>(), "Only the order is read."))).AddMigration<FirstMigration>());
        await host.Store<Order>().AddAsync(new Order("c", "o", "r"));
        var invoice = await host.Store<Invoice>().AddAsync(new Invoice("c", "i", "r"));

        await host.MigrateAsync();

        Check.Equal(invoice, await host.Store<Invoice>().In("c").FindByUniqueAsync("Reference", "r"), "The index of the other kind must stay.");
        Check.Equal("o", (await host.Store<Order>().In("c").FindByUniqueAsync("Reference", "r"))?.Value.Number, "The index of the reindexed kind.");
    }

    // G-7, G-8

    [StorageFact]
    [Trait("Rule", "G-7")]
    public async Task AddMigrationsOnStartup_runs_them_when_the_host_starts()
    {
        var script = new MigrationScript();

        await NewHost(script, s => s.AddMigration<FirstMigration>().AddMigrationsOnStartup()).StartAsync();

        Check.Sequence([FirstMigration.Name], script.Started, "Migrations run by the start.");
    }

    [StorageFact]
    [Trait("Rule", "G-7")]
    public async Task A_failing_migration_stops_the_start_of_the_host()
    {
        var host = NewHost(new MigrationScript().On(FirstMigration.Name, _ => throw new FormatException()), s => s.AddMigration<FirstMigration>().AddMigrationsOnStartup());

        await Check.ThrowsAsync<MigrationFailedException>(() => host.StartAsync(), "The exception must come out of the start.");
    }

    [StorageFact]
    [Trait("Rule", "G-8")]
    public async Task The_context_gives_access_to_stores_and_raw_rows()
    {
        Exception? unregistered = null;
        var script = new MigrationScript().On(FirstMigration.Name, async context =>
        {
            unregistered = await Check.Capture(() => Task.FromResult(context.Store<Booking>()));
            await context.Store<Note>().AddAsync(new Note("f", "a", "by the store"));
            var row = await context.Backend.GetRowAsync(Table, "f", "a");
            await context.Backend.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Insert, "f", "b", row!.Columns.Where(c => c.Key == "Text").ToDictionary())]);
        });
        var host = NewHost(script, s => s.AddMigration<FirstMigration>().AddStore<Note>(Table, Note.Declare));

        await host.MigrateAsync();

        Assert.True(unregistered is InvalidOperationException, $"Store<T>() for a type that is not registered must be an InvalidOperationException, not: {unregistered?.ToString() ?? "no exception"}");
        Check.Sequence(["a:by the store", "b:by the store"], (await host.Store<Note>().In("f").Query().ToListAsync()).Select(n => $"{n.Value.Id}:{n.Value.Text}"), "Record a was added with the store, b with the backend.");
    }

    [StorageFact]
    [Trait("Rule", "G-8")]
    public async Task State_is_kept_in_the_table_of_the_options()
    {
        await NewHost(new MigrationScript(), First).MigrateAsync();

        Assert.NotEmpty(await RawRowsAsync(Env.MigrationsTable));
        var script = new MigrationScript();
        Check.Sequence([FirstMigration.Name], await NewHost(script, First, o => o.MigrationsTable = Env.OtherTable).MigrateAsync(), "With another MigrationsTable there is no history yet.");
        Assert.NotEmpty(await RawRowsAsync(Env.OtherTable));
    }

    private static void NoWait(SentinelStorageOptions options) => options.MigrationWait = TimeSpan.Zero;

    private static string Outcome(Task<IReadOnlyList<string>> run) =>
        !run.IsCompleted ? "" : run.IsCompletedSuccessfully ? $"It returned [{string.Join(", ", run.Result)}]." : $"It failed with {run.Exception?.InnerException}";

    private TestHost NewHost(MigrationScript script, Action<IServiceCollection> migrations, Action<SentinelStorageOptions>? configure = null) =>
        Host(s =>
        {
            s.AddSingleton(script);
            migrations(s);
        }, o =>
        {
            o.MigrationLease = Lease;
            configure?.Invoke(o);
        });

    /// <summary>
    /// Advances the clock in steps until the task is complete or the time is over. Before every step the library is idle:
    /// an instance that waits for the lock has tried and waits on the clock for its next try, however slow the machine is.
    /// The clock of the test then stands still, so a task that <paramref name="mustComplete"/> gets real time to finish.
    /// </summary>
    private Task AdvanceAsync(Task task, TimeSpan time, TimeSpan? step = null, bool mustComplete = false) =>
        Env.AdvanceUntilAsync(task, time, step ?? TimeSpan.FromSeconds(1), mustComplete);

    /// <summary>Runs ReindexAsync in a new migration each time, without the MigrationFailedException around errors.</summary>
    private async Task<int> ReindexAsync()
    {
        var count = -1;
        Exception? error = null;
        var host = Host(
            s => s.AddStore<Member>(Table, Member.Declare).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(async () => count = await c.ReindexAsync<Member>()))).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        await host.MigrateAsync();
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }

        return count;
    }

    private async Task<IReadOnlyList<string>> SnapshotAsync() =>
        [.. (await RawRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{string.Join(";", r.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}")];

    /// <summary>A migration step that waits until the test lets it go on.</summary>
    private sealed class Blocked
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource go = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Continue() => go.TrySetResult();

        public Task RunAsync(IMigrationContext context)
        {
            started.TrySetResult();
            return go.Task;
        }
    }
}

public sealed class MigrationTests_Fake() : MigrationTests(new FakeEnvironment());

public sealed class MigrationTests_FakeWithShortPages() : MigrationTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class MigrationTests_Azurite() : MigrationTests(new AzuriteEnvironment());

/// <summary>SPEC G-4 and B-6: crashes and errors of the backend during migrations. Needs the faults of the fake.</summary>
[Trait("Area", "Migrations")]
public sealed class MigrationFaultTests() : FakeStorageTest
{
    [StorageFact]
    [Trait("Rule", "G-4")]
    public async Task A_crashed_instance_blocks_at_most_for_MigrationLease()
    {
        TestHost? crashing = null;
        crashing = NewHost(new MigrationScript().On(FirstMigration.Name, async context =>
        {
            await context.SaveCheckpointAsync("half");
            crashing!.Fake.CrashBefore(_ => true);
            await context.SaveCheckpointAsync("never");
        }));
        var exception = await Check.Capture(() => crashing.MigrateAsync());
        Check.NotNull(exception, "The process dies in the migration.");
        string? checkpoint = null;
        var script = new MigrationScript().On(FirstMigration.Name, c => Task.FromResult(checkpoint = c.Checkpoint));

        Time.Advance(TimeSpan.FromMinutes(9));
        await Check.ThrowsAsync<MigrationLockedException>(() => NewHost(script).MigrateAsync(), "The lock of the crashed instance is 9 minutes old, MigrationLease is 10.");
        Time.Advance(TimeSpan.FromMinutes(2));

        Check.Sequence([FirstMigration.Name], await NewHost(script).MigrateAsync(), "After MigrationLease another instance runs the migration.");
        Check.Equal("half", checkpoint, "The last checkpoint saved before the crash.");
    }

    [StorageFact]
    [Trait("Rule", "B-6")]
    public async Task Errors_of_the_backend_in_the_runner_pass_through()
    {
        var host = NewHost(new MigrationScript());
        var error = new Azure.RequestFailedException(503, "busy");
        host.Fake.FailBefore(_ => true, error);

        var exception = await Check.ThrowsAsync<Azure.RequestFailedException>(() => host.MigrateAsync(), "The first backend call fails, before any migration ran.");

        Assert.Same(error, exception);
    }

    private TestHost NewHost(MigrationScript script) =>
        Host(s => s.AddSingleton(script).AddMigration<FirstMigration>(), o => o.MigrationWait = TimeSpan.Zero);
}
