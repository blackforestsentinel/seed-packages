using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC U: several writes at once.</summary>
[Trait("Area", "UnitOfWork")]
public abstract class UnitOfWorkTests(StorageEnvironment environment) : StorageTest(environment)
{
    [StorageFact]
    [Trait("Rule", "U-1")]
    public async Task All_writes_take_effect_together_across_kinds()
    {
        var host = Host(s => s.AddShop(Table));
        var (orders, invoices) = (host.Store<Order>(), host.Store<Invoice>());
        var replaced = await orders.AddAsync(new Order("c", "o1", "r1"));
        var deleted = await invoices.AddAsync(new Invoice("c", "i1", "r1"));
        await orders.AddAsync(new Order("c", "o2", "r2"));

        await orders.In("c").BeginUnitOfWork()
            .Add(new Order("c", "o3", "r3"))
            .Add(new Invoice("c", "i3", "r3"))
            .Replace(replaced.Value with { Reference = "r1b" }, replaced.ETag)
            .Upsert(new Order("c", "o2", "r2b"))
            .Upsert(new Invoice("c", "i4", "r4"))
            .Delete<Invoice>("i1", deleted.ETag)
            .Delete<Order>("missing")
            .CommitAsync();

        Check.Sequence(["o1:r1b", "o2:r2b", "o3:r3"], (await orders.In("c").Query().ToListAsync()).Select(o => $"{o.Value.Number}:{o.Value.Reference}"), "Orders after the commit.");
        Check.Sequence(["i3:r3", "i4:r4"], (await invoices.In("c").Query().ToListAsync()).Select(i => $"{i.Value.Code}:{i.Value.Reference}"), "Invoices after the commit.");
        Check.Equal("o1", (await orders.In("c").FindByUniqueAsync("Reference", "r1b"))?.Value.Number, "Unique index of orders, new value.");
        Check.Null(await orders.In("c").FindByUniqueAsync("Reference", "r1"), "Unique index of orders, old value.");
        Check.Null(await invoices.In("c").FindByUniqueAsync("Reference", "r1"), "Unique index of invoices, deleted record.");
    }

    [StorageTheory]
    [InlineData("add of an existing key", typeof(DuplicateKeyException), "a")]
    [InlineData("stale replace", typeof(ConcurrencyException), "a")]
    [InlineData("replace of a missing record", typeof(ConcurrencyException), "missing")]
    [InlineData("stale delete", typeof(ConcurrencyException), "a")]
    [InlineData("conditional delete of a missing record", typeof(ConcurrencyException), "missing")]
    [InlineData("delete of a missing record with ETag.All", typeof(ConcurrencyException), "missing")]
    [InlineData("taken unique value", typeof(UniqueConstraintException), "new")]
    [InlineData("taken global value", typeof(UniqueConstraintException), "new")]
    [InlineData("taken unique value by upsert", typeof(UniqueConstraintException), "b")]
    [Trait("Rule", "U-2")]
    public async Task A_conflict_names_the_record_and_nothing_is_written(string what, Type expected, string key)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var stale = await store.AddAsync(new Member("t", "a") { City = "Ulm", Badge = "1", Passport = "P1" });
        await store.ReplaceAsync(stale.Value with { Visits = 1 }, stale.ETag);
        await store.AddAsync(new Member("t", "b") { City = "Ulm", Badge = "2", Passport = "P2" });
        var before = await store.In("t").Query().ToListAsync();

        var unit = store.In("t").BeginUnitOfWork().Add(new Member("t", "other") { City = "Bonn", Badge = "free", Passport = "Pfree" });
        unit = what switch
        {
            "add of an existing key" => unit.Add(new Member("t", "a")),
            "stale replace" => unit.Replace(stale.Value with { City = "Kiel" }, stale.ETag),
            "replace of a missing record" => unit.Replace(new Member("t", "missing"), ETag.All),
            "stale delete" => unit.Delete<Member>("a", stale.ETag),
            "conditional delete of a missing record" => unit.Delete<Member>("missing", stale.ETag),
            "delete of a missing record with ETag.All" => unit.Delete<Member>("missing", ETag.All),
            "taken unique value" => unit.Add(new Member("t", "new") { Badge = "1" }),
            "taken global value" => unit.Add(new Member("t", "new") { Passport = "P1" }),
            _ => unit.Upsert(new Member("t", "b") { Badge = "1" }),
        };
        var exception = await Check.ThrowsAsync<StorageConflictException>(() => unit.Add(new Member("t", "last")).CommitAsync(), $"A unit of work with a {what}.");

