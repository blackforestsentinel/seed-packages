using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC S: sequences, on the fakes and on Azurite, across instances.</summary>
[Trait("Area", "Sequences")]
public abstract class SequenceTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected TestHost Instance() => Host(_ => { });

    protected ISequences Sequences() => Instance().Sequences();

    // R-1

    public static TheoryData<string> Names => new()
    {
        "tb-",
        "a/b\\c#d?e",
        "line\nbreak\u0001",
        "Größe 😀",
        "it's \"q\" | ~ %2F",
        " ",
        "~",
        new string('n', 100),
        new string('ü', 100),
    };

    [StorageTheory, MemberData(nameof(Names))]
    [Trait("Rule", "R-1")]
    [Trait("Rule", "R-2")]
    public async Task Names_may_contain_any_characters_and_up_to_100_of_them(string name)
    {
        var sequences = Sequences();

        Check.Equal(1L, await sequences.NextAsync(name), "The first value of a sequence never used.");
        Check.Equal(2L, await Sequences().NextAsync(name), "Another instance goes on with the same sequence.");
        Check.Equal(2L, await Sequences().GetAsync(name), "GetAsync shows the last value handed out.");
    }

    [StorageFact]
    [Trait("Rule", "R-1")]
    public async Task Names_are_case_sensitive_and_sequences_are_independent()
    {
        var sequences = Sequences();
        await sequences.ReserveAsync("customers", 5);

        Check.Equal(1L, await sequences.NextAsync("Customers"), "Another case is another sequence.");
        Check.Equal(1L, await sequences.NextAsync("customers "), "A trailing space is another sequence.");
        Check.Equal(1L, await sequences.NextAsync("projects-2027"), "Another name.");
        Check.Equal(6L, await sequences.NextAsync("customers"), "The first sequence goes on after its five values.");
    }

    public static TheoryData<string?, string> InvalidNames => new()
    {
        { null, "null" },
        { "", "empty" },
        { new string('n', 101), "101 characters" },
    };

    [StorageTheory, MemberData(nameof(InvalidNames))]
    [Trait("Rule", "R-1")]
    public async Task An_invalid_name_is_an_ArgumentException_for_every_call(string? name, string what)
    {
        var sequences = Sequences();
        await Check.ThrowsAsync<ArgumentException>(() => sequences.NextAsync(name!), $"NextAsync, name {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => sequences.ReserveAsync(name!, 2), $"ReserveAsync, name {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => sequences.GetAsync(name!), $"GetAsync, name {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => sequences.EnsureAtLeastAsync(name!, 5), $"EnsureAtLeastAsync, name {what}.");
        await Check.ThrowsAsync<ArgumentException>(() => sequences.PurgeOperationIdsAsync(name!, Time.GetUtcNow()), $"PurgeOperationIdsAsync, name {what}.");
    }

    [StorageFact]
    [Trait("Rule", "R-1")]
    public async Task Invalid_operation_ids_counts_and_values_are_ArgumentExceptions_and_use_nothing()
    {
        var sequences = Sequences();
        await Check.ThrowsAsync<ArgumentException>(() => sequences.NextAsync("s", ""), "An empty operation id.");
        await Check.ThrowsAsync<ArgumentException>(() => sequences.NextAsync("s", new string('o', 101)), "An operation id of 101 characters.");
        await Check.ThrowsAsync<ArgumentException>(() => sequences.ReserveAsync("s", 2, new string('o', 101)), "ReserveAsync with an operation id of 101 characters.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => sequences.ReserveAsync("s", 0), "A count of 0.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => sequences.ReserveAsync("s", -1), "A negative count.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => sequences.EnsureAtLeastAsync("s", -1), "A negative value.");

        Check.Equal(0L, await sequences.GetAsync("s"), "None of the invalid calls used a value.");
        Check.Equal(1L, await sequences.NextAsync("s", new string('o', 100)), "An operation id of 100 characters is valid.");
    }

    // R-2

    [StorageFact]
    [Trait("Rule", "R-2")]
    public async Task A_sequence_never_used_has_value_0_and_reading_it_uses_nothing()
    {
        var sequences = Sequences();

        Check.Equal(0L, await sequences.GetAsync("never"), "Value of a sequence never used.");
        Check.Equal(0L, await sequences.GetAsync("never"), "Reading twice changes nothing.");
        Check.Equal(1L, await sequences.NextAsync("never"), "The first value is still 1.");
    }

    [StorageFact]
    [Trait("Rule", "R-2")]
    public async Task Reserve_hands_out_consecutive_values_after_the_last_one()
    {
        var sequences = Sequences();
        await sequences.NextAsync("import");

        var range = await sequences.ReserveAsync("import", 50);

        Check.Equal(new SequenceRange(2, 51), range, "Fifty values after value 1.");
        Check.Equal(50L, range.Count, "Count of the range.");
        Check.Equal(new SequenceRange(52, 52), await sequences.ReserveAsync("import", 1), "A range of one value.");
        Check.Equal(53L, await sequences.NextAsync("import"), "NextAsync goes on behind the ranges.");
        Check.Equal(53L, await sequences.GetAsync("import"), "The last value handed out.");
    }

    [StorageFact]
    [Trait("Rule", "R-2")]
    public async Task Values_up_to_long_MaxValue_are_handed_out_and_one_more_is_an_InvalidOperationException()
    {
        var sequences = Sequences();
        await sequences.EnsureAtLeastAsync("big", long.MaxValue - 3);

        Check.Equal(new SequenceRange(long.MaxValue - 2, long.MaxValue - 1), await sequences.ReserveAsync("big", 2), "Two values below the maximum.");
        await Check.ThrowsAsync<InvalidOperationException>(() => sequences.ReserveAsync("big", 2), "Two more would exceed long.MaxValue.");
        Check.Equal(long.MaxValue - 1, await sequences.GetAsync("big"), "The refused reservation wrote nothing.");
        Check.Equal(long.MaxValue, await sequences.NextAsync("big"), "Exactly the maximum is the last value.");
        await Check.ThrowsAsync<InvalidOperationException>(() => sequences.NextAsync("big"), "Nothing after long.MaxValue.");
        Check.Equal(long.MaxValue, await sequences.GetAsync("big"), "Still the maximum.");
    }

    [StorageFact]
    [Trait("Rule", "R-2")]
    [Trait("Rule", "R-3")]
    public async Task Parallel_calls_on_several_instances_never_hand_out_a_value_twice()
    {
        // Real contention on Azurite: eight instances draw at once, singles and ranges mixed.
        var instances = Enumerable.Range(0, 8).Select(_ => Sequences()).ToList();

        var ranges = await Task.WhenAll(Enumerable.Range(0, 48).Select(async i =>
        {
            var sequences = instances[i % instances.Count];
            if (i % 3 == 0)
            {
                return await sequences.ReserveAsync("tb-", 3);
            }

            var value = await sequences.NextAsync("tb-");
            return new SequenceRange(value, value);
        }));
        var values = ranges.SelectMany(r => Enumerable.Range(0, (int)r.Count).Select(o => r.First + o)).ToList();

        Check.Equal(values.Count, values.Distinct().Count(), "No value is handed out twice.");
        Check.Sequence(Enumerable.Range(1, 16 * 3 + 32).Select(v => (long)v), values.Order(), "Without faults the values have no gaps: 16 ranges of 3 and 32 single values.");
        Check.Equal(80L, await Sequences().GetAsync("tb-"), "The last value.");
    }

    // R-4

    [StorageFact]
    [Trait("Rule", "R-4")]
    public async Task A_repeated_call_with_its_operation_id_returns_the_same_values()
    {
        var sequences = Sequences();
        var first = await sequences.ReserveAsync("orders", 3, "import-1");
        await sequences.NextAsync("orders");

        Check.Equal(first, await Sequences().ReserveAsync("orders", 3, "import-1"), "Another instance repeats the call: the same range.");
        Check.Equal(first, await sequences.ReserveAsync("orders", 7, "import-1"), "Whatever count the repetition asks for.");
        Check.Equal(first.First, await sequences.NextAsync("orders", "import-1"), "NextAsync with the id returns the first value of the recorded range.");
        Check.Equal(4L, await sequences.GetAsync("orders"), "The repetitions used no value.");
        Check.Equal(5L, await sequences.NextAsync("orders", "import-2"), "Another id is a new call.");
        Check.Equal(1L, await sequences.NextAsync("other", "import-1"), "The same id on another sequence is a new call.");
    }

    // R-5

    [StorageFact]
    [Trait("Rule", "R-5")]
    public async Task EnsureAtLeast_raises_but_never_lowers_and_can_be_repeated()
    {
        var sequences = Sequences();

        Check.Equal(105L, await sequences.EnsureAtLeastAsync("tb-", 105), "Raised from 0 to 105 (migrated ids up to tb-105).");
        Check.Equal(105L, await Sequences().EnsureAtLeastAsync("tb-", 105), "Repeated: nothing changes.");
        Check.Equal(105L, await sequences.EnsureAtLeastAsync("tb-", 7), "A lower value does not lower it.");
        Check.Equal(105L, await sequences.EnsureAtLeastAsync("tb-", 0), "Zero changes nothing.");
        Check.Equal(106L, await sequences.NextAsync("tb-"), "The next value comes after the migrated ids.");
        Check.Equal(106L, await sequences.EnsureAtLeastAsync("tb-", 106), "Exactly the current value: no change.");
        Check.Equal(107L, await sequences.EnsureAtLeastAsync("tb-", 107), "One above: raised by one.");
        Check.Equal(0L, await sequences.EnsureAtLeastAsync("fresh", 0), "Zero on a sequence never used.");
    }

    [StorageFact]
    [Trait("Rule", "R-5")]
    public async Task Concurrent_EnsureAtLeast_and_Next_neither_overshoot_nor_repeat()
    {
        // The counter workaround (read, then add the difference) overshoots when two instances seed at once.
        var instances = Enumerable.Range(0, 6).Select(_ => Sequences()).ToList();

        var results = await Task.WhenAll(instances.Select(s => s.EnsureAtLeastAsync("tb-", 105)));

        Check.Sequence(Enumerable.Repeat(105L, 6), results, "Every instance reports 105.");
        Check.Equal(105L, await Sequences().GetAsync("tb-"), "Exactly 105, not more.");

        var mixed = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i => i % 2 == 0
            ? -await instances[i % 6].EnsureAtLeastAsync("tb-", 110)
            : await instances[i % 6].NextAsync("tb-")));
        var handedOut = mixed.Where(v => v > 0).ToList();
        Check.Equal(6, handedOut.Distinct().Count(), "Six distinct values while others raise the sequence.");
        Assert.True(handedOut.All(v => v > 105), $"Values come after the seeded 105: {string.Join(", ", handedOut)}");
        Assert.True(mixed.Where(v => v < 0).All(v => -v >= 110), "EnsureAtLeastAsync returns at least the value asked for.");
    }

    // R-6

    [StorageFact]
    [Trait("Rule", "R-6")]
    public async Task Purging_operation_ids_forgets_only_those_recorded_before_the_time()
    {
        var sequences = Sequences();
        var old = await sequences.NextAsync("orders", "old");
        Time.Advance(TimeSpan.FromDays(2));
        var recent = await sequences.NextAsync("orders", "recent");
        await sequences.NextAsync("other", "old");

        Check.Equal(1, await sequences.PurgeOperationIdsAsync("orders", Time.GetUtcNow().AddDays(-1)), "One id of the sequence was recorded before the time.");

        Check.Equal(recent, await sequences.NextAsync("orders", "recent"), "The recent id is still known.");
        Check.Equal(1L, await sequences.NextAsync("other", "old"), "Ids of other sequences are untouched.");
        Assert.NotEqual(old, await sequences.NextAsync("orders", "old"));
        Check.Equal(0, await sequences.PurgeOperationIdsAsync("never", Time.GetUtcNow()), "A sequence never used has nothing to purge.");
        Check.Equal(3L, await sequences.GetAsync("orders"), "Purging uses no value; the forgotten id was a new call.");
    }

    [StorageFact]
    [Trait("Rule", "R-6")]
    public async Task Purging_more_than_100_operation_ids_works_in_several_batches()
    {
        var sequences = Sequences();
        for (var i = 0; i < 230; i++)
        {
            await sequences.NextAsync("bulk", $"id-{i}");
        }

        Time.Advance(TimeSpan.FromSeconds(1));

        Check.Equal(230, await sequences.PurgeOperationIdsAsync("bulk", Time.GetUtcNow()), "All 230 ids.");
        Check.Equal(0, await sequences.PurgeOperationIdsAsync("bulk", Time.GetUtcNow()), "Purging again finds nothing.");
        Check.Equal(230L, await sequences.GetAsync("bulk"), "The value stays.");
    }

    [StorageFact]
    [Trait("Rule", "R-1")]
    [Trait("Rule", "C-9")]
    public async Task Sequences_and_counters_share_the_table_without_touching_each_other()
    {
        var host = Instance();
        var sequences = host.Sequences();
        await sequences.ReserveAsync("images", 5, "op");
        await host.Counters.AddAsync(new CounterKey("images", "", CounterWindow.Day), 3);
        await host.Counters.AddAsync(new CounterKey("images", ""), 4);
        Time.Advance(TimeSpan.FromDays(3));

        await host.Counters.PurgeAsync("images", Time.GetUtcNow());

        Check.Equal(5L, await sequences.GetAsync("images"), "The counter purge leaves the sequence of the same name alone.");
        Check.Equal(new SequenceRange(1, 5), await sequences.ReserveAsync("images", 5, "op"), "Its operation id too.");
        Check.Equal(4L, await host.Counters.GetAsync(new CounterKey("images", "")), "The Total counter of the same name is another thing.");
    }
}

public static class SequenceHosts
{
    public static ISequences Sequences(this TestHost host) => host.Services.GetRequiredService<ISequences>();
}

public sealed class SequenceTests_Fake() : SequenceTests(new FakeEnvironment());

[Trait("Category", "Azurite")]
public sealed class SequenceTests_Azurite() : SequenceTests(new AzuriteEnvironment());
