namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-24, Q-25 with B-7, B-8 and F-11: bulk deletes that crash, lose answers, are cancelled or race. Needs the fake.</summary>
[Trait("Area", "Queries")]
public sealed class DeleteAllFaultTests() : FakeStorageTestWithTenants
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>17 records per partition: a batch of 16 (U-3 with three index rows and two newest-first rows each) and one more.</summary>
    private const int Count = 34;

    /// <summary>Fewer for the tests that crash at every call (each call is a test of its own): four per partition, one batch each.</summary>
    private const int CrashCount = 8;

    private bool IsBatch(BackendCall call) => call.Kind == CallKind.Execute && call.Target == Table && call.Operations.Count > 1;

    private static IStoreQuery<TenantDoc> OfTenant(TestHost host) => host.Store<TenantDoc>().QueryAllPartitions().Where(x => x.TenantId == "t1" && x.Rank >= 0);

    private async Task<HashSet<string>> ArrangeAsync(int count = Count)
    {
        await AddTenantAsync("t2", 3);
        var before = await FootprintAsync();
        await AddTenantAsync("t1", count);
        return before;
    }

    /// <summary>F-11: what a crash leaves is the cleanup's; afterwards only the other tenant is left.</summary>
    private async Task AssertOnlyOthersLeftAsync(HashSet<string> before, string what, bool crashed = false)
    {
        Time.Advance(Grace + TimeSpan.FromSeconds(1));
        var host = Host<TenantDoc>(TenantDoc.Declare);
        await host.Files.CleanupAsync();
        var after = await FootprintAsync();
        Assert.True(before.IsSubsetOf(after), $"{what}Nothing of t2 is lost: {string.Join(", ", before.Except(after))}");
        var extra = after.Except(before).Order(StringComparer.Ordinal).ToList();
        if (!crashed)
        {
            Assert.True(extra.Count == 0, $"{what}Nothing of t1 is left: {string.Join(", ", extra)}");
            return;
        }

        // B-8: a crash after the commit of a batch leaves what a crash after any delete leaves: claims and rows of N-7 in
        // reserved partitions, which do not show (I-13, N-7), and overflow blobs. Nothing in the partitions of t1, no file.
        Assert.True(
            extra.All(e => e.StartsWith($"{Table}|~", StringComparison.Ordinal) || e.StartsWith($"blob|{Env.OverflowContainer}/", StringComparison.Ordinal)),
            $"{what}Only leftovers of B-8 may stay: {string.Join(", ", extra)}");
        var store = host.Store<TenantDoc>();
        Check.Null(await store.FindByUniqueAsync("Passport", "P-t1-0"), $"{what}A leftover claim does not show (I-13).");
        Check.Equal(3, (await store.LatestAsync(100)).Items.Count, $"{what}Leftover rows of N-7 do not show.");
        await store.AddAsync(new TenantDoc("t3", "u1", "x") { Passport = "P-t1-0" });
    }

    [StorageTheory]
    [Trait("Rule", "Q-24")]
    [Trait("Rule", "F-11")]
    [InlineData("crash before")]
    [InlineData("crash after")]
    public async Task After_a_crash_at_any_call_calling_again_deletes_the_rest(string fault)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 1000, "More than 1,000 backend calls for one bulk delete.");
            await using var test = new DeleteAllFaultTests();
            var before = await test.ArrangeAsync(CrashCount);
            var host = test.Host<TenantDoc>(TenantDoc.Declare);
            if (fault == "crash before")
                host.Fake.CrashBefore(_ => true, n);
            else
                host.Fake.CrashAfter(_ => true, n);

            var exception = await Check.Capture(() => OfTenant(host).DeleteAllAsync());
            var what = $"{fault} call {n}: {(host.Fake.Calls.Count >= n ? host.Fake.Calls[n - 1] : "(none)")}\n";
            var deletedBefore = CrashCount - await OfTenant(test.Host<TenantDoc>(TenantDoc.Declare)).CountAsync();
            var rest = await OfTenant(test.Host<TenantDoc>(TenantDoc.Declare)).DeleteAllAsync();

            Check.Equal(new DeleteAllResult(CrashCount - deletedBefore, null), rest, $"{what}Calling again deletes exactly the rest.");
            // A crashed process does nothing more; what it still tried after the crash failed without showing (F-13).
            var crashed = host.Fake.Calls.Count >= n;
            await test.AssertOnlyOthersLeftAsync(before, what, crashed);
            if (!crashed)
            {
                Assert.Null(exception);
                Check.Equal(CrashCount, deletedBefore, $"{what}Success means everything was deleted.");
                return;
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-24")]
    [Trait("Rule", "B-8")]
    public async Task A_lost_answer_passes_through_and_calling_again_counts_only_what_it_deleted()
    {
        var before = await ArrangeAsync();
        var host = Host<TenantDoc>(TenantDoc.Declare);
        var error = new InvalidDataException("answer lost");
        host.Fake.FailAfter(IsBatch, error);

        Assert.Same(error, await Check.Capture(() => OfTenant(host).DeleteAllAsync()));
        var left = await OfTenant(App).CountAsync();
        var rest = await OfTenant(App).DeleteAllAsync();

        Assert.True(left < Count, "The batch took effect.");
        Check.Equal(new DeleteAllResult(left, null), rest, "The second call counts what it deleted.");
        await AssertOnlyOthersLeftAsync(before, "", crashed: true);
    }

    [StorageFact]
    [Trait("Rule", "Q-24")]
    [Trait("Rule", "B-7")]
    public async Task Cancelled_after_a_batch_the_batch_stays_deleted_and_calling_again_finishes()
    {
        var before = await ArrangeAsync();
        using var cancellation = new CancellationTokenSource();
        DeleteAllResult? reported = null;
        var progress = new CallbackProgress(r =>
        {
            reported ??= r;
            cancellation.Cancel();
        });

        await Check.ThrowsAsync<OperationCanceledException>(() => OfTenant(App).DeleteAllAsync(new DeleteAllOptions { Progress = progress }, cancellation.Token), "Cancelled.");
        var left = await OfTenant(App).CountAsync();
        var rest = await OfTenant(App).DeleteAllAsync(new DeleteAllOptions { Cursor = reported!.Cursor });

        Check.Equal(Count - reported.Deleted, left, "What the progress reported is deleted.");
        Check.Equal(new DeleteAllResult(left, null), rest, "Continuing from the reported cursor deletes the rest.");
        await AssertOnlyOthersLeftAsync(before, "");
    }

    [StorageFact]
    [Trait("Rule", "Q-25")]
    public async Task A_record_changed_meanwhile_is_deleted_if_it_still_matches_and_kept_otherwise()
    {
        await ArrangeAsync();
        var host = Host<TenantDoc>(TenantDoc.Declare);
        var other = Host<TenantDoc>(TenantDoc.Declare).Store<TenantDoc>();
        host.Fake.RunBefore(IsBatch, async () =>
        {
            await other.In(Key.Of("t1", "u1")).ModifyAsync("d000", d => d with { Text = "changed, still matching" });
            await other.In(Key.Of("t1", "u1")).ModifyAsync("d002", d => d with { Rank = -1 });
        });

        var result = await OfTenant(host).DeleteAllAsync();

        Check.Equal(new DeleteAllResult(Count - 1, null), result, "All but the one that no longer matches.");
        var left = await App.Store<TenantDoc>().QueryAllPartitions().Where(x => x.TenantId == "t1").ToListAsync();
        Check.Sequence(["t1/u1/d002"], left.Select(r => r.Value.Name), "d002 stays, as it was changed to.");
        Check.Equal(-1, left[0].Value.Rank, "In its new state.");
    }

    [StorageFact]
    [Trait("Rule", "Q-25")]
    [Trait("Rule", "Q-23")]
    public async Task Two_instances_deleting_a_tenant_at_once_count_each_record_once()
    {
        var before = await ArrangeAsync();
        var first = Host<TenantDoc>(TenantDoc.Declare);
        var second = Host<TenantDoc>(TenantDoc.Declare);
        DeleteAllResult? theirs = null;
        first.Fake.RunBefore(IsBatch, async () => theirs = await OfTenant(second).DeleteAllAsync());

        var mine = await OfTenant(first).DeleteAllAsync();

        Check.Equal((Count, (string?)null, (string?)null), (mine.Deleted + theirs!.Deleted, mine.Cursor, theirs.Cursor), "Together each record once.");
        await AssertOnlyOthersLeftAsync(before, "");
    }

    private sealed class CallbackProgress(Action<DeleteAllResult> report) : IProgress<DeleteAllResult>
    {
        public void Report(DeleteAllResult value) => report(value);
    }
}
