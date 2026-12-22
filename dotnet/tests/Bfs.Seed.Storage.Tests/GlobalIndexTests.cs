using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC I-10 to I-16: claims of global unique values, crashes and races. Needs the faults of the fake.</summary>
[Trait("Area", "Indexes")]
public sealed class GlobalIndexTests() : FakeStorageTest
{
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static Func<BackendCall, bool> RecordWrite => c => c.IsRecordWrite;

    private static Func<BackendCall, bool> ClaimWrite => c => c.IsClaimWrite;

    [StorageFact]
    [Trait("Rule", "I-10")]
    public async Task Claims_are_rows_in_reserved_partitions_of_the_same_table()
    {
        var host = Host<Member>(s => Member.DeclareWithoutIndexes(s).UniqueIndex(x => x.Passport, IndexScope.Global));

        await host.Store<Member>().AddAsync(Holder("a", "P"));

        Check.Sequence([Table.ToLowerInvariant()], Storage.TableNames.Select(t => t.ToLowerInvariant()), "Claims are in the table of the records.");
        Check.Equal(1, Storage.Rows(Table).Count(r => !r.PartitionKey.StartsWith('~')), "Rows outside of reserved partitions in a store with a global index only: the record.");
        Assert.True(Storage.Rows(Table).Any(r => r.PartitionKey.StartsWith('~')), "There must be a claim in a partition whose key starts with ~.");
    }

