namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC R-2 to R-6 with B-6 to B-8: sequences under contention, faults and cancellation, and what they read and write.</summary>
[Trait("Area", "Sequences")]
public sealed class SequenceFaultTests() : FakeStorageTest
{
    private TestHost Instance() => Host(_ => { });

    private Func<BackendCall, bool> SequenceWrite => c => c.Kind == CallKind.Execute && c.Target == Env.CountersTable && c.PartitionKey!.StartsWith("~s,", StringComparison.Ordinal);

    // R-3

    [StorageTheory]
    [InlineData("NextAsync")]
    [InlineData("ReserveAsync")]
    [InlineData("EnsureAtLeastAsync")]
    [Trait("Rule", "R-3")]
    public async Task A_call_that_loses_more_than_50_times_in_a_row_throws_SequenceBusyException_and_uses_nothing(string call)
    {
        var host = Instance();
        var other = Instance().Sequences();
        var changes = 0;

        // Another instance takes a value just before every write of this one.
        host.Fake.RunBefore(SequenceWrite, async () =>
        {
            await other.NextAsync("busy");
            changes++;
        }, times: int.MaxValue);
        var exception = await Check.ThrowsAsync<SequenceBusyException>(() => call switch
        {
            "NextAsync" => host.Sequences().NextAsync("busy", "op"),
            "ReserveAsync" => host.Sequences().ReserveAsync("busy", 5),
            _ => host.Sequences().EnsureAtLeastAsync("busy", long.MaxValue),
        }, $"{call}: every write finds the sequence changed by another instance.");

        Check.Equal("busy", exception.Name, "Name of the exception.");
        Check.Equal(51, changes, $"SequenceBusyException after 51 lost attempts: the first and 50 repetitions. Calls:\n{host.Fake.Log}");
        Check.Equal((long)changes, await other.GetAsync("busy"), "Only the values of the other instance were used.");
        if (call == "NextAsync")
        {
            Check.Equal(changes + 1L, await other.NextAsync("busy", "op"), "The operation id was not recorded: a repetition is a new call.");
        }
    }

    [StorageFact]
    [Trait("Rule", "R-3")]
    public async Task Fifty_conflicts_in_a_row_are_still_repeated()
    {
        var host = Instance();
        var other = Instance().Sequences();
        host.Fake.RunBefore(SequenceWrite, async () => await other.ReserveAsync("s", 2), times: 50);

        Check.Equal(101L, await host.Sequences().NextAsync("s"), "After 50 conflicts with reservations of 2 the call succeeds with the value after them.");
        Check.Equal(101L, await other.GetAsync("s"), "Value.");
    }

    [StorageFact]
    [Trait("Rule", "R-3")]
    [Trait("Rule", "R-6")]
    public async Task Without_contention_a_call_is_one_read_and_one_conditional_write()
    {
        var host = Instance();
        var sequences = host.Sequences();
        await sequences.NextAsync("s");

        host.Fake.ClearLog();
        await sequences.NextAsync("s");
        Check.Sequence([CallKind.Get, CallKind.Execute], host.Fake.Calls.Select(c => c.Kind), $"NextAsync. Calls:\n{host.Fake.Log}");
        Check.Equal(RowOperationKind.Replace, host.Fake.Calls[1].Operations.Single().Kind, "A conditional replace of the value.");
        Assert.NotEqual(Azure.ETag.All, host.Fake.Calls[1].Operations.Single().IfMatch!.Value);

        host.Fake.ClearLog();
        await sequences.ReserveAsync("s", 10, "op");
        Check.Sequence([CallKind.Get, CallKind.Get, CallKind.Execute], host.Fake.Calls.Select(c => c.Kind), $"ReserveAsync with an operation id reads the id first. Calls:\n{host.Fake.Log}");
        Check.Equal(2, host.Fake.Calls[2].Operations.Count, "R-4: the id is recorded in the same batch as the value.");

        host.Fake.ClearLog();
        await sequences.GetAsync("s");
        Check.Sequence([CallKind.Get], host.Fake.Calls.Select(c => c.Kind), "GetAsync is one point read.");

        host.Fake.ClearLog();
        await sequences.EnsureAtLeastAsync("s", 5);
        Check.Sequence([CallKind.Get], host.Fake.Calls.Select(c => c.Kind), "EnsureAtLeastAsync below the value only reads.");
    }

