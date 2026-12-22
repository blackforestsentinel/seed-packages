namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-23 to Q-25: deleting all records of a tenant, with everything that belongs to them.</summary>
[Trait("Area", "Queries")]
public abstract class DeleteAllTests(StorageEnvironment environment) : TenantTestBase(environment)
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    private IStoreQuery<TenantDoc> OfTenant(string tenant) => Docs.QueryAllPartitions().Where(x => x.TenantId == tenant);

    [StorageFact]
    [Trait("Rule", "Q-23")]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-10")]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "F-9")]
    public async Task A_tenant_is_deleted_with_index_rows_unique_values_overflow_newest_rows_and_files_and_nothing_else_changes()
    {
        foreach (var tenant in Tenants.Where(t => t != "t1"))
        {
            await AddTenantAsync(tenant, 5);
        }

        var before = await FootprintAsync();
        var mine = await AddTenantAsync("t1", 40);

        var result = await OfTenant("t1").DeleteAllAsync();

        Check.Equal(new DeleteAllResult(40, null), result, "All 40 deleted, nothing more matches.");
        var after = await FootprintAsync();
        Check.Sequence(before.Order(StringComparer.Ordinal), after.Order(StringComparer.Ordinal), "Rows, tracking rows and blobs are exactly those of before t1 was added.");
        foreach (var doc in mine.Where(d => d.Photo is not null))
        {
            await Check.ThrowsAsync<FileNotFoundException>(() => App.Files.OpenReadAsync(doc.Photo!), $"The file of {doc.Name} is deleted.");
        }

        await Docs.AddAsync(new TenantDoc("t2", "u9", "new") { Passport = mine[0].Passport, Email = mine[0].Email });
        Check.Equal(2, (await Docs.LatestAsync(2)).Items.Count, "Newest first across partitions still works.");
        Check.Equal(0, await OfTenant("t1").CountAsync(), "No record of t1 is left.");
        Check.Equal(5, await OfTenant("t1x").CountAsync(), "t1x, whose id starts with t1, is untouched.");
    }

    [StorageFact]
    [Trait("Rule", "Q-23")]
    public async Task Nothing_to_delete_is_zero_and_a_second_call_deletes_nothing_more()
    {
        await AddTenantAsync("t2", 3);

        Check.Equal(new DeleteAllResult(0, null), await OfTenant("t1").DeleteAllAsync(), "No record of t1.");
        Check.Equal(new DeleteAllResult(3, null), await OfTenant("t2").DeleteAllAsync(), "First call.");
        Check.Equal(new DeleteAllResult(0, null), await OfTenant("t2").DeleteAllAsync(), "Second call.");
    }

    [StorageFact]
    [Trait("Rule", "Q-23")]
    [Trait("Rule", "Q-22")]
    [Trait("Rule", "Q-3")]
    public async Task It_needs_AllowScan_and_AllowClientEvaluation_where_reading_does_and_then_deletes_nothing()
    {
        await AddTenantAsync("t1", 4);
        var all = Docs.QueryAllPartitions();

        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.Where(x => x.TenantId.StartsWith("t")).DeleteAllAsync(), "StartsWith on the tenant.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.Where(x => x.UserId == "u1").DeleteAllAsync(), "Only the user.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.DeleteAllAsync(), "No condition.");
        await Check.ThrowsAsync<NotSupportedException>(() => OfTenant("t1").Where(x => x.City!.Contains("as")).DeleteAllAsync(), "Client evaluation.");
        Check.Equal(4, await OfTenant("t1").CountAsync(), "Nothing deleted.");

        Check.Equal(2, (await all.Where(x => x.UserId == "u1").AllowScan().DeleteAllAsync()).Deleted, "With AllowScan.");
        Check.Equal(2, (await OfTenant("t1").Where(x => x.City!.Contains("as")).AllowClientEvaluation().DeleteAllAsync()).Deleted, "With AllowClientEvaluation: d001 and d003 of u2, both in Basel.");
    }

    [StorageFact]
    [Trait("Rule", "Q-23")]
    [Trait("Rule", "Q-8")]
    public async Task A_query_in_one_partition_and_by_an_index_deletes_only_its_matches()
    {
        await AddTenantAsync("t1", 12);
        var partition = Docs.In(Key.Of("t1", "u1"));

        var result = await partition.Query().Where(x => x.City == "Freiburg").DeleteAllAsync();

        Check.Equal(AccessPath.Index, partition.Query().Where(x => x.City == "Freiburg").Explain().Path, "Arrangement: by the index.");
        Check.Equal(new DeleteAllResult(3, null), result, "d000, d004, d008.");
        Check.Sequence(["d002", "d006", "d010"], (await partition.Query().ToListAsync()).Select(r => r.Value.Id), "The others of u1 stay.");
        Check.Equal(6, await Docs.In(Key.Of("t1", "u2")).Query().CountAsync(), "u2 is untouched.");
    }

    [StorageFact]
    [Trait("Rule", "Q-24")]
    public async Task MaxRecords_stops_with_a_cursor_that_continues()
    {
        await AddTenantAsync("t1", 30);
        var reports = new List<DeleteAllResult>();
        var progress = new SynchronousProgress(reports.Add);

        var first = await OfTenant("t1").DeleteAllAsync(new DeleteAllOptions { MaxRecords = 12, Progress = progress });
        var second = await OfTenant("t1").DeleteAllAsync(new DeleteAllOptions { MaxRecords = 12, Cursor = first.Cursor });
        var third = await OfTenant("t1").DeleteAllAsync(new DeleteAllOptions { MaxRecords = 12, Cursor = second.Cursor });

        Check.Equal(12, first.Deleted, "First call.");
        Assert.NotNull(first.Cursor);
        Check.Equal(12, second.Deleted, "Second call.");
        Assert.NotNull(second.Cursor);
        Check.Equal(new DeleteAllResult(6, null), third, "Third call: the rest, and nothing more matches.");
        Check.Equal(0, await OfTenant("t1").CountAsync(), "All gone.");
        Assert.NotEmpty(reports);
        Check.Equal(first, reports[^1], "The last progress report is the result.");
        Assert.True(reports.Select(r => r.Deleted).SequenceEqual(reports.Select(r => r.Deleted).Order()), "Counts only grow.");
    }

    [StorageFact]
    [Trait("Rule", "Q-24")]
    [Trait("Rule", "Q-10")]
    public async Task A_cursor_of_PageAsync_works_and_one_of_another_query_is_an_ArgumentException()
    {
        await AddTenantAsync("t1", 10);
        await AddTenantAsync("t2", 2);
        var page = await OfTenant("t1").PageAsync(4);

        var result = await OfTenant("t1").DeleteAllAsync(new DeleteAllOptions { Cursor = page.Cursor });

        Check.Equal(new DeleteAllResult(6, null), result, "Everything behind the first page.");
        Check.Sequence(page.Items.Select(i => i.Value.Name), (await OfTenant("t1").ToListAsync()).Select(r => r.Value.Name), "The first page stays.");
        await Check.ThrowsAsync<ArgumentException>(() => OfTenant("t2").DeleteAllAsync(new DeleteAllOptions { Cursor = page.Cursor }), "A cursor of another query.");
        await Check.ThrowsAsync<ArgumentException>(() => OfTenant("t2").DeleteAllAsync(new DeleteAllOptions { Cursor = "garbage" }), "A malformed cursor.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => OfTenant("t2").DeleteAllAsync(new DeleteAllOptions { MaxRecords = 0 }), "MaxRecords 0.");
        Check.Equal(2, await OfTenant("t2").CountAsync(), "Refused calls delete nothing.");
    }

    [StorageFact]
    [Trait("Rule", "Q-23")]
    [Trait("Rule", "N-8")]
    public async Task Newest_first_over_all_partitions_deletes_too_with_AllowScan()
    {
        await AddTenantAsync("t1", 3);
        await AddTenantAsync("t2", 3);

        await Check.ThrowsAsync<ScanNotAllowedException>(() => Docs.QueryAllPartitions().NewestFirst().DeleteAllAsync(), "Reads everything.");
        Check.Equal(new DeleteAllResult(6, null), await Docs.QueryAllPartitions().NewestFirst().AllowScan().DeleteAllAsync(), "With AllowScan.");
        Assert.Empty((await Docs.LatestAsync(10)).Items);
    }

    [StorageFact]
    [Trait("Rule", "Q-23")]
    [Trait("Rule", "F-11")]
    public async Task The_files_of_deleted_records_are_not_left_to_the_cleanup()
    {
        var docs = await AddTenantAsync("t1", 6);

        await OfTenant("t1").DeleteAllAsync();
        Time.Advance(Grace + TimeSpan.FromSeconds(1));

        Check.Equal(0, await App.Files.CleanupAsync(), "Nothing left for the cleanup.");
        Check.Equal(0, (await RawRowsAsync(Env.FilesTable)).Count, $"No tracking row of the {docs.Count(d => d.Photo is not null)} files.");
    }

    /// <summary>Reports at once, unlike <see cref="Progress{T}"/>, which posts to the thread pool.</summary>
    private sealed class SynchronousProgress(Action<DeleteAllResult> report) : IProgress<DeleteAllResult>
    {
        public void Report(DeleteAllResult value) => report(value);
    }
}

public sealed class DeleteAllTests_Fake() : DeleteAllTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class DeleteAllTests_Azurite() : DeleteAllTests(new AzuriteEnvironment());