    [StorageFact]
    [Trait("Rule", "I-10")]
    public async Task The_claim_is_written_first_then_the_record_then_the_old_claim_is_released()
    {
        var host = NewHost();
        var added = await host.Store<Member>().AddAsync(Holder("a", "P1"));
        AssertOrder("AddAsync", releases: false);

        await host.Store<Member>().ReplaceAsync(added.Value with { Passport = "P2" }, added.ETag);
        AssertOrder("ReplaceAsync with another value", releases: true);

        void AssertOrder(string what, bool releases)
        {
            var writes = host.Fake.Calls.Where(c => c.Kind == CallKind.Execute).ToList();
            var record = writes.FindIndex(c => c.IsRecordWrite);
            Assert.True(writes.FindIndex(c => c.IsClaimWrite) is >= 0 and var claim && claim < record, $"{what} must write the claim before the record. Calls:\n{host.Fake.Log}");
            if (releases)
            {
                Assert.True(writes.FindLastIndex(c => c.IsClaimWrite) > record, $"{what}: the claim of the old value is released after the record was written. Calls:\n{host.Fake.Log}");
            }

            host.Fake.ClearLog();
        }
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "I-13")]
    [Trait("Rule", "I-15")]
    public async Task After_a_crash_between_claim_and_record_the_value_is_taken_until_the_claim_times_out(string write)
    {
        var (crashing, other) = (NewHost(), NewHost());
        if (write is "ReplaceAsync" or "ModifyAsync")
        {
            await other.Store<Member>().AddAsync(Holder("a", null));
        }

        crashing.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => WriteAsync(crashing, write, Holder("a", "P")), $"The process dies in {write} after the claim, before the record.");

        Check.Null(await other.Store<Member>().FindByUniqueAsync("Passport", "P"), "The record was not written, so the leftover claim must not show.");
        Time.Advance(ClaimTimeout - Second);
        await AssertTakenAsync(other, Holder("b", "P") with { Team = "u" }, "The leftover claim is a second younger than ClaimTimeout.");
        Time.Advance(Second * 2);
        await other.Store<Member>().AddAsync(Holder("b", "P") with { Team = "u" });

        Check.Equal("b", (await other.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "After ClaimTimeout another record takes the value over.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => NewHost().Store<Member>().UpsertAsync(Holder("a", "P")), "The value belongs to record b now; the record that crashed comes too late.");
        await MemberIndexes.AssertConsistentAsync(other, "After taking a leftover claim over");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    public async Task ClaimTimeout_can_be_configured()
    {
        var (crashing, other) = (NewHost(), Host<Member>(Member.Declare, o => o.ClaimTimeout = TimeSpan.FromSeconds(30)));
        crashing.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => crashing.Store<Member>().AddAsync(Holder("a", "P")), "The process dies after the claim.");

        Time.Advance(TimeSpan.FromSeconds(29));
        await AssertTakenAsync(other, Holder("b", "P"), "The claim is 29 seconds old, ClaimTimeout is 30.");
        Time.Advance(TimeSpan.FromSeconds(2));
        await other.Store<Member>().AddAsync(Holder("b", "P"));

        Check.Equal("b", (await other.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "The claim is 31 seconds old and can be taken over.");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    public async Task A_claim_whose_record_has_the_value_is_never_taken_over()
    {
        var host = NewHost();
        await host.Store<Member>().AddAsync(Holder("a", "P"));

        Time.Advance(TimeSpan.FromDays(1000));

        await AssertTakenAsync(host, Holder("b", "P"), "Record a has had the value for 1,000 days.");
        await AssertTakenAsync(host, Holder("b", "P") with { Team = "u" }, "Record a has had the value for 1,000 days; the new record is in another partition.");
        Check.Equal("a", (await host.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "Owner of the value.");
        await MemberIndexes.AssertConsistentAsync(host, "After failed attempts to take an old claim over");
    }

    [StorageFact]
    [Trait("Rule", "I-12")]
    public async Task The_record_of_a_claim_can_use_it_again_which_renews_it()
    {
        var crash1 = NewHost();
        crash1.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => crash1.Store<Member>().AddAsync(Holder("a", "P")), "First attempt: dies after the claim.");
        Time.Advance(TimeSpan.FromMinutes(4));
        var crash2 = NewHost();
        crash2.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => crash2.Store<Member>().AddAsync(Holder("a", "P")), "Second attempt after four minutes: gets past the claim of the same record, then dies too.");
        Time.Advance(TimeSpan.FromMinutes(3));
        var host = NewHost();

        await AssertTakenAsync(host, Holder("b", "P"), "The claim is 7 minutes old, but was renewed 3 minutes ago; ClaimTimeout is 5.");
        await host.Store<Member>().AddAsync(Holder("a", "P"));

        Check.Equal("a", (await host.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "The third attempt of the same record succeeds at once.");
        await MemberIndexes.AssertConsistentAsync(host, "After a record used its own leftover claim");
    }

    [StorageFact]
    [Trait("Rule", "I-12")]
    public async Task The_record_of_a_claim_can_use_it_after_the_timeout_too()
    {
        var (crashing, host) = (NewHost(), NewHost());
        crashing.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => crashing.Store<Member>().AddAsync(Holder("a", "P")), "The process dies after the claim.");
        Time.Advance(TimeSpan.FromDays(1));

        await host.Store<Member>().AddAsync(Holder("a", "P"));

        Check.Equal("a", (await host.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "Owner of the value.");
        await MemberIndexes.AssertConsistentAsync(host, "After a record used its own old claim");
    }

    [StorageTheory]
    [InlineData("ReplaceAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("unit of work")]
    [InlineData("DeleteAsync")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "I-13")]
    public async Task After_a_crash_before_the_release_the_record_counts_and_the_old_value_times_out(string write)
    {
        var (crashing, other) = (NewHost(), NewHost());
        await other.Store<Member>().AddAsync(Holder("a", "old"));
        crashing.Fake.CrashAfter(RecordWrite);

        await Check.Capture(() => WriteAsync(crashing, write, Holder("a", "new")));

        Check.Equal(write == "DeleteAsync" ? null : "new", (await other.Store<Member>().In("t").GetAsync("a"))?.Value.Passport, $"The record after {write}: it was written before the crash.");
        Check.Null(await other.Store<Member>().FindByUniqueAsync("Passport", "old"), "No record has the old value; its leftover claim must not show.");
        await MemberIndexes.AssertConsistentAsync(other, $"After a crash in {write} before the old claim was released", exactRows: false, "old");
        Time.Advance(ClaimTimeout + Second);
        await other.Store<Member>().AddAsync(Holder("b", "old") with { Team = "u" });
        if (write != "DeleteAsync")
        {
            await AssertTakenAsync(other, Holder("c", "new"), "Record a has the new value.");
        }

        await MemberIndexes.AssertConsistentAsync(other, "After another record took the old value over");
    }

    [StorageFact]
    [Trait("Rule", "I-12")]
    public async Task A_record_can_go_back_to_a_value_whose_claim_was_not_released()
    {
        var (crashing, other) = (NewHost(), NewHost());
        await other.Store<Member>().AddAsync(Holder("a", "old"));
        crashing.Fake.CrashAfter(RecordWrite);
        await Check.Capture(() => WriteAsync(crashing, "UpsertAsync", Holder("a", "new")));

        await other.Store<Member>().UpsertAsync(Holder("a", "old"));

        Check.Equal("a", (await other.Store<Member>().FindByUniqueAsync("Passport", "old"))?.Value.Id, "The leftover claim belongs to record a, so a can use it at once.");
        await MemberIndexes.AssertConsistentAsync(other, "After going back to the old value");
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "I-11")]
    public async Task If_the_record_write_fails_its_claims_are_released_at_once(string write)
    {
        var (host, other) = (NewHost(), NewHost());
        if (write != "AddAsync")
        {
            await other.Store<Member>().AddAsync(Holder("a", "old"));
        }

        host.Fake.FailBefore(RecordWrite, new RequestFailedException(503, "busy"));
        await Check.ThrowsAsync<RequestFailedException>(() => WriteAsync(host, write, Holder("a", "new")), $"The record write of {write} fails.");

        await MemberIndexes.AssertConsistentAsync(other, $"After {write} failed", exactRows: true, "new");
        await other.Store<Member>().AddAsync(Holder("b", "new") with { Team = "u" });
        if (write != "AddAsync")
        {
            await AssertTakenAsync(other, Holder("c", "old"), "Record a still has the old value.");
        }
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("stale ReplaceAsync")]
    [InlineData("UpsertAsync with a backend error")]
    [InlineData("ModifyAsync with a backend error")]
    [Trait("Rule", "I-11")]
    public async Task A_failed_write_does_not_release_the_value_the_record_already_has(string write)
    {
        var host = NewHost();
        var old = await host.Store<Member>().AddAsync(Holder("a", "P"));
        await host.Store<Member>().ReplaceAsync(old.Value with { Visits = 1 }, old.ETag);
        if (write.Contains("error", StringComparison.Ordinal))
        {
            host.Fake.FailBefore(RecordWrite, new RequestFailedException(503, "busy"));
        }

        await Check.ThrowsAsync<Exception>(
            () => write.StartsWith("stale", StringComparison.Ordinal)
                ? host.Store<Member>().ReplaceAsync(old.Value with { Visits = 2 }, old.ETag)
                : WriteAsync(host, write.Split(' ')[0], old.Value with { Visits = 2 }),
            $"{write} of record a with the passport it has must fail.");

        Time.Advance(ClaimTimeout * 2);
        await AssertTakenAsync(host, Holder("b", "P"), $"Record a still has the value after the failed {write}.");
        Check.Equal("a", (await host.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "Owner of the value.");
        await MemberIndexes.AssertConsistentAsync(host, $"After a failed {write}");
    }

    [StorageTheory]
    [InlineData("ReplaceAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("unit of work")]
    [InlineData("DeleteAsync")]
    [Trait("Rule", "I-14")]
    public async Task Failing_to_release_a_claim_does_not_fail_the_write(string write)
    {
        var (host, other) = (NewHost(), NewHost());
        await other.Store<Member>().AddAsync(Holder("a", "old"));
        var written = false;
        host.Fake.RunAfter(RecordWrite, () =>
        {
            written = true;
            return Task.CompletedTask;
        });
        host.Fake.FailBefore(c => written && c.PartitionKey?.StartsWith('~') == true, new RequestFailedException(503, "busy"), times: int.MaxValue);

        var exception = await Check.Capture(() => WriteAsync(host, write, Holder("a", "new")));

        Check.Null(exception, $"{write} must succeed although the old claim cannot be released.");
        Check.Equal(write == "DeleteAsync" ? null : "new", (await other.Store<Member>().In("t").GetAsync("a"))?.Value.Passport, $"The record after {write}.");
        Time.Advance(ClaimTimeout + Second);
        await other.Store<Member>().AddAsync(Holder("b", "old"));
        await MemberIndexes.AssertConsistentAsync(other, "After another record took the unreleased value over");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    public async Task Failing_to_release_a_claim_does_not_hide_why_the_write_failed()
    {
        var host = NewHost();
        await NewHost().Store<Member>().AddAsync(Holder("a", "P"));
        host.Fake.FailBefore(ClaimWrite, new RequestFailedException(503, "busy"), nth: 2, times: int.MaxValue);

        await Check.ThrowsAsync<DuplicateKeyException>(() => host.Store<Member>().AddAsync(Holder("a", "Q")), "The key is taken; the failed release of claim Q must not replace this exception.");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "B-7")]
    public async Task Cancelling_the_record_write_releases_its_claims()
    {
        var (host, other) = (NewHost(), NewHost());
        using var cancellation = new CancellationTokenSource();
        host.Fake.RunBefore(RecordWrite, () => cancellation.CancelAsync());

        await Check.ThrowsAsync<OperationCanceledException>(() => host.Store<Member>().AddAsync(Holder("a", "P"), cancellation.Token), "The token was cancelled between claim and record.");

        Check.Equal(0, Storage.Rows(Table).Count, $"Rows left. The record was not written, so the claim must be released, although the token is cancelled: neither the look at the row (B-8) nor the release may use the cancelled token. Calls:\n{host.Fake.Log}");
        await other.Store<Member>().AddAsync(Holder("b", "P"));
    }

    [StorageFact]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-11")]
    public async Task A_cancellation_that_comes_after_the_record_was_written_keeps_its_claim()
    {
        var (host, other) = (NewHost(), NewHost());
        using var cancellation = new CancellationTokenSource();
        host.Fake.RunAfter(RecordWrite, () => cancellation.CancelAsync());
        host.Fake.FailAfter(RecordWrite, new OperationCanceledException(cancellation.Token));

        await Check.ThrowsAsync<OperationCanceledException>(() => host.Store<Member>().AddAsync(Holder("a", "P"), cancellation.Token), "The token was cancelled while the record was written: the write took effect, but threw.");

        const string Situation = "AddAsync of record a with Passport P was cancelled, but its row was written. A cancellation does not say that nothing was written (B-8), so the claim of P must stay";
        Check.Equal("a", (await other.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, $"{Situation}. Who has P. Calls of the cancelled write:\n{host.Fake.Log}");
        await Check.ThrowsAsync<UniqueConstraintException>(() => other.Store<Member>().AddAsync(Holder("b", "P")), $"{Situation}: another record asks for P at once. Calls of the cancelled write:\n{host.Fake.Log}");
        Time.Advance(ClaimTimeout + Second);
        await Check.ThrowsAsync<UniqueConstraintException>(() => other.Store<Member>().AddAsync(Holder("b", "P")), $"{Situation}: another record asks for P after ClaimTimeout; a claim whose record has the value is never taken over (I-11).");
        await MemberIndexes.AssertConsistentAsync(other, "After a cancelled AddAsync whose row was written");
    }

    // Renewal

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "I-11")]
    public async Task A_slow_write_renews_its_claim_before_the_commit_and_notices_a_takeover(string write)
    {
        var (slow, other) = (NewHost(), NewHost());
        if (write is "ReplaceAsync" or "ModifyAsync")
        {
            await other.Store<Member>().AddAsync(Holder("a", null));
        }

        // Right after its claim the instance stalls for longer than ClaimTimeout, and another record takes the value over.
        slow.Fake.RunAfter(ClaimWrite, async () =>
        {
            Time.Advance(ClaimTimeout + Second);
            await other.Store<Member>().AddAsync(Holder("b", "P") with { Team = "u" });
        });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => WriteAsync(slow, write, Holder("a", "P")),
            $"{write}: between the claim of this write and its commit more than ClaimTimeout passed, and record u/b took the value over. More than half of ClaimTimeout has passed, so the claim must be renewed before the commit, and that shows the takeover. Calls:\n{slow.Fake.Log}\n");

        Check.Equal(("Passport", "t", "a"), (exception.IndexName, exception.PartitionKey, exception.RowKey), "Index and record named by the exception.");
        Check.Null((await other.Store<Member>().In("t").GetAsync("a"))?.Value.Passport, $"{write}: record t/a must not have got the value. Calls:\n{slow.Fake.Log}");
        Check.Equal("b", (await other.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "Owner of the value: the record that took it over.");
        await MemberIndexes.AssertConsistentAsync(other, $"After a {write} that lost its claim while it was stalled");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    public async Task A_renewed_claim_is_as_young_as_its_renewal()
    {
        var (slow, other) = (NewHost(), NewHost());
        slow.Fake.RunAfter(ClaimWrite, () =>
        {
            Time.Advance(TimeSpan.FromMinutes(3));
            return Task.CompletedTask;
        });
        slow.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => slow.Store<Member>().AddAsync(Holder("a", "P")), "The instance stalls for 3 minutes after its claim and dies just before it writes the record.");

        Time.Advance(TimeSpan.FromMinutes(3));
        await AssertTakenAsync(other, Holder("b", "P") with { Team = "u" }, $"The claim was written 6 minutes ago, but 3 minutes later (more than half of ClaimTimeout, which is 5 minutes) the record was about to be committed, so the claim was renewed first and is 3 minutes old. Calls of the crashed instance:\n{slow.Fake.Log}\n");
        Time.Advance(TimeSpan.FromMinutes(3));
        await other.Store<Member>().AddAsync(Holder("b", "P") with { Team = "u" });

        Check.Equal("b", (await other.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Id, "6 minutes after the renewal the leftover claim can be taken over.");
        await MemberIndexes.AssertConsistentAsync(other, "After taking a renewed leftover claim over");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "I-12")]
    public async Task A_leftover_claim_cannot_be_used_by_the_record_with_the_same_key_in_another_partition()
    {
        var (crashing, other) = (NewHost(), NewHost());
        crashing.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => crashing.Store<Member>().AddAsync(Holder("a", "P")), "The process dies after the claim of t/a.");

        await AssertTakenAsync(other, Holder("a", "P") with { Team = "u" }, "The leftover claim belongs to t/a. u/a has the same key, but is another record, so it has to wait for ClaimTimeout like any other.");
        await other.Store<Member>().AddAsync(Holder("a", "P"));

        Check.Equal("t", (await other.Store<Member>().FindByUniqueAsync("Passport", "P"))?.Value.Team, "t/a can use its own claim at once.");
        await MemberIndexes.AssertConsistentAsync(other, "After a record used its own leftover claim");
    }

    // Races

    [StorageFact]
    [Trait("Rule", "I-8")]
    public async Task A_value_taken_just_before_the_claim_is_a_conflict()
    {
        var (host, other) = (NewHost(), NewHost());
        host.Fake.RunBefore(ClaimWrite, () => other.Store<Member>().AddAsync(Holder("b", "P") with { Team = "u" }));

        await AssertTakenAsync(host, Holder("a", "P"), "Another instance took the value just before this one wrote its claim.");

        await MemberIndexes.AssertConsistentAsync(other, "After losing a race for a global value");
    }

    [StorageFact]
    [Trait("Rule", "I-8")]
    public async Task While_a_write_is_under_way_its_value_is_taken()
    {
        var (host, other) = (NewHost(), NewHost());
        host.Fake.RunBefore(RecordWrite, () => AssertTakenAsync(other, Holder("b", "P") with { Team = "u" }, "Another instance has written its claim, but not its record yet."));

        await host.Store<Member>().AddAsync(Holder("a", "P"));

        await MemberIndexes.AssertConsistentAsync(other, "After winning a race for a global value");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    public async Task Of_two_instances_taking_a_leftover_claim_over_exactly_one_succeeds()
    {
        for (var round = 0; round < 20; round++)
        {
            var value = $"P{round}";
            var crashing = NewHost();
            crashing.Fake.CrashBefore(RecordWrite);
            await Check.ThrowsAsync<SimulatedCrashException>(() => crashing.Store<Member>().AddAsync(Holder($"crashed{round}", value)), "The process dies after the claim.");
            Time.Advance(ClaimTimeout + Second);

            var results = await Task.WhenAll(
                Check.Capture(() => NewHost().Store<Member>().AddAsync(Holder($"one{round}", value))),
                Check.Capture(() => NewHost().Store<Member>().AddAsync(Holder($"two{round}", value) with { Team = "u" })));

            Check.Equal(1, results.Count(r => r is null), $"Successful takeovers in round {round}. Exceptions: {string.Join(" / ", results.Select(r => r?.Message ?? "none"))}");
            Check.Equal(1, results.OfType<UniqueConstraintException>().Count(), $"The other one gets a UniqueConstraintException. Exceptions: {string.Join(" / ", results.Select(r => r?.ToString() ?? "none"))}");
        }

        await MemberIndexes.AssertConsistentAsync(NewHost(), "After concurrent takeovers");
    }

    [StorageFact]
    [Trait("Rule", "I-10")]
    public async Task The_loser_of_two_adds_of_the_same_record_does_not_release_the_winners_claim()
    {
        var (host, other) = (NewHost(), NewHost());
        host.Fake.RunBefore(RecordWrite, () => other.Store<Member>().AddAsync(Holder("a", "P")));

        await Check.ThrowsAsync<DuplicateKeyException>(() => host.Store<Member>().AddAsync(Holder("a", "P")), "Another instance added the same record between claim and record of this one.");

        await AssertTakenAsync(other, Holder("b", "P"), "Record a exists and has the value, so its claim must still be there.");
        await MemberIndexes.AssertConsistentAsync(other, "After two adds of the same record at once");
    }

    [StorageFact]
    [Trait("Rule", "I-10")]
    public async Task A_late_release_does_not_free_a_value_the_record_has_taken_back()
    {
        var (host, other) = (NewHost(), NewHost());
        var a = await other.Store<Member>().AddAsync(Holder("a", "P1"));
        host.Fake.RunAfter(RecordWrite, () => other.Store<Member>().UpsertAsync(Holder("a", "P1")));

        await host.Store<Member>().ReplaceAsync(Holder("a", "P2"), a.ETag);

        // Between record write and release of P1, another instance set the record back to P1.
        Check.Equal("P1", (await other.Store<Member>().In("t").GetAsync("a"))?.Value.Passport, "The last write wins.");
        await AssertTakenAsync(other, Holder("b", "P1"), "Record a has P1 again, so the late release must not free it.");
        await MemberIndexes.AssertConsistentAsync(other, "After a late release", exactRows: false, "P2");
    }

    [StorageFact]
    [Trait("Rule", "I-1")]
    public async Task Two_concurrent_changes_of_a_global_value_leave_only_the_winners_claim()
    {
        var (host, other) = (NewHost(), NewHost());
        var a = await other.Store<Member>().AddAsync(Holder("a", "P1"));
        host.Fake.RunBefore(RecordWrite, () => other.Store<Member>().ReplaceAsync(Holder("a", "P3"), a.ETag));

        await Check.ThrowsAsync<ConcurrencyException>(() => host.Store<Member>().ReplaceAsync(Holder("a", "P2"), a.ETag), "Another instance changed the record just before.");

        await MemberIndexes.AssertConsistentAsync(other, "After two concurrent changes from P1 to P2 and to P3", exactRows: true, "P1", "P2");
    }

    private static Member Holder(string id, string? passport) => new("t", id) { Passport = passport };

    private static Task AssertTakenAsync(TestHost host, Member member, string because) =>
        Check.ThrowsAsync<UniqueConstraintException>(() => host.Store<Member>().AddAsync(member), $"{because} So the value '{member.Passport}' counts as taken for {member.Team}/{member.Id}.");

    private static Task WriteAsync(TestHost host, string how, Member member)
    {
        var store = host.Store<Member>();
        return how switch
        {
            "AddAsync" => store.AddAsync(member),
            "UpsertAsync" => store.UpsertAsync(member),
            "ReplaceAsync" => store.ReplaceAsync(member, ETag.All),
            "ModifyAsync" => store.In(member.Team).ModifyAsync(member.Id, _ => member),
            "DeleteAsync" => store.In(member.Team).DeleteAsync(member.Id),
            "unit of work" => store.In(member.Team).BeginUnitOfWork().Upsert(member).CommitAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
        };
    }

    private TestHost NewHost() => Host<Member>(Member.Declare);
}
