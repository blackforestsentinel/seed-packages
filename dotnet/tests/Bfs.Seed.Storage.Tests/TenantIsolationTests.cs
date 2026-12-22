namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// A partition is a tenant. Whatever is read in one partition comes from it alone, and whatever is written in one
/// leaves the others untouched, also when their names and the keys and values in them look alike
/// (SPEC K-2, I-1, I-4, I-6, Q-10, N-3).
/// </summary>
[Trait("Area", "Isolation")]
public abstract class TenantIsolationTests(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>Names that invite mix-ups: one is the start of another, they differ in case only, or contain what an encoding may use.</summary>
    private static readonly string[] Tenants = ["t", "T", "t1", "t|1", "t~", "~t", "t/1", "t 1", "t%7C1", "tenant-with-a-rather-long-name"];

    private TestHost App => field ??= Host<Member>(s =>
    {
        Member.Declare(s);
        s.TrackAdded(acrossPartitions: true);
    });

    private IStore<Member> Store => App.Store<Member>();

    private static string Show(string tenant) => $"'{tenant}'";

    /// <summary>The same three records in every tenant; only the passport, which is unique in the table, differs.</summary>
    private async Task<Dictionary<string, Stored<Member>[]>> ArrangeAsync()
    {
        var all = new Dictionary<string, Stored<Member>[]>();
        for (var i = 0; i < Tenants.Length; i++)
        {
            var tenant = Tenants[i];
            all[tenant] =
            [
                await Store.AddAsync(new Member(tenant, "a") { City = "Ulm", Score = 1, Email = "a@x", Badge = "1", Passport = $"{i}-a" }),
                await Store.AddAsync(new Member(tenant, "b") { City = "Ulm", Score = 2, Email = "b@x", Badge = "2", Passport = $"{i}-b" }),
                await Store.AddAsync(new Member(tenant, "c") { City = "Bonn", Score = null, Badge = "3" }),
            ];
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        return all;
    }

    private async Task AssertOnlyOwnAsync(string tenant, Stored<Member>[] own, string because)
    {
        var partition = Store.In(tenant);
        var what = $"{because}, tenant {Show(tenant)} of {string.Join(", ", Tenants.Select(Show))}";
        Check.Sequence(own, await partition.Query().ToListAsync(), $"{what}: all records.");
        Check.Equal(own.Length, await partition.Query().CountAsync(), $"{what}: CountAsync.");
        Check.Sequence(own.Where(m => m.Value.City == "Ulm"), await partition.Query().Where(x => x.City == "Ulm").ToListAsync(), $"{what}: City == Ulm, by the index.");
        Check.Sequence(own.OrderBy(m => m.Value.City is null).ThenBy(m => m.Value.City, StringComparer.Ordinal), await partition.Query().OrderBy(x => x.City).ToListAsync(), $"{what}: ordered by the index City.");
        Check.Sequence(own.OrderBy(m => m.Value.Score is null).ThenByDescending(m => m.Value.Score), await partition.Query().OrderByDescending(x => x.Score).ToListAsync(), $"{what}: ordered by the descending index Score.");
        Check.Sequence(own.Where(m => string.CompareOrdinal(m.Value.Id, "a") > 0), await partition.Query().Where(x => string.Compare(x.Id, "a") > 0).ToListAsync(), $"{what}: a key range, Id > a.");
        Check.Sequence(own.Where(m => m.Value.Visits == 0 && m.Value.Id != "zz"), await partition.Query().Where(x => x.Visits == 0 && x.Id != "zz").ToListAsync(), $"{what}: a condition without an index.");
        Check.Sequence(own.Where(m => m.Value.Id is "a" or "b"), await partition.GetManyAsync(["a", "b", "zz"]), $"{what}: GetManyAsync of a, b and a missing key.");
        Check.Sequence(own.Reverse(), (await partition.LatestAsync(10)).Items, $"{what}: LatestAsync, newest first.");
        Check.Sequence(own.Reverse(), await partition.Query().NewestFirst().ToListAsync(), $"{what}: NewestFirst.");
        foreach (var member in own)
        {
            Check.Equal(member, await partition.GetAsync(member.Value.Id), $"{what}: GetAsync of {member.Value.Id}.");
            if (member.Value.Email is { } email)
            {
                Check.Equal(member, await partition.FindByUniqueAsync("Email", email), $"{what}: the record with the email {email}, which every tenant has.");
            }

            if (member.Value.Badge is { } badge)
            {
                Check.Equal(member, await partition.FindByUniqueAsync("Badge", badge), $"{what}: the record with the badge {badge}, which every tenant has.");
                Check.Sequence([member], await partition.Query().Where(x => x.Badge == badge).ToListAsync(), $"{what}: Badge == {badge}, by the unique index.");
            }

            if (member.Value.Passport is { } passport)
            {
                Check.Equal(member, await partition.FindByUniqueAsync("Passport", passport), $"{what}: the record with the passport {passport}.");
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "K-2")]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-6")]
    public async Task Every_way_to_read_returns_records_of_the_own_tenant_only()
    {
        var all = await ArrangeAsync();

        foreach (var (tenant, own) in all)
        {
            await AssertOnlyOwnAsync(tenant, own, "Ten tenants with the same keys and values");
            foreach (var (other, theirs) in all.Where(x => x.Key != tenant))
            {
                Check.Null(await Store.In(tenant).FindByUniqueAsync("Passport", theirs[0].Value.Passport!), $"Tenant {Show(tenant)} asks for the passport of a record of tenant {Show(other)}: FindByUniqueAsync of a partition finds only its own records.");
            }
        }

        Check.Equal(Tenants.Length * 3, await Store.QueryAllPartitions().AllowScan().CountAsync(), "Records in the whole table.");
        Check.Sequence(all.Values.SelectMany(x => x).OrderBy(x => x.AddedAt).Reverse().Take(7), (await Store.LatestAsync(7)).Items, "LatestAsync(7) of the store: the newest of all tenants.");
    }

    [StorageFact]
    [Trait("Rule", "Q-10")]
    [Trait("Rule", "Q-16")]
    public async Task A_cursor_of_one_tenant_is_rejected_by_every_other()
    {
        var all = await ArrangeAsync();
        var queries = new Dictionary<string, Func<IPartition<Member>, IStoreQuery<Member>>>
        {
            ["in key order"] = p => p.Query(),
            ["by the index City"] = p => p.Query().OrderBy(x => x.City),
            ["with a condition on the index City"] = p => p.Query().Where(x => x.City == "Ulm"),
            ["newest first"] = p => p.Query().NewestFirst(),
        };

        foreach (var (name, query) in queries)
        {
            foreach (var tenant in Tenants)
            {
                var first = await query(Store.In(tenant)).PageAsync(1);
                var cursor = Check.NotNull(first.Cursor, $"A page of 1 {name} in tenant {Show(tenant)} has a cursor, as more records follow.");
                Check.Equal(tenant, first.Items[0].Value.Team, $"Tenant of the record on the first page {name}.");
                Check.Equal(tenant, (await query(Store.In(tenant)).PageAsync(1, cursor)).Items[0].Value.Team, $"Tenant of the record on the second page {name}.");
                foreach (var other in Tenants.Where(t => t != tenant))
                {
                    await Check.ThrowsAsync<ArgumentException>(() => query(Store.In(other)).PageAsync(1, cursor), $"A cursor of the query {name} in tenant {Show(tenant)}, used for the same query in tenant {Show(other)}: a cursor of another partition is an ArgumentException (Q-10).");
                }
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-4")]
    [Trait("Rule", "U-1")]
    public async Task Writes_in_one_tenant_leave_all_others_untouched()
    {
        var all = await ArrangeAsync();
        var partition = Store.In("t");

        // Every way to write, on values that the other tenants have as well.
        var a = await partition.ModifyAsync("a", m => m with { City = "Kiel", Score = 9, Email = "c@x", Badge = "9" });
        Check.Equal(true, await partition.DeleteAsync("b"), "DeleteAsync of t/b.");
        await partition.BeginUnitOfWork()
            .Upsert(new Member("t", "c") { City = "Ulm", Badge = "2", Email = "b@x" })
            .Add(new Member("t", "d") { City = "Bonn", Badge = "3", Passport = "new" })
            .CommitAsync();
        var c = (await partition.GetAsync("c"))!;
        var d = (await partition.GetAsync("d"))!;
        await Check.ThrowsAsync<UniqueConstraintException>(() => Store.AddAsync(new Member("t", "e") { Badge = "9" }), "Badge 9 is taken in tenant t.");
        await Store.AddAsync(new Member("T", "e") { Badge = "9", Email = "c@x" });
        Check.Equal(true, await Store.In("T").DeleteAsync("e"), "A record with the badge and email that t/a has can be added to tenant T and deleted again.");

        Check.Equal(a, await partition.FindByUniqueAsync("Badge", "9"), "Deleting T/e must not free the badge of t/a.");
        Check.Equal(a, await partition.FindByUniqueAsync("Email", "c@x"), "Deleting T/e must not free the email of t/a.");
        await AssertOnlyOwnAsync("t", [a!, c, d], "After the writes in tenant 't'");
        foreach (var (tenant, own) in all.Where(x => x.Key != "t"))
        {
            await AssertOnlyOwnAsync(tenant, own, "After writes in tenant 't' only; values and ETags must be those from before");
        }

        // Emptying a tenant.
        foreach (var id in new[] { "a", "c", "d" })
        {
            await partition.DeleteAsync(id);
        }

        await AssertOnlyOwnAsync("t", [], "After deleting all records of tenant 't'");
        Check.Null(await partition.FindByUniqueAsync("Badge", "1"), "Tenant t is empty, so it has no badge 1, although every other tenant has.");
        foreach (var (tenant, own) in all.Where(x => x.Key != "t"))
        {
            await AssertOnlyOwnAsync(tenant, own, "After emptying tenant 't'");
        }

        Check.Equal((Tenants.Length - 1) * 3, await Store.QueryAllPartitions().AllowScan().CountAsync(), "Records left in the table.");
        Check.Equal(a!.Value.Passport, (await Store.AddAsync(new Member("t1", "z") { Passport = "0-a" })).Value.Passport, "The passport that t/a had is free for another tenant.");
    }
}

public sealed class TenantIsolationTests_Fake() : TenantIsolationTests(new FakeEnvironment());

public sealed class TenantIsolationTests_FakeWithShortPages() : TenantIsolationTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class TenantIsolationTests_Azurite() : TenantIsolationTests(new AzuriteEnvironment());