    // R-4, B-6, B-8

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [Trait("Rule", "R-4")]
    [Trait("Rule", "B-6")]
    public async Task Without_an_operation_id_the_exception_passes_through_and_a_lost_answer_leaves_a_gap(string fault)
    {
        var host = Instance();
        var error = new InvalidDataException("injected");
        if (fault == "failure")
        {
            host.Fake.FailBefore(SequenceWrite, error);
        }
        else
        {
            host.Fake.FailAfter(SequenceWrite, error);
        }

        var exception = await Check.ThrowsAsync<InvalidDataException>(() => host.Sequences().NextAsync("s"), $"The write fails ({fault}).");

        Assert.Same(error, exception);
        Check.Equal(fault == "failure" ? 1L : 2L, await host.Sequences().NextAsync("s"),
            fault == "failure" ? "Nothing was written: the next call gets 1." : "The lost write used value 1; the next call gets 2, never 1 again.");
    }

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [InlineData("rejection reported for a write that took effect")]
    [Trait("Rule", "R-4")]
    [Trait("Rule", "B-8")]
    public async Task With_an_operation_id_the_caller_repeats_a_failed_call_and_gets_values_without_gaps(string fault)
    {
        var host = Instance();
        var sequences = host.Sequences();
        await sequences.NextAsync("s");
        Exception error = fault == "rejection reported for a write that took effect" ? new RowOperationException(412, 0) : new InvalidDataException("injected");
        if (fault == "failure")
        {
            host.Fake.FailBefore(SequenceWrite, error);
        }
        else
        {
            host.Fake.FailAfter(SequenceWrite, error);
        }

        SequenceRange? range = null;
        for (var attempt = 0; range is null && attempt < 3; attempt++)
        {
            try
            {
                range = await sequences.ReserveAsync("s", 3, "import-7");
            }
            catch (InvalidDataException)
            {
            }
        }

        Check.Equal(new SequenceRange(2, 4), range, $"The values after 1, once ({fault}). Calls:\n{host.Fake.Log}");
        Check.Equal(5L, await Instance().Sequences().NextAsync("s"), "No value was used twice and none was skipped.");
    }

    [StorageTheory]
    [InlineData("NextAsync")]
    [InlineData("EnsureAtLeastAsync")]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_call_throws_OperationCanceledException_and_uses_nothing(string call)
    {
        var host = Instance();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(
            () => call == "NextAsync" ? host.Sequences().NextAsync("s", cancellationToken: cancellation.Token) : host.Sequences().EnsureAtLeastAsync("s", 9, cancellation.Token),
            "Cancelled before the call.");

        Check.Equal(0L, await host.Sequences().GetAsync("s"), "Nothing was written.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task Cancellation_between_conflicts_stops_the_repetitions()
    {
        var host = Instance();
        var other = Instance().Sequences();
        using var cancellation = new CancellationTokenSource();
        host.Fake.RunBefore(SequenceWrite, async () =>
        {
            await other.NextAsync("s");
            await cancellation.CancelAsync();
        });

        await Check.ThrowsAsync<OperationCanceledException>(() => host.Sequences().NextAsync("s", cancellationToken: cancellation.Token), "The caller cancels during a conflict.");

        Check.Equal(1L, await other.GetAsync("s"), "Only the value of the other instance was used.");
    }

    // R-5

    [StorageFact]
    [Trait("Rule", "R-5")]
    public async Task EnsureAtLeast_that_loses_against_a_higher_value_does_not_lower_it()
    {
        var host = Instance();
        var other = Instance().Sequences();
        host.Fake.RunBefore(SequenceWrite, async () => await other.EnsureAtLeastAsync("s", 500));

        Check.Equal(500L, await host.Sequences().EnsureAtLeastAsync("s", 100), "Another instance raised it to 500 in between: 100 is reached already.");
        Check.Equal(500L, await other.GetAsync("s"), "Not lowered to 100.");
    }

    [StorageFact]
    [Trait("Rule", "R-5")]
    public async Task EnsureAtLeast_that_loses_against_a_Next_still_reaches_its_value()
    {
        var host = Instance();
        var other = Instance().Sequences();
        host.Fake.RunBefore(SequenceWrite, async () => await other.NextAsync("s"));

        Check.Equal(100L, await host.Sequences().EnsureAtLeastAsync("s", 100), "Another instance took value 1 in between; the sequence is still raised to 100.");
        Check.Equal(101L, await other.NextAsync("s"), "The next value comes after 100.");
    }

    // R-6

    [StorageFact]
    [Trait("Rule", "R-6")]
    public async Task Two_purges_at_once_remove_every_id_once_and_read_only_the_sequence()
    {
        var host = Instance();
        var other = Instance().Sequences();
        for (var i = 0; i < 150; i++)
        {
            await host.Sequences().NextAsync("s", $"id-{i}");
        }

        await host.Sequences().NextAsync("t", "id-0");
        Time.Advance(TimeSpan.FromMinutes(1));
        var parallel = 0;
        host.Fake.RunBefore(SequenceWrite, async () => parallel = await other.PurgeOperationIdsAsync("s", Time.GetUtcNow()));
        host.Fake.ClearLog();

        var purged = await host.Sequences().PurgeOperationIdsAsync("s", Time.GetUtcNow());

        Check.Equal(150, purged + parallel, $"Together they removed each of the 150 ids once ({purged} and {parallel}).");
        Check.Equal(1L, await host.Sequences().NextAsync("t", "id-0"), "The id of the other sequence stays.");
        Assert.All(host.Fake.Calls.Where(c => c.Kind == CallKind.Execute), c => Assert.StartsWith("~s,s", c.PartitionKey));
    }
}