        Check.Equal(expected, exception.GetType(), $"Type of the exception for a {what}: that of the single write.");
        Check.Equal((Table, "t", key), (exception.Table, exception.PartitionKey, exception.RowKey), $"The exception must name the record that failed ({what}).");
        Check.Sequence(before, await store.In("t").Query().ToListAsync(), "Nothing may be written.");
        await MemberIndexes.AssertConsistentAsync(host, $"After a unit of work failed with a {what}", exactRows: true, "free", "Pfree");
    }

    [StorageFact]
    [Trait("Rule", "U-3")]
    public async Task A_hundred_records_without_indexes_fit_and_101_do_not()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();

        var exception = await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => CommitAsync(101), "101 row operations.");
        Check.Equal(101, exception.OperationCount, "OperationCount in the exception.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written.");
        await CommitAsync(100);

        Check.Equal(100, await store.In("f").Query().CountAsync(), "Records after a unit of work with 100.");

        async Task CommitAsync(int count)
        {
            var unit = store.In("f").BeginUnitOfWork();
            for (var i = 0; i < count; i++)
            {
                unit.Add(new Note("f", $"{i:D3}"));
            }

            await unit.CommitAsync();
        }
    }

    [StorageFact]
    [Trait("Rule", "U-3")]
    public async Task Index_rows_count_towards_the_100_operations()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var unit = store.In("t").BeginUnitOfWork();

        // Each record needs at least a row of its own and one in the unique index Badge.
        var exception = await Check.ThrowsAsync<UnitOfWorkTooLargeException>(async () =>
        {
            for (var i = 0; i < 60; i++)
            {
                unit.Add(new Member("t", $"{i:D2}") { Badge = $"{i}", Passport = $"P{i}" });
            }

            await unit.CommitAsync();
        }, "60 records with index rows.");

        Assert.True(exception.OperationCount > 100, $"OperationCount counts index rows too, so it is over 100, not {exception.OperationCount}.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written, no claims either.");
    }

    [StorageFact]
    [Trait("Rule", "U-3")]
    public async Task A_batch_over_4_MiB_overflows_more_values_until_it_fits()
    {
        var store = Host<Spread>(s => s.Partition(x => x.Book).Key(x => x.Number)).Store<Spread>();
        var unit = store.In("b").BeginUnitOfWork();
        var spreads = Enumerable.Range(0, 100).Select(i => new Spread("b", i, new string((char)('a' + (i % 26)), 30_000), new string('r', 30_000))).ToArray();
        foreach (var spread in spreads)
        {
            unit.Add(spread);
        }

        // Every text fits a column and every record a row, but together they are 6 million characters.
        await unit.CommitAsync();

        Check.Sequence(spreads, (await store.In("b").Query().ToListAsync()).Select(n => n.Value), "All records with their texts.");
    }

    [StorageFact]
    [Trait("Rule", "U-3")]
    [Trait("Rule", "B-3")]
    public async Task A_batch_whose_text_JSON_escapes_overflows_until_it_fits_too()
    {
        var store = Host<Spread>(s => s.Partition(x => x.Book).Key(x => x.Number)).Store<Spread>();
        var unit = store.In("b").BeginUnitOfWork();
        var spreads = Enumerable.Range(0, 30).Select(i => new Spread("b", i, string.Concat(Enumerable.Repeat("\"ä\n\\€", 4_000)), new string('ü', 20_000))).ToArray();
        foreach (var spread in spreads)
        {
            unit.Add(spread);
        }

        // 1.2 million characters: 2.4 MiB at two bytes each, which would fit, but in a batch such characters count 6 bytes (B-3), which makes 7.2 MiB.
        await unit.CommitAsync();

        Check.Sequence(spreads, (await store.In("b").Query().ToListAsync()).Select(n => n.Value), "All records with their texts of quotes, umlauts, line breaks and backslashes.");
    }

    [StorageFact]
    [Trait("Rule", "U-4")]
    public void Wrong_values_are_reported_at_the_call()
    {
        var host = Host(s => s.AddShop(Table).AddStore<Note>(Env.OtherTable, Note.Declare));
        IUnitOfWork Begin() => host.Store<Order>().In("c").BeginUnitOfWork();

        Check.Throws<ArgumentException>(() => Begin().Add(new Order("other", "1")), "Add of a record of another partition.");
        Check.Throws<ArgumentException>(() => Begin().Replace(new Order("other", "1"), ETag.All), "Replace of a record of another partition.");
        Check.Throws<ArgumentException>(() => Begin().Upsert(new Invoice("other", "1")), "Upsert of a record of another kind and partition.");
        Check.Throws<InvalidOperationException>(() => Begin().Add(new Note("c", "1")), "Add of a type stored in another table.");
        Check.Throws<InvalidOperationException>(() => Begin().Delete<Note>("1"), "Delete of a type stored in another table.");
        Check.Throws<InvalidOperationException>(() => Begin().Add(new Booking("c", new DateOnly(2026, 1, 1), 1)), "Add of a type that is not registered.");
        Check.Throws<InvalidOperationException>(() => Begin().Delete<Booking>("1"), "Delete of a type that is not registered.");
    }

    [StorageFact]
    [Trait("Rule", "U-4")]
    public void A_second_write_to_the_same_record_is_reported_at_the_call()
    {
        var host = Host<Note>(Note.Declare);
        var note = new Note("f", "a");
        IUnitOfWork Begin() => host.Store<Note>().In("f").BeginUnitOfWork();

        Check.Throws<InvalidOperationException>(() => Begin().Add(note).Add(note), "Add twice.");
        Check.Throws<InvalidOperationException>(() => Begin().Add(note).Upsert(note), "Add, then Upsert.");
        Check.Throws<InvalidOperationException>(() => Begin().Upsert(note).Delete<Note>("a"), "Upsert, then Delete.");
        Check.Throws<InvalidOperationException>(() => Begin().Delete<Note>("a").Add(note), "Delete, then Add.");
        Check.Throws<InvalidOperationException>(() => Begin().Replace(note, ETag.All).Replace(note, ETag.All), "Replace twice.");
        Check.Throws<InvalidOperationException>(() => Begin().Delete<Note>("a").Delete<Note>("a"), "Delete twice.");
    }

    [StorageTheory]
    [InlineData("successful")]
    [InlineData("failed")]
    [InlineData("empty")]
    [Trait("Rule", "U-5")]
    public async Task After_a_commit_the_unit_of_work_is_finished(string commit)
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await store.AddAsync(new Note("f", "existing"));
        var unit = store.In("f").BeginUnitOfWork();
        if (commit != "empty")
        {
            unit.Add(new Note("f", commit == "failed" ? "existing" : "new"));
        }

        var exception = await Check.Capture(() => unit.CommitAsync());
        Check.Equal(commit == "failed", exception is DuplicateKeyException, $"Outcome of the first commit ({commit}): {exception?.ToString() ?? "no exception"}");

        Check.Throws<InvalidOperationException>(() => unit.Add(new Note("f", "x")), $"Add after a {commit} commit.");
        Check.Throws<InvalidOperationException>(() => unit.Replace(new Note("f", "x"), ETag.All), $"Replace after a {commit} commit.");
        Check.Throws<InvalidOperationException>(() => unit.Upsert(new Note("f", "x")), $"Upsert after a {commit} commit.");
        Check.Throws<InvalidOperationException>(() => unit.Delete<Note>("x"), $"Delete after a {commit} commit.");
        await Check.ThrowsAsync<InvalidOperationException>(() => unit.CommitAsync(), $"CommitAsync after a {commit} commit.");
    }

    [StorageFact]
    [Trait("Rule", "U-6")]
    public async Task Two_records_can_swap_a_unique_value()
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var a = await store.AddAsync(new Member("t", "a") { Badge = "1", Email = "a@x" });
        var b = await store.AddAsync(new Member("t", "b") { Badge = "2", Email = "b@x" });

        await store.In("t").BeginUnitOfWork()
            .Replace(a.Value with { Badge = "2", Email = "B@X " }, a.ETag)
            .Upsert(b.Value with { Badge = "1", Email = "A@x" })
            .CommitAsync();

        Check.Equal("b", (await store.In("t").FindByUniqueAsync("Badge", "1"))?.Value.Id, "Owner of badge 1 after the swap.");
        Check.Equal("a", (await store.In("t").FindByUniqueAsync("Badge", "2"))?.Value.Id, "Owner of badge 2 after the swap.");
        await MemberIndexes.AssertConsistentAsync(host, "After swapping unique values");
    }

    [StorageTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", "U-6")]
    public async Task A_record_can_take_a_unique_value_given_up_in_the_same_unit_of_work(bool takerFirst)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var giver = await store.AddAsync(new Member("t", "giver") { Badge = "1", City = "Ulm" });
        await store.AddAsync(new Member("t", "deleted") { Badge = "2", City = "Ulm" });
        var taker = await store.AddAsync(new Member("t", "taker") { Badge = "3", City = "Ulm" });

        // A chain: "taker" gets the value of "giver", a new record that of the deleted one, another new one that of "taker".
        Action<IUnitOfWork>[] writes =
        [
            u => u.Replace(giver.Value with { Badge = null }, giver.ETag),
            u => u.Delete<Member>("deleted"),
            u => u.Replace(taker.Value with { Badge = "1" }, taker.ETag),
            u => u.Add(new Member("t", "new2") { Badge = "2" }),
            u => u.Upsert(new Member("t", "new3") { Badge = "3" }),
        ];
        var unit = store.In("t").BeginUnitOfWork();
        foreach (var write in takerFirst ? writes.Reverse() : writes)
        {
            write(unit);
        }

        await unit.CommitAsync();

        Check.Sequence(["giver:", "new2:2", "new3:3", "taker:1"], (await store.In("t").Query().ToListAsync()).Select(m => $"{m.Value.Id}:{m.Value.Badge}"), "Badges after the commit.");
        await MemberIndexes.AssertConsistentAsync(host, "After handing unique values on in a unit of work");
    }

    [StorageTheory]
    [InlineData("Badge")]
    [InlineData("Passport")]
    [Trait("Rule", "I-4")]
    public async Task Two_records_of_one_unit_of_work_cannot_have_the_same_unique_value(string index)
    {
        var host = Host<Member>(Member.Declare);
        Member WithValue(string id) => index == "Badge" ? new Member("t", id) { Badge = "1" } : new Member("t", id) { Passport = "1" };

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(
            () => host.Store<Member>().In("t").BeginUnitOfWork().Add(WithValue("a")).Add(WithValue("b")).CommitAsync(), $"Two new records with the same {index}.");

        Check.Equal(index, exception.IndexName, "Index named by the exception.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written, and claims are released.");
    }

    [StorageTheory]
    [InlineData("swap")]
    [InlineData("given up")]
    [InlineData("deleted")]
    [Trait("Rule", "I-16")]
    public async Task A_global_unique_value_cannot_move_between_records_of_a_unit_of_work(string how)
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var a = await store.AddAsync(new Member("t", "a") { Passport = "1" });
        var b = await store.AddAsync(new Member("t", "b") { Passport = "2" });
        var before = await store.In("t").Query().ToListAsync();
        var unit = store.In("t").BeginUnitOfWork().Replace(b.Value with { Passport = "1" }, b.ETag);
        unit = how switch
        {
            "swap" => unit.Replace(a.Value with { Passport = "2" }, a.ETag),
            "given up" => unit.Replace(a.Value with { Passport = null }, a.ETag),
            _ => unit.Delete<Member>("a"),
        };

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => unit.CommitAsync(), $"The global value of record a is {how} and taken by b in one unit of work.");

        Check.Equal("Passport", exception.IndexName, "Index named by the exception.");
        Check.Sequence(before, await store.In("t").Query().ToListAsync(), "Nothing may be written.");
        await MemberIndexes.AssertConsistentAsync(host, "After a unit of work that tried to move a global unique value");
    }

    [StorageFact]
    [Trait("Rule", "I-9")]
    public async Task Global_values_changed_in_a_unit_of_work_are_free_afterwards()
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var a = await store.AddAsync(new Member("t", "a") { Passport = "1" });
        await store.AddAsync(new Member("t", "b") { Passport = "2" });

        await store.In("t").BeginUnitOfWork().Replace(a.Value with { Passport = "3" }, a.ETag).Delete<Member>("b").CommitAsync();

        await store.AddAsync(new Member("u", "c") { Passport = "1" });
        await store.AddAsync(new Member("u", "d") { Passport = "2" });
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Member("u", "e") { Passport = "3" }), "Value 3 was taken in the unit of work.");
        await MemberIndexes.AssertConsistentAsync(host, "After changing and deleting global values in a unit of work");
    }

    public sealed record Spread(string Book, int Number, string Left, string Right);
}

