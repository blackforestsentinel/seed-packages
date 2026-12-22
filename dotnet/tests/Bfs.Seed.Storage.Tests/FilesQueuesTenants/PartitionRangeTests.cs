namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-6, Q-7, Q-21, Q-22: queries over all partitions that read only the partitions of a tenant.</summary>
[Trait("Area", "Queries")]
public abstract class PartitionRangeTests(StorageEnvironment environment) : TenantTestBase(environment)
{
    private static IEnumerable<string> Names(IEnumerable<Stored<TenantDoc>> records) => records.Select(r => r.Value.Name);

    /// <summary>
    /// The same query as a table scan: a condition joined by || is not used for the path (Q-7), so this is what the result
    /// was before Q-21, in the order of Q-6.
    /// </summary>
    private async Task<List<string>> ByTableScanAsync(Func<TenantDoc, bool> condition) =>
        [.. (await Docs.QueryAllPartitions().Where(x => x.Rank >= 0 || x.Rank < 0).AllowScan().ToListAsync()).Where(r => condition(r.Value)).Select(r => r.Value.Name)];

    private async Task ArrangeAsync()
    {
        foreach (var tenant in Tenants)
        {
            await AddTenantAsync(tenant, 6);
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-21")]
    [Trait("Rule", "Q-7")]
    public void Conditions_on_the_leading_partition_parts_make_a_PartitionRange()
    {
        var all = Docs.QueryAllPartitions();
        var range = new QueryPlan(AccessPath.PartitionRange, null, false);
        var scan = new QueryPlan(AccessPath.TableScan, null, false);
        string[] some = ["t1", "t2"];

        Check.Equal(range, all.Where(x => x.TenantId == "t1").Explain(), "Equality on the first part.");
        Check.Equal(range, all.Where(x => x.TenantId == "t1" && x.UserId == "u1").Explain(), "Equality on both parts.");
        Check.Equal(range, all.Where(x => x.TenantId == "t1" && string.Compare(x.UserId, "u1") > 0).Explain(), "Equality, then a range.");
        Check.Equal(range, all.Where(x => x.TenantId.StartsWith("t")).Explain(), "StartsWith on the first part.");
        Check.Equal(range, all.Where(x => some.Contains(x.TenantId)).Explain(), "Contains on the first part.");
        Check.Equal(range, all.Where(x => x.TenantId == "t1" && x.City == "Basel").Explain(), "With further conditions.");
        Check.Equal(scan, all.Where(x => x.UserId == "u1").Explain(), "Only the second part: every partition may have it.");
        Check.Equal(scan, all.Where(x => x.TenantId == "t1" || x.TenantId == "t2").Explain(), "Joined by ||.");
        Check.Equal(scan, all.Where(x => x.TenantId != "t1").Explain(), "Not equal restricts nothing.");
        Check.Equal(new QueryPlan(AccessPath.Index, "$newest", false), all.NewestFirst().Where(x => x.TenantId == "t1").Explain(), "NewestFirst keeps its index (N-8).");
    }

    [StorageFact]
    [Trait("Rule", "Q-21")]
    public void A_store_with_a_single_partition_has_no_partition_range()
    {
        var store = Host<Note>(s => s.SinglePartition("all").Key(x => x.Id)).Store<Note>();

        Check.Equal(new QueryPlan(AccessPath.TableScan, null, false), store.QueryAllPartitions().Where(x => x.Folder == "a").Explain(), "SinglePartition.");
    }

    [StorageFact]
    [Trait("Rule", "Q-21")]
    [Trait("Rule", "Q-6")]
    public async Task A_partition_range_finds_what_the_table_scan_finds_in_the_same_order()
    {
        await ArrangeAsync();
        var all = Docs.QueryAllPartitions();
        string[] some = ["t2", "Müller & Co", "t1", "absent", "t1"];

        var cases = new (string What, IStoreQuery<TenantDoc> Query, Func<TenantDoc, bool> Condition)[]
        {
            ("tenant t1", all.Where(x => x.TenantId == "t1"), x => x.TenantId == "t1"),
            ("tenant Müller & Co", all.Where(x => x.TenantId == "Müller & Co"), x => x.TenantId == "Müller & Co"),
            ("tenant t1, user u2", all.Where(x => x.TenantId == "t1" && x.UserId == "u2"), x => x.TenantId == "t1" && x.UserId == "u2"),
            ("tenant t1, users after u1", all.Where(x => x.TenantId == "t1" && string.Compare(x.UserId, "u1") > 0), x => x.TenantId == "t1" && string.CompareOrdinal(x.UserId, "u1") > 0),
            ("tenants starting with t1", all.Where(x => x.TenantId.StartsWith("t1")).AllowScan(), x => x.TenantId.StartsWith("t1", StringComparison.Ordinal)),
            ("tenants from t1x on", all.Where(x => string.Compare(x.TenantId, "t1x") >= 0).AllowScan(), x => string.CompareOrdinal(x.TenantId, "t1x") >= 0),
            ("tenants in a list", all.Where(x => some.Contains(x.TenantId)), x => some.Contains(x.TenantId)),
            ("tenant t1 in Basel with rank above 2", all.Where(x => x.TenantId == "t1" && x.City == "Basel" && x.Rank > 2), x => x.TenantId == "t1" && x.City == "Basel" && x.Rank > 2),
            ("absent tenant", all.Where(x => x.TenantId == "t"), x => x.TenantId == "t"),
        };

        foreach (var (what, query, condition) in cases)
        {
            Check.Equal(AccessPath.PartitionRange, query.Explain().Path, $"{what}: path.");
            var expected = await ByTableScanAsync(condition);
            Check.Sequence(expected, Names(await query.ToListAsync()), $"{what}: ToListAsync.");
            Check.Equal(expected.Count, await query.CountAsync(), $"{what}: CountAsync (Q-15).");
            Check.Equal(expected.FirstOrDefault(), (await query.FirstOrDefaultAsync())?.Value.Name, $"{what}: FirstOrDefaultAsync.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-21")]
    [Trait("Rule", "Q-9")]
    [Trait("Rule", "Q-16")]
    public async Task Pages_of_a_partition_range_return_each_record_once_in_order()
    {
        await ArrangeAsync();
        string[] some = ["t2", "t1"];
        var query = Docs.QueryAllPartitions().Where(x => some.Contains(x.TenantId));
        var expected = Names(await query.ToListAsync()).ToList();

        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Docs.QueryAllPartitions().Where(x => some.Contains(x.TenantId)).PageAsync(5, cursor);
            paged.AddRange(Names(page.Items));
            cursor = page.Cursor;
        }
        while (cursor is not null);

        Check.Equal(12, expected.Count, "Arrangement: six records each.");
        Check.Sequence(expected, paged, "Following the cursors (Q-9).");
    }

    [StorageFact]
    [Trait("Rule", "Q-22")]
    [Trait("Rule", "Q-6")]
    public async Task Equality_and_Contains_on_the_first_part_need_no_AllowScan_ranges_do()
    {
        await AddTenantAsync("t1", 2);
        var all = Docs.QueryAllPartitions();
        string[] some = ["t1"];

        Check.Equal(2, (await all.Where(x => x.TenantId == "t1").ToListAsync()).Count, "Equality.");
        Check.Equal(2, (await all.Where(x => some.Contains(x.TenantId)).ToListAsync()).Count, "Contains.");
        Check.Equal(1, (await all.Where(x => x.TenantId == "t1" && x.UserId == "u1").PageAsync(10)).Items.Count, "Equality on both parts.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.Where(x => x.TenantId.StartsWith("t")).ToListAsync(), "StartsWith can read any number of partitions.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.Where(x => string.Compare(x.TenantId, "t") > 0).CountAsync(), "A range.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.Where(x => x.UserId == "u1").ToListAsync(), "Equality on the second part only.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => all.Where(x => x.TenantId != "t2").ToListAsync(), "Not equal.");
    }

    [StorageFact]
    [Trait("Rule", "Q-21")]
    [Trait("Rule", "K-3")]
    public async Task StartsWith_on_a_single_string_partition_finds_verbatim_and_encoded_keys()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        string[] folders = ["a", "a b", "a.b", "ab", "aß", "b", "A", "€a", "a€"];
        foreach (var folder in folders)
        {
            await store.AddAsync(new Note(folder, "1"));
        }

        var found = (await store.QueryAllPartitions().Where(x => x.Folder.StartsWith("a")).AllowScan().ToListAsync()).Select(n => n.Value.Folder).ToList();
        var scanned = (await store.QueryAllPartitions().Where(x => x.Id == "1" || x.Id == "x").AllowScan().ToListAsync()).Select(n => n.Value.Folder).Where(f => f.StartsWith('a')).ToList();

        Check.Equal(AccessPath.PartitionRange, store.QueryAllPartitions().Where(x => x.Folder.StartsWith("a")).Explain().Path, "Path.");
        Check.Sequence(scanned, found, "Verbatim keys, then encoded ones (K-3), in the order of the table scan.");
        Check.Equal(6, found.Count, "a, a b, a.b, ab, aß, a€.");
        Check.Sequence(["a b"], (await store.QueryAllPartitions().Where(x => x.Folder == "a b").ToListAsync()).Select(n => n.Value.Folder), "Equality on an encoded key.");
    }

    [StorageFact]
    [Trait("Rule", "Q-21")]
    [Trait("Rule", "Q-22")]
    public async Task An_empty_list_or_values_no_key_can_have_match_nothing()
    {
        await AddTenantAsync("t1", 2);
        string[] none = [];

        await Check.ThrowsAsync<ScanNotAllowedException>(() => Docs.QueryAllPartitions().Where(x => none.Contains(x.TenantId)).ToListAsync(), "An empty list restricts no partition (Q-22).");
        Assert.Empty(await Docs.QueryAllPartitions().Where(x => none.Contains(x.TenantId)).AllowScan().ToListAsync());
        Assert.Empty(await Docs.QueryAllPartitions().Where(x => x.TenantId == " ").ToListAsync());
        Assert.Empty(await Docs.QueryAllPartitions().Where(x => x.TenantId == new string('t', 1100)).ToListAsync());
    }
}

public sealed class PartitionRangeTests_Fake() : PartitionRangeTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class PartitionRangeTests_Azurite() : PartitionRangeTests(new AzuriteEnvironment());

/// <summary>SPEC Q-21: a partition range reads only rows of its partitions. Needs the log of the fake.</summary>
[Trait("Area", "Queries")]
public sealed class PartitionRangeEfficiencyTests() : FakeStorageTestWithTenants
{
    [StorageFact]
    [Trait("Rule", "Q-21")]
    public async Task Only_rows_of_the_tenant_are_read()
    {
        foreach (var tenant in Tenants)
        {
            await AddTenantAsync(tenant, 6);
        }

        var reader = Host<TenantDoc>(TenantDoc.Declare);
        var found = await reader.Store<TenantDoc>().QueryAllPartitions().Where(x => x.TenantId == "t1").ToListAsync();

        Check.Equal(6, found.Count, "Records of t1.");
        Check.Equal(6, reader.Fake.RowsReturned, $"Only the rows of t1 are read, not those of t1x or t2:\n{reader.Fake.Log}");
    }
}

/// <summary><see cref="TenantTestBase"/> on the fake.</summary>
public abstract class FakeStorageTestWithTenants() : TenantTestBase(new FakeEnvironment());
