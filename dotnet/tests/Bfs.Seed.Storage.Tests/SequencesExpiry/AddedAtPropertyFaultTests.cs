using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC N-11 to N-13 with N-7, N-10 and B-8: moves and creations with a given time under faults, crashes and races.</summary>
[Trait("Area", "Newest first")]
public sealed class AddedAtPropertyFaultTests() : FakeStorageTest
{
    private static readonly DateTimeOffset Old = new(2025, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static bool IsListing(BackendCall call) => call.Kind == CallKind.Execute && call.PartitionKey!.StartsWith("~n(", StringComparison.Ordinal);

    private static bool IsRecordBatch(BackendCall call) => call.IsRecordWrite;

    private TestHost Instance() => Host<Occurrence>(Occurrence.Declare);

    private async Task<string[]> NewestAsync(TestHost host) =>
        [.. (await host.Store<Occurrence>().QueryAllPartitions().NewestFirst().AllowScan().ToListAsync()).Select(Occurrence.Name)];

    private async Task<int> ListingsAsync() => (await RawRowsAsync()).Count(r => r.PartitionKey.StartsWith("~n(", StringComparison.Ordinal));

    private async Task<TestHost> SeedAsync()
    {
        var host = Instance();
        await host.Store<Occurrence>().AddAsync(new Occurrence("p", "1", Old.AddDays(1)));
        await host.Store<Occurrence>().AddAsync(new Occurrence("q", "2", Old.AddDays(2)));
        return host;
    }

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [Trait("Rule", "N-13")]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "B-8")]
    public async Task A_move_that_fails_or_loses_its_answer_leaves_the_record_found_once_at_the_place_it_has(string fault)
    {
        var host = await SeedAsync();
        var error = new InvalidDataException("injected");
        if (fault == "failure")
        {
            host.Fake.FailBefore(IsRecordBatch, error);
        }
        else
        {
            host.Fake.FailAfter(IsRecordBatch, error);
        }

        await Check.ThrowsAsync<InvalidDataException>(() => host.Store<Occurrence>().In("p").ModifyAsync("1", e => e with { OccurredAt = Old.AddDays(5) }), fault);

        var other = Instance();
        Check.Sequence(fault == "failure" ? ["q/2", "p/1"] : ["p/1", "q/2"], await NewestAsync(other), $"After the {fault}, p/1 is found once, at its {(fault == "failure" ? "old" : "new")} place. Calls:\n{host.Fake.Log}");
        Check.Equal(2, await ListingsAsync(), "The row of N-7 that the record does not use was removed.");
    }

    [StorageFact]
    [Trait("Rule", "N-13")]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "N-9")]
    public async Task A_crash_between_the_new_row_of_N7_and_the_move_leaves_a_row_that_queries_skip_and_ReindexAsync_removes()
    {
        var host = await SeedAsync();
        host.Fake.CrashAfter(IsListing);

        await Check.ThrowsAsync<SimulatedCrashException>(() => host.Store<Occurrence>().In("p").ModifyAsync("1", e => e with { OccurredAt = Old.AddDays(5) }), "The process dies after writing the new row.");

        var other = Instance();
        Check.Sequence(["q/2", "p/1"], await NewestAsync(other), "p/1 is found once, at its old place; the new row is skipped.");
        Check.Sequence(["q/2", "p/1"], (await other.Store<Occurrence>().LatestAsync(1)).Items.Select(Occurrence.Name).Concat((await other.Store<Occurrence>().LatestAsync(5, (await other.Store<Occurrence>().LatestAsync(1)).Cursor)).Items.Select(Occurrence.Name)), "Also in pages.");
        Check.Equal(3, await ListingsAsync(), "The leftover row is still there.");

        await other.Store<Occurrence>().In("p").ModifyAsync("1", e => e with { OccurredAt = Old.AddDays(5) });
        Check.Sequence(["p/1", "q/2"], await NewestAsync(other), "Moved by the next write.");
        Check.Equal(2, await ReindexAsync(), "ReindexAsync counts both records.");
        Check.Equal(2, await ListingsAsync(), "ReindexAsync removed the leftover row.");
    }

    [StorageFact]
    [Trait("Rule", "N-11")]
    [Trait("Rule", "N-7")]
    public async Task Two_instances_upserting_the_same_new_record_with_the_same_time_list_it_once()
    {
        var first = Instance();
        var second = Instance();
        var entry = new Occurrence("p", "1", Old);
        Stored<Occurrence>? upserted = null;
        first.Fake.RunBefore(IsRecordBatch, async () => upserted = await second.Store<Occurrence>().UpsertAsync(entry with { Text = "second" }));

        await first.Store<Occurrence>().UpsertAsync(entry with { Text = "first" });

        Check.Sequence(["p/1"], await NewestAsync(Instance()), $"The record once. Calls:\n{first.Fake.Log}");
        Check.Equal(Old, (await Instance().Store<Occurrence>().LatestAsync(1)).Items[0].AddedAt, "AddedAt is the given time, not one of the clock.");
        Check.Equal(Old, upserted?.AddedAt, "Also for the instance whose row of N-7 met the one of the other: it takes the row over and keeps the time.");
        Check.Equal(1, await ListingsAsync(), "One row of N-7.");
        await first.Store<Occurrence>().In("p").DeleteAsync("1");
        Check.Equal(0, await ListingsAsync(), "Deleting removes it.");
    }

    [StorageFact]
    [Trait("Rule", "N-11")]
    [Trait("Rule", "N-7")]
    public async Task Two_instances_adding_records_with_the_same_time_list_both()
    {
        var first = Instance();
        var second = Instance();
        first.Fake.RunBefore(IsListing, async () => await second.Store<Occurrence>().AddAsync(new Occurrence("q", "1", Old)));

        await first.Store<Occurrence>().AddAsync(new Occurrence("p", "1", Old));

        Check.Sequence(["p/1", "q/1"], await NewestAsync(Instance()), "Both, in partition order.");
        Check.Equal(2, await ListingsAsync(), "Two rows of N-7.");
    }

    [StorageFact]
    [Trait("Rule", "N-10")]
    [Trait("Rule", "N-11")]
    public async Task Add_needs_one_write_without_acrossPartitions_and_two_with_it()
    {
        var partitions = Host<Occurrence>(Occurrence.DeclareInPartitions);
        await partitions.Store<Occurrence>().AddAsync(new Occurrence("p", "1", Old));
        Check.Sequence([CallKind.Execute], partitions.Fake.Calls.Select(c => c.Kind), $"W-2, N-10: one batch. Calls:\n{partitions.Fake.Log}");

        var across = Host<Occurrence>(s => s.Partition(e => e.Stream).Key(e => e.Id).TrackAddedAt(e => e.OccurredAt, acrossPartitions: true));
        await across.Store<Occurrence>().AddAsync(new Occurrence("p", "2", Old));
        Check.Sequence(["~n()", "p"], across.Fake.Calls.Where(c => c.Kind == CallKind.Execute).Select(c => c.PartitionKey), $"N-7: two writes, the row of N-7, then the record. Calls:\n{across.Fake.Log}");
    }

    private async Task<int> ReindexAsync()
    {
        var count = 0;
        var migrations = Env.NewTable();
        await using var host = new TestHost(Env, Time, s =>
        {
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async context => count = await context.ReindexAsync<Occurrence>()));
            s.AddStore<Occurrence>(Table, Occurrence.Declare);
            s.AddMigration<FirstMigration>();
        }, o => o.MigrationsTable = migrations);
        await host.MigrateAsync();
        return count;
    }
}