public sealed class UnitOfWorkTests_Fake() : UnitOfWorkTests(new FakeEnvironment());

public sealed class UnitOfWorkTests_FakeWithShortPages() : UnitOfWorkTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class UnitOfWorkTests_Azurite() : UnitOfWorkTests(new AzuriteEnvironment());

/// <summary>SPEC U: number of calls and races. Needs the fake.</summary>
[Trait("Area", "UnitOfWork")]
public sealed class UnitOfWorkConcurrencyTests() : FakeStorageTest
{
    [StorageFact]
    [Trait("Rule", "U-1")]
    public async Task A_commit_writes_records_and_index_rows_in_one_call()
    {
        var host = Host<Member>(Member.Declare);
        var store = host.Store<Member>();
        var a = await store.AddAsync(new Member("t", "a") { City = "Ulm", Badge = "1", Passport = "P1" });
        await store.AddAsync(new Member("t", "b") { City = "Ulm", Badge = "2", Passport = "P2" });
        host.Fake.ClearLog();

        await store.In("t").BeginUnitOfWork()
            .Replace(a.Value with { City = "Bonn", Passport = "P3" }, a.ETag)
            .Delete<Member>("b")
            .Upsert(new Member("t", "c") { City = "Kiel", Badge = "3" })
            .CommitAsync();

        Check.Equal(1, host.Fake.Calls.Count(c => c.IsRecordWrite), $"Writes to the partition of the records (claims of global values are in others). Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "U-5")]
    public async Task An_empty_commit_does_not_touch_storage()
    {
        var host = Host<Member>(Member.Declare);

        await host.Store<Member>().In("t").BeginUnitOfWork().CommitAsync();

        Check.Equal(0, host.Fake.Calls.Count, $"Backend calls of an empty commit:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "U-7")]
    public async Task Upserts_and_unconditional_deletes_retry()
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var theirs = other.Store<Member>();
        await theirs.AddAsync(new Member("t", "upserted") { City = "Ulm", Badge = "1", Passport = "P1" });
        await theirs.AddAsync(new Member("t", "deleted") { City = "Ulm", Badge = "2", Passport = "P2" });
        var replaced = await theirs.AddAsync(new Member("t", "replaced") { City = "Ulm" });
        var round = 0;
        host.Fake.RunBefore(c => c.IsRecordWrite, async () =>
        {
            round++;
            await theirs.UpsertAsync(new Member("t", "upserted") { City = $"City{round}", Badge = $"1-{round}", Passport = $"P1-{round}" });
            await theirs.UpsertAsync(new Member("t", "deleted") { City = $"City{round}", Badge = $"2-{round}", Passport = $"P2-{round}" });
        }, times: 4);

        await host.Store<Member>().In("t").BeginUnitOfWork()
            .Upsert(new Member("t", "upserted") { City = "mine", Badge = "mine" })
            .Delete<Member>("deleted")
            .Replace(replaced.Value with { City = "mine" }, replaced.ETag)
            .CommitAsync();

        Check.Sequence(["replaced:mine", "upserted:mine"], (await theirs.In("t").Query().ToListAsync()).Select(m => $"{m.Value.Id}:{m.Value.City}"), "Records after a commit with four conflicts on the upserted and the deleted record.");
        await MemberIndexes.AssertConsistentAsync(other, "After a unit of work that had to retry");
    }

    [StorageTheory]
    [InlineData("replace")]
    [InlineData("conditional delete")]
    [InlineData("add")]
    [Trait("Rule", "U-7")]
    public async Task Other_conflicts_do_not_retry(string write)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var theirs = other.Store<Member>();
        var a = await theirs.AddAsync(new Member("t", "a") { City = "Ulm", Passport = "P" });
        host.Fake.RunBefore(c => c.IsRecordWrite, () => theirs.UpsertAsync(new Member("t", write == "add" ? "b" : "a") { City = "theirs" }));
        var unit = host.Store<Member>().In("t").BeginUnitOfWork().Upsert(new Member("t", "c") { City = "mine", Passport = "Q" });
        unit = write switch
        {
            "replace" => unit.Replace(a.Value with { City = "mine" }, a.ETag),
            "conditional delete" => unit.Delete<Member>("a", a.ETag),
            _ => unit.Add(new Member("t", "b") { City = "mine" }),
        };

        var exception = await Check.ThrowsAsync<StorageConflictException>(() => unit.CommitAsync(), $"The record of the {write} changed just before the commit.");

        Check.Equal(write == "add" ? "b" : "a", exception.RowKey, "Record named by the exception.");
        Check.Equal(write == "add" ? typeof(DuplicateKeyException) : typeof(ConcurrencyException), exception.GetType(), "Type of the exception.");
        Check.Null(await theirs.In("t").GetAsync("c"), "Nothing of the unit of work may be written.");
        await MemberIndexes.AssertConsistentAsync(other, $"After a unit of work whose {write} lost against a concurrent change", exactRows: true, "Q");
    }
}
