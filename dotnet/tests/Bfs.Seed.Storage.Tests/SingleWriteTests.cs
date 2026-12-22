using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC W: writes of one record.</summary>
[Trait("Area", "SingleWrites")]
public abstract class SingleWriteTests(StorageEnvironment environment) : StorageTest(environment)
{
    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Add_creates_and_rejects_an_existing_key()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a", "first"));

        var exception = await Check.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(new Note("f", "a", "second")), "The key exists.");

        Check.Equal((Table, "f", "a"), (exception.Table, exception.PartitionKey, exception.RowKey), "Table, PartitionKey and RowKey in the exception.");
        Check.Equal(added, await store.In("f").GetAsync("a"), "The first record is unchanged and has the returned ETag.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Replace_needs_the_current_ETag()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var first = await store.AddAsync(new Note("f", "a", "1"));
        var second = await store.ReplaceAsync(first.Value with { Text = "2" }, first.ETag);

        var exception = await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(first.Value with { Text = "3" }, first.ETag), "The ETag is of the state before the last change.");

        Check.Equal((Table, "f", "a", false), (exception.Table, exception.PartitionKey, exception.RowKey, exception.Deleted), "Table, PartitionKey, RowKey and Deleted in the exception; the record changed but exists.");
        Check.Equal(second, await store.In("f").GetAsync("a"), "The second state is unchanged.");
        Assert.NotEqual(first.ETag, second.ETag);
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Replace_of_a_deleted_record_says_so()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a"));
        await store.In("f").DeleteAsync("a");

        var exception = await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(added.Value, added.ETag), "The record is gone.");

        Check.Equal(true, exception.Deleted, "Deleted in the exception.");
        Check.Null(await store.In("f").GetAsync("a"), "Replace must not create the record again.");
    }

    [StorageFact]
    [Trait("Rule", "W-6")]
    public async Task Replace_with_ETag_All_needs_only_an_existing_record()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await store.AddAsync(new Note("f", "a", "1"));

        var replaced = await store.ReplaceAsync(new Note("f", "a", "2"), ETag.All);

        Check.Equal(replaced, await store.In("f").GetAsync("a"), "The record is replaced, the returned ETag is current.");
        var exception = await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(new Note("f", "b"), ETag.All), "The record does not exist.");
        Check.Equal(true, exception.Deleted, "Deleted in the exception.");
    }

    [StorageFact]
    [Trait("Rule", "W-6")]
    public async Task Default_ETag_is_an_ArgumentException()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a"));

        await Check.ThrowsAsync<ArgumentException>(() => store.ReplaceAsync(added.Value, default), "ReplaceAsync with default(ETag).");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").DeleteAsync("a", default(ETag)), "DeleteAsync with default(ETag).");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").BeginUnitOfWork().Replace(added.Value, default).CommitAsync(), "Replace in a unit of work with default(ETag).");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").BeginUnitOfWork().Delete<Note>("a", default(ETag)).CommitAsync(), "Delete in a unit of work with default(ETag).");
        Check.Equal(added, await store.In("f").GetAsync("a"), "The record is unchanged.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Upsert_creates_and_replaces()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();

        var created = await store.UpsertAsync(new Note("f", "a", "1", 1));
        Check.Equal(created, await store.In("f").GetAsync("a"), "Upsert of a new record.");
        var replaced = await store.UpsertAsync(new Note("f", "a", null, 2));

        Check.Equal(replaced, await store.In("f").GetAsync("a"), "Upsert of an existing record replaces all values, also by null.");
        Check.Equal(new Note("f", "a", null, 2), replaced.Value, "Returned value.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Every_returned_ETag_can_be_used_for_the_next_write()
    {
        foreach (var (name, declare) in new (string, Action<StoreBuilder<Member>>)[] { ("without indexes", s => Member.DeclareWithoutIndexes(s)), ("with indexes", Member.Declare) })
        {
            var store = Host(declare).Store<Member>();
            var partition = store.In("t");
            var stored = await store.AddAsync(new Member("t", "a") { City = "Ulm", Passport = "P" });
            stored = await store.ReplaceAsync(stored.Value with { City = "Bonn" }, stored.ETag);
            stored = await store.ReplaceAsync(stored.Value with { Visits = 1 }, stored.ETag);
            stored = await store.UpsertAsync(stored.Value with { City = "Kiel" });
            stored = await store.ReplaceAsync(stored.Value with { Visits = 2 }, stored.ETag);
            stored = Check.NotNull(await partition.ModifyAsync("a", m => m with { Visits = 3 }), "The record exists.");
            Check.Equal(stored, await partition.GetAsync("a"), $"Value and ETag after the last write of a store {name}.");
            Check.Equal(true, await partition.DeleteAsync("a", stored.ETag), $"Delete with the last ETag of a store {name}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Delete_reports_whether_the_record_existed()
    {
        var partition = Host<Note>(Note.Declare).Store<Note>();
        await partition.AddAsync(new Note("f", "a"));

        Check.Equal(true, await partition.In("f").DeleteAsync("a"), "The record existed.");
        Check.Equal(false, await partition.In("f").DeleteAsync("a"), "The record is gone.");
        Check.Equal(false, await partition.In("f").DeleteAsync("never"), "The record never existed.");
        Check.Null(await partition.In("f").GetAsync("a"), "The record is gone.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Delete_with_an_ETag_of_a_record_that_is_gone_returns_false()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a"));
        await store.In("f").DeleteAsync("a");

        Check.Equal(false, await store.In("f").DeleteAsync("a", added.ETag), "DeleteAsync with the last ETag of a record that was deleted since (W-6): false when it is gone; the exception is for a record that changed.");
        Check.Equal(false, await store.In("f").DeleteAsync("never", ETag.All), "DeleteAsync with ETag.All of a record that never existed.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Delete_with_a_stale_ETag_is_a_conflict()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var first = await store.AddAsync(new Note("f", "a"));
        var second = await store.ReplaceAsync(first.Value with { Count = 1 }, first.ETag);

        var exception = await Check.ThrowsAsync<ConcurrencyException>(() => store.In("f").DeleteAsync("a", first.ETag), "The record changed since.");

        Check.Equal(("f", "a", false), (exception.PartitionKey, exception.RowKey, exception.Deleted), "Record named by the exception.");
        Check.Equal(second, await store.In("f").GetAsync("a"), "The record is still there.");
        Check.Equal(true, await store.In("f").DeleteAsync("a", second.ETag), "Delete with the current ETag.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task GetMany_keeps_the_order_of_the_keys_and_leaves_out_missing_and_duplicate_ones()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        for (var i = 0; i < 130; i++)
        {
            await store.UpsertAsync(new Note("f", $"k{i}"));
        }

        var some = await store.In("f").GetManyAsync(["k7", "missing", "k1", "k7", "k100", "k1"]);
        var all = await store.In("f").GetManyAsync(Enumerable.Range(0, 130).Reverse().Select(i => (Key)$"k{i}"));

        Check.Sequence(["k7", "k1", "k100"], some.Select(n => n.Value.Id), "Order of the keys given, the missing one left out, duplicates once.");
        Check.Sequence(Enumerable.Range(0, 130).Reverse().Select(i => $"k{i}"), all.Select(n => n.Value.Id), "130 keys at once.");
        Check.Sequence([], await store.In("f").GetManyAsync([]), "No keys.");
        Check.Equal(await store.In("f").GetAsync("k7"), some[0], "Value and ETag are those of GetAsync.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task Modify_changes_the_current_value()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await store.AddAsync(new Note("f", "a", "x", 1));

        var modified = Check.NotNull(await store.In("f").ModifyAsync("a", n => n with { Count = n.Count + 1 }), "The record exists.");

        Check.Equal(new Note("f", "a", "x", 2), modified.Value, "Returned value.");
        Check.Equal(modified, await store.In("f").GetAsync("a"), "Stored value and ETag.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task Modify_of_a_missing_record_returns_null_without_calling_back()
    {
        var called = false;

        var result = await Host<Note>(Note.Declare).Store<Note>().In("f").ModifyAsync("missing", n =>
        {
            called = true;
            return n;
        });

        Check.Null(result, "The record does not exist.");
        Assert.False(called, "There is nothing to change, so the callback must not be called.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task Modify_writes_nothing_when_the_callback_returns_null()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a"));

        var result = await store.In("f").ModifyAsync("a", _ => null);

        Check.Equal(added, result, "The callback returned null, so the result is the record as read, with its ETag.");
        Check.Equal(added, await store.In("f").GetAsync("a"), "Value and ETag are unchanged.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task Modify_works_with_a_class_changed_in_place()
    {
        var store = Host<MappingTests.Settable>(s => s.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Count)).Store<MappingTests.Settable>();
        await store.AddAsync(new MappingTests.Settable { Group = "g", Id = "a", Count = 1 });

        await store.In("g").ModifyAsync("a", x =>
        {
            x.Count++;
            return x;
        });

        Check.Equal(2, (await store.In("g").GetAsync("a"))?.Value.Count, "Count after the change in place.");
        Check.Equal(1, await store.In("g").Query().Where(x => x.Count == 2).CountAsync(), "Records with the new value by index.");
        Check.Equal(0, await store.In("g").Query().Where(x => x.Count == 1).CountAsync(), "Records with the old value by index.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task Modify_must_not_change_key_or_partition()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a"));

        await Check.ThrowsAsync<InvalidOperationException>(() => store.In("f").ModifyAsync("a", n => n with { Id = "b" }), "The callback changed the key.");
        await Check.ThrowsAsync<InvalidOperationException>(() => store.In("f").ModifyAsync("a", n => n with { Folder = "g" }), "The callback changed the partition.");

        Check.Sequence([added], await store.QueryAllPartitions().AllowScan().ToListAsync(), "Nothing may be written.");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task An_exception_of_the_callback_passes_through()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a"));
        var error = new FormatException("mine");

        var exception = await Check.ThrowsAsync<FormatException>(() => store.In("f").ModifyAsync("a", _ => throw error), "The callback threw.");

        Assert.Same(error, exception);
        Check.Equal(added, await store.In("f").GetAsync("a"), "The record is unchanged.");
    }

    [StorageFact]
    [Trait("Rule", "W-4")]
    public async Task Modify_keeps_unknown_columns_and_Replace_and_Upsert_drop_them()
    {
        foreach (var key in new[] { "modified", "replaced", "upserted" })
        {
            await WriteRawAsync("f", key, ("Text", "x"), ("Legacy", "kept?"), ("Number", 5L));
        }

        var store = Host<Note>(Note.Declare).Store<Note>();
        await store.In("f").ModifyAsync("modified", n => n with { Text = null, Count = 1 });
        await store.ReplaceAsync(new Note("f", "replaced"), ETag.All);
        await store.UpsertAsync(new Note("f", "upserted"));

        var modified = (await Raw.GetRowAsync(Table, "f", "modified"))!.Columns;
        Check.Equal(("kept?", 5L), (modified.GetValueOrDefault("Legacy"), modified.GetValueOrDefault("Number")), "ModifyAsync keeps the columns Legacy and Number, which belong to no property.");
        Assert.False(modified.ContainsKey("Text"), "ModifyAsync set Text to null, so its column must be gone.");
        Assert.False((await Raw.GetRowAsync(Table, "f", "replaced"))!.Columns.ContainsKey("Legacy"), "ReplaceAsync does not keep unknown columns.");
        Assert.False((await Raw.GetRowAsync(Table, "f", "upserted"))!.Columns.ContainsKey("Legacy"), "UpsertAsync does not keep unknown columns.");
    }

    [StorageFact]
    [Trait("Rule", "W-7")]
    public async Task A_null_value_is_an_ArgumentNullException()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();

        await Check.ThrowsAsync<ArgumentNullException>(() => store.AddAsync(null!), "AddAsync(null).");
        await Check.ThrowsAsync<ArgumentNullException>(() => store.ReplaceAsync(null!, ETag.All), "ReplaceAsync(null).");
        await Check.ThrowsAsync<ArgumentNullException>(() => store.UpsertAsync(null!), "UpsertAsync(null).");
        await Check.ThrowsAsync<ArgumentNullException>(() => store.In("f").BeginUnitOfWork().Add<Note>(null!).CommitAsync(), "Add(null) in a unit of work.");
    }
}

public sealed class SingleWriteTests_Fake() : SingleWriteTests(new FakeEnvironment());

public sealed class SingleWriteTests_FakeWithShortPages() : SingleWriteTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class SingleWriteTests_Azurite() : SingleWriteTests(new AzuriteEnvironment());

/// <summary>SPEC W: number of calls, retries and races. Needs the fake.</summary>
[Trait("Area", "SingleWrites")]
public sealed class SingleWriteConcurrencyTests() : FakeStorageTest
{
    /// <summary>No property of it can overflow: no string, byte[] or JSON property besides the keys.</summary>
    public sealed record Gauge(string Site, string Id)
    {
        public int Count { get; init; }

        public long? Size { get; init; }

        public bool Active { get; init; }

        public double Weight { get; init; }

        public decimal Price { get; init; }

        public Guid Reference { get; init; }

        public DateTimeOffset? At { get; init; }

        public DateOnly Day { get; init; }

        public TimeSpan Span { get; init; }

        public Status Status { get; init; }
    }

    [StorageFact]
    [Trait("Rule", "W-2")]
    public async Task Add_without_indexes_makes_one_backend_call()
    {
        var host = Host<Note>(Note.Declare);

        await host.Store<Note>().AddAsync(new Note("f", "a", "x"));

        Check.Equal(1, host.Fake.Calls.Count, $"Backend calls of AddAsync in a store without indexes, for a value that does not overflow:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "W-2")]
    public async Task Replace_makes_one_backend_call_if_no_property_can_overflow()
    {
        var host = Host<Gauge>(s => s.Partition(x => x.Site).Key(x => x.Id));
        var store = host.Store<Gauge>();
        var value = new Gauge("s", "a") { Count = 1, Size = 2, Active = true, Weight = 1.5, Price = 9.99m, Reference = Guid.NewGuid(), At = Start, Day = new(2026, 1, 15), Span = TimeSpan.FromMinutes(5), Status = Status.Open };
        var added = await store.AddAsync(value);
        Check.Equal(1, host.Fake.Calls.Count, $"Backend calls of AddAsync in a store without indexes:\n{host.Fake.Log}");
        host.Fake.ClearLog();

        var replaced = await store.ReplaceAsync(value with { Count = 2, Size = null }, added.ETag);

        Check.Equal(1, host.Fake.Calls.Count, $"Backend calls of ReplaceAsync in a store without indexes, whose type has no string, byte[] or JSON property besides its keys, so that there is no old blob to look for:\n{host.Fake.Log}");
        host.Fake.ClearLog();
        await store.ReplaceAsync(value with { Count = 3 }, ETag.All);
        Check.Equal(1, host.Fake.Calls.Count, $"Backend calls of ReplaceAsync with ETag.All for the same type:\n{host.Fake.Log}");
        Check.Equal(value with { Count = 3 }, (await store.In("s").GetAsync("a"))?.Value, "The record after both replacements.");
        await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(value, added.ETag), "The single call is still conditional: an old ETag is a conflict.");
        Assert.True(replaced.ETag != added.ETag, "The ETag returned by ReplaceAsync must be the new one.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    [Trait("Rule", "U-1")]
    public async Task A_missing_record_of_a_type_without_anything_to_look_up_is_deleted_like_any_other()
    {
        // No index and no property that can overflow: nothing forces the library to read before it writes.
        var host = Host<Gauge>(s => s.Partition(x => x.Site).Key(x => x.Id));
        var partition = host.Store<Gauge>().In("s");

        Check.Equal(false, await partition.DeleteAsync("missing"), "DeleteAsync of a record that does not exist, in a store without indexes whose type has no string, byte[] or JSON property.");
        var exception = await Check.Capture(() => partition.BeginUnitOfWork().Delete<Gauge>("missing").Add(new Gauge("s", "a") { Count = 1 }).Delete<Gauge>("missing too").CommitAsync());
        Assert.True(exception is null, $"A unit of work that adds a record and deletes two that do not exist, without ETag: deleting a missing record unconditionally is no conflict, but: {exception}");
        Check.Sequence(["a"], (await partition.Query().ToListAsync()).Select(x => x.Value.Id), "Records after that unit of work.");
        Check.Equal(true, await partition.DeleteAsync("a"), "DeleteAsync of the record that exists.");
        Check.Equal(false, await partition.DeleteAsync("a"), "DeleteAsync of the same record again.");
        Check.Equal(0, Storage.Rows(Table).Count, "Rows left in the table.");
    }

    [StorageFact]
    [Trait("Rule", "W-2")]
    [Trait("Rule", "M-6")]
    public async Task Replace_finds_the_old_blob_of_a_property_that_can_overflow()
    {
        var host = Host<Note>(Note.Declare);
        var added = await host.Store<Note>().AddAsync(new Note("f", "a", new string('x', 40_000)));
        Check.Equal(1, Storage.BlobNames.Count, "Blobs after adding a text of 40,000 characters.");

        // Another instance, so that nothing the first one remembers about the record helps.
        await Host<Note>(Note.Declare).Store<Note>().ReplaceAsync(new Note("f", "a", "short"), added.ETag);

        Check.Sequence([], Storage.BlobNames, "ReplaceAsync by an instance that has never read the record: the blob of the old value must be deleted, so it has to read first.");
        Check.Equal("short", (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "Text after the replacement.");
    }

    [StorageTheory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [Trait("Rule", "W-3")]
    public async Task Modify_makes_at_most_5_attempts_with_fresh_data(int conflicts, bool succeeds)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        await other.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm" });
        host.Fake.RunBefore(c => c.IsRecordWrite, () => other.Store<Member>().In("t").ModifyAsync("a", m => m with { Score = (m.Score ?? 0) + 1 }), times: conflicts);
        var seen = new List<int?>();

        var exception = await Check.Capture(() => host.Store<Member>().In("t").ModifyAsync("a", m =>
        {
            seen.Add(m.Score);
            return m with { Visits = m.Visits + 1 };
        }));

        Check.Sequence(Enumerable.Range(0, Math.Min(conflicts + 1, 5)).Select(i => i == 0 ? (int?)null : i), seen, $"Score that each call of the callback saw, with {conflicts} concurrent change(s): at most 5 calls, each with fresh data.");
        if (succeeds)
        {
            Check.Null(exception, $"ModifyAsync must succeed after {conflicts} conflict(s).");
        }
        else
        {
            var conflict = exception as ConcurrencyException;
            Assert.True(conflict is not null, $"After 5 failed attempts ModifyAsync must throw ConcurrencyException, but: {exception?.ToString() ?? "no exception"}");
            Check.Equal(("t", "a", false), (conflict!.PartitionKey, conflict.RowKey, conflict.Deleted), "Record named by the exception.");
        }

        Check.Equal((conflicts, succeeds ? 1 : 0), ((await other.Store<Member>().In("t").GetAsync("a"))!.Value.Score, (await other.Store<Member>().In("t").GetAsync("a"))!.Value.Visits), "Score and Visits: no change may be lost.");
        await MemberIndexes.AssertConsistentAsync(other, $"After ModifyAsync with {conflicts} conflict(s)");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "W-3")]
    public async Task Modify_returns_null_if_the_record_vanishes_in_between(bool indexes)
    {
        Action<StoreBuilder<Member>> declare = indexes ? Member.Declare : s => Member.DeclareWithoutIndexes(s);
        var (host, other) = (Host(declare), Host(declare));
        await other.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm", Badge = "1", Passport = "P" });
        host.Fake.RunBefore(c => c.IsRecordWrite, () => other.Store<Member>().In("t").DeleteAsync("a"));

        var result = await host.Store<Member>().In("t").ModifyAsync("a", m => m with { City = "Bonn", Passport = "Q" });

        Check.Null(result, "The record was deleted between read and write.");
        Check.Equal(0, Storage.Rows(Table).Count, "ModifyAsync must not bring the record, index rows or claims back.");
    }

    [StorageTheory]
    [InlineData("changed")]
    [InlineData("deleted")]
    [InlineData("created")]
    [Trait("Rule", "W-5")]
    public async Task Upsert_wins_against_concurrent_changes(string change)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var theirs = other.Store<Member>();
        if (change != "created")
        {
            await theirs.AddAsync(new Member("t", "a") { City = "Ulm", Badge = "0", Passport = "P0" });
        }

        var round = 0;
        host.Fake.RunBefore(c => c.IsRecordWrite, async () =>
        {
            round++;
            if (change == "deleted")
            {
                await theirs.In("t").DeleteAsync("a");
            }
            else
            {
                await theirs.UpsertAsync(new Member("t", "a") { City = $"City{round}", Badge = $"{round}", Passport = $"P{round}" });
            }
        }, times: change == "changed" ? 4 : 1);
        var mine = new Member("t", "a") { City = "Bonn", Score = 1, Badge = "mine", Passport = "mine" };

        var result = await host.Store<Member>().UpsertAsync(mine);

        Check.Equal(mine, result.Value, "Returned value.");
        Check.Sequence([result], await theirs.In("t").Query().ToListAsync(), $"Upsert is unconditional: it must win although the record was {change} just before.");
        await MemberIndexes.AssertConsistentAsync(other, $"After an upsert of a record that was {change} just before", exactRows: true, "0", "1", "P0", "P1", "P4");
    }

    [StorageTheory]
    [InlineData("changed", true)]
    [InlineData("deleted", false)]
    [Trait("Rule", "W-5")]
    public async Task Unconditional_Delete_wins_against_concurrent_changes(string change, bool existed)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var theirs = other.Store<Member>();
        await theirs.AddAsync(new Member("t", "a") { City = "Ulm", Badge = "0", Passport = "P0" });
        var round = 0;
        host.Fake.RunBefore(c => c.IsRecordWrite, async () =>
        {
            round++;
            if (change == "deleted")
            {
                await theirs.In("t").DeleteAsync("a");
            }
            else
            {
                await theirs.UpsertAsync(new Member("t", "a") { City = $"City{round}", Badge = $"{round}", Passport = $"P{round}" });
            }
        }, times: existed ? 4 : 1);

        var result = await host.Store<Member>().In("t").DeleteAsync("a");

        Check.Equal(existed, result, $"Result of DeleteAsync for a record that was {change} just before.");
        Check.Equal(0, Storage.Rows(Table).Count, "Record, index rows and claims must be gone.");
    }

    [StorageTheory]
    [InlineData("UpsertAsync")]
    [InlineData("DeleteAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "W-5")]
    [Trait("Rule", "U-7")]
    public async Task A_write_that_loses_against_a_change_every_time_gives_up(string write)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var theirs = other.Store<Member>();
        await theirs.AddAsync(new Member("t", "a") { City = "Ulm", Badge = "0" });
        await theirs.AddAsync(new Member("t", "b") { City = "Ulm" });
        var rounds = 0;

        // Whenever the write is about to commit, another instance has just changed the record. After 20 times it stops, so that nothing can run forever.
        host.Fake.RunBefore(c => c.IsRecordWrite, async () =>
        {
            rounds++;
            await theirs.UpsertAsync(new Member("t", "a") { City = $"City{rounds}", Badge = $"{rounds}" });
        }, times: 20);
        var mine = new Member("t", "a") { City = "Bonn", Badge = "mine" };

        var exception = await Check.Capture(() => write switch
        {
            "UpsertAsync" => host.Store<Member>().UpsertAsync(mine),
            "DeleteAsync" => host.Store<Member>().In("t").DeleteAsync("a"),
            _ => host.Store<Member>().In("t").BeginUnitOfWork().Upsert(mine).Delete<Member>("b").CommitAsync(),
        });

        var what = $"{write} of a record with index rows, which another instance changes just before every attempt to commit";
        Assert.True(rounds == 5, $"{what}: it makes up to 5 attempts and then gives up (W-5, U-7), but it tried to commit {rounds} times{(rounds == 20 ? " and only stopped because the other instance did" : "")}.");
        Assert.True(exception is ConcurrencyException, $"{what}: after the last attempt it must throw a ConcurrencyException (W-5), but: {exception?.ToString() ?? "it reported success"}");
        var conflict = (ConcurrencyException)exception!;
        Check.Equal((Table, "t", "a"), (conflict.Table, conflict.PartitionKey, conflict.RowKey), $"{what}: the record named by the ConcurrencyException after the last attempt.");
        Check.Sequence([$"a:City{rounds}:{rounds}", "b:Ulm:"], (await theirs.In("t").Query().ToListAsync()).Select(m => $"{m.Value.Id}:{m.Value.City}:{m.Value.Badge}"), $"{what}: records afterwards, as the other instance wrote them last.");
        await MemberIndexes.AssertConsistentAsync(other, $"After a {write} that gave up", exactRows: true, "mine", "0");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    public async Task Conditional_writes_do_not_retry_after_a_concurrent_change()
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var added = await other.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm" });
        Stored<Member>? theirs = null;
        host.Fake.RunBefore(c => c.IsRecordWrite, async () => theirs = await other.Store<Member>().UpsertAsync(added.Value with { City = "Kiel" }));

        await Check.ThrowsAsync<ConcurrencyException>(() => host.Store<Member>().ReplaceAsync(added.Value with { City = "Bonn" }, added.ETag), "The record changed just before the write.");

        Check.Equal(theirs, await other.Store<Member>().In("t").GetAsync("a"), "The concurrent change stays.");
        await MemberIndexes.AssertConsistentAsync(other, "After a ReplaceAsync that lost against a concurrent change");
    }

    [StorageFact]
    [Trait("Rule", "W-3")]
    public async Task Concurrent_Modify_calls_lose_no_change()
    {
        var hosts = new[] { Host<Member>(Member.Declare), Host<Member>(Member.Declare), Host<Member>(Member.Declare) };
        await hosts[0].Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm" });

        // Three writers at once need at most three attempts each.
        for (var round = 0; round < 20; round++)
        {
            await Task.WhenAll(hosts.Select(h => h.Store<Member>().In("t").ModifyAsync("a", m => m with { Visits = m.Visits + 1, Score = m.Visits + 1 })));
        }

        Check.Equal(60, (await hosts[0].Store<Member>().In("t").GetAsync("a"))!.Value.Visits, "Visits after 60 increments by three instances.");
        await MemberIndexes.AssertConsistentAsync(hosts[0], "After concurrent ModifyAsync calls");
    }
}

/// <summary>SPEC B-6, B-7: errors of the backend and cancellation. Needs the fake.</summary>
[Trait("Area", "Backend")]
public sealed class BackendErrorTests() : FakeStorageTest
{
    private static readonly Dictionary<string, Func<TestHost, CancellationToken, Task>> Operations = new()
    {
        ["AddAsync"] = (h, t) => h.Store<Member>().AddAsync(new Member("t", "new") { City = "Ulm", Passport = "new" }, t),
        ["ReplaceAsync"] = (h, t) => h.Store<Member>().ReplaceAsync(new Member("t", "a") { City = "Bonn" }, ETag.All, t),
        ["UpsertAsync"] = (h, t) => h.Store<Member>().UpsertAsync(new Member("t", "a") { City = "Bonn" }, t),
        ["GetAsync"] = (h, t) => h.Store<Member>().In("t").GetAsync("a", t),
        ["GetManyAsync"] = (h, t) => h.Store<Member>().In("t").GetManyAsync(["a", "b"], t),
        ["ModifyAsync"] = (h, t) => h.Store<Member>().In("t").ModifyAsync("a", m => m with { City = "Bonn" }, t),
        ["DeleteAsync"] = (h, t) => h.Store<Member>().In("t").DeleteAsync("a", cancellationToken: t),
        ["FindByUniqueAsync of the partition"] = (h, t) => h.Store<Member>().In("t").FindByUniqueAsync("Email", "a@x", t),
        ["FindByUniqueAsync of the store"] = (h, t) => h.Store<Member>().FindByUniqueAsync("Passport", "P", t),
        ["unit of work"] = (h, t) => h.Store<Member>().In("t").BeginUnitOfWork().Upsert(new Member("t", "a")).CommitAsync(t),
        ["ToListAsync"] = (h, t) => h.Store<Member>().In("t").Query().ToListAsync(t),
        ["ToListAsync by index"] = (h, t) => h.Store<Member>().In("t").Query().Where(x => x.City == "Ulm").ToListAsync(t),
        ["FirstOrDefaultAsync"] = (h, t) => h.Store<Member>().In("t").Query().FirstOrDefaultAsync(t),
        ["CountAsync"] = (h, t) => h.Store<Member>().In("t").Query().CountAsync(t),
        ["PageAsync"] = (h, t) => h.Store<Member>().In("t").Query().PageAsync(10, null, t),
        ["AsAsyncEnumerable"] = async (h, t) =>
        {
            await foreach (var _ in h.Store<Member>().QueryAllPartitions().AllowScan().AsAsyncEnumerable(t))
            {
            }
        },
    };

    public static TheoryData<string> OperationNames => [.. Operations.Keys];

    [StorageTheory, MemberData(nameof(OperationNames))]
    [Trait("Rule", "B-6")]
    public async Task Errors_of_the_backend_pass_through_unchanged(string operation)
    {
        var host = await HostWithDataAsync();
        var error = new RequestFailedException(503, "The server is busy.");
        host.Fake.FailBefore(_ => true, error);

        var exception = await Check.ThrowsAsync<RequestFailedException>(() => Operations[operation](host, default), $"The first backend call of {operation} fails with 503.");

        Assert.Same(error, exception);
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("DeleteAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "B-6")]
    [Trait("Rule", "I-1")]
    public async Task Errors_of_the_record_write_pass_through_and_leave_records_and_indexes_consistent(string operation)
    {
        var host = await HostWithDataAsync();
        var error = new RequestFailedException(500, "Broken.");
        host.Fake.FailBefore(c => c.IsRecordWrite, error);

        var exception = await Check.ThrowsAsync<RequestFailedException>(() => Operations[operation](host, default), $"The write of {operation} fails with 500.");

        Assert.Same(error, exception);
        Check.Equal(new Member("t", "a") { City = "Ulm", Email = "a@x", Passport = "P" }, (await host.Store<Member>().In("t").GetAsync("a"))?.Value, "The record is unchanged.");
        await MemberIndexes.AssertConsistentAsync(host, $"After {operation} failed with a backend error", exactRows: true, "new");
    }

    [StorageTheory]
    [InlineData("ReplaceAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("DeleteAsync")]
    [Trait("Rule", "I-1")]
    public async Task Index_and_records_agree_if_only_the_answer_of_a_write_is_lost(string operation)
    {
        var host = Host<Member>(Member.Declare);
        await host.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm", Score = 1 });
        host.Fake.FailAfter(c => c.IsRecordWrite, new RequestFailedException(500, "answer lost"));

        await Check.Capture(() => Operations[operation](host, default));

        await MemberIndexes.AssertConsistentAsync(host, $"After {operation} took effect, but its answer was lost");
    }

    /// <summary>Writes that give the global value "new" to a record: to the new "b", or to "a", which has "old".</summary>
    private static readonly Dictionary<string, Func<TestHost, Task>> NewPassport = new()
    {
        ["AddAsync"] = h => h.Store<Member>().AddAsync(new Member("t", "b") { City = "Ulm", Passport = "new" }),
        ["ReplaceAsync"] = h => h.Store<Member>().ReplaceAsync(new Member("t", "a") { City = "Bonn", Passport = "new" }, ETag.All),
        ["UpsertAsync"] = h => h.Store<Member>().UpsertAsync(new Member("t", "a") { City = "Bonn", Passport = "new" }),
        ["ModifyAsync"] = h => h.Store<Member>().In("t").ModifyAsync("a", m => m with { Passport = "new" }),
        ["unit of work"] = h => h.Store<Member>().In("t").BeginUnitOfWork().Add(new Member("t", "b") { Passport = "new" }).Upsert(new Member("t", "a") { City = "Bonn" }).CommitAsync(),
    };

    public static TheoryData<string, bool> LostAnswers
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var operation in NewPassport.Keys)
            {
                data.Add(operation, false);
                data.Add(operation, true);
            }

            return data;
        }
    }

    [StorageTheory, MemberData(nameof(LostAnswers))]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-11")]
    public async Task A_write_whose_answer_is_lost_keeps_the_claim_of_its_global_value(string operation, bool readsFailToo)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        await other.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm", Passport = "old" });
        var (error, blind) = (new RequestFailedException(500, "answer lost"), new RequestFailedException(503, "cannot read"));
        var written = false;
        host.Fake.RunAfter(c => c.IsRecordWrite, () => Task.FromResult(written = true));
        host.Fake.FailAfter(c => c.IsRecordWrite, error);
        if (readsFailToo)
        {
            host.Fake.FailBefore(c => written && c.IsRead, blind, times: int.MaxValue);
        }

        var situation = $"{operation}: the write of the record took effect, but threw{(readsFailToo ? ", and every read after it fails, so the library cannot find out" : "")}";
        var exception = await Check.ThrowsAsync<RequestFailedException>(() => NewPassport[operation](host), $"{situation}.");

        Assert.True(ReferenceEquals(error, exception), $"{situation}. The exception of the write must pass through (B-8), but was: {exception}\nCalls:\n{host.Fake.Log}");
        var owner = operation is "AddAsync" or "unit of work" ? "b" : "a";
        Check.Equal(owner, (await other.Store<Member>().FindByUniqueAsync("Passport", "new"))?.Value.Id, $"{situation}. The record has the value, so its claim must not be released: FindByUniqueAsync finds this record. Calls:\n{host.Fake.Log}");
        Time.Advance(TimeSpan.FromMinutes(30));
        await Check.ThrowsAsync<UniqueConstraintException>(() => other.Store<Member>().AddAsync(new Member("u", "x") { Passport = "new" }), $"{situation}. Half an hour later a record of another partition wants the value, which record {owner} has.");
        await MemberIndexes.AssertConsistentAsync(other, situation, exactRows: false, owner == "a" || operation == "unit of work" ? ["old"] : []);
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-12")]
    public async Task A_write_that_failed_while_nothing_can_be_read_can_be_repeated_at_once(string operation)
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var a = await other.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm", Passport = "old" });
        var (error, blind) = (new RequestFailedException(500, "not written"), new RequestFailedException(503, "cannot read"));
        var failed = false;
        host.Fake.RunBefore(c => c.IsRecordWrite, () => Task.FromResult(failed = true));
        host.Fake.FailBefore(c => c.IsRecordWrite, error);
        host.Fake.FailBefore(c => failed && c.IsRead, blind, times: int.MaxValue);

        var situation = $"{operation}: the write of the record failed without effect, and every read after it fails, so the library cannot find out";
        var exception = await Check.ThrowsAsync<RequestFailedException>(() => NewPassport[operation](host), $"{situation}.");

        Assert.True(ReferenceEquals(error, exception), $"{situation}. The exception of the write must pass through (B-8), but was: {exception}\nCalls:\n{host.Fake.Log}");
        Check.Sequence([a], await other.Store<Member>().QueryAllPartitions().AllowScan().ToListAsync(), $"{situation}. Records afterwards: only a, unchanged.");
        Check.Null(await other.Store<Member>().FindByUniqueAsync("Passport", "new"), $"{situation}. No record has the value 'new'.");
        await MemberIndexes.AssertConsistentAsync(other, situation, exactRows: false);

        await NewPassport[operation](other);

        Check.Equal(operation == "ReplaceAsync" ? "a" : "b", (await other.Store<Member>().FindByUniqueAsync("Passport", "new"))?.Value.Id, $"{situation}. Whatever was left in place belongs to this record, so another instance can repeat the write at once (I-12).");
        await MemberIndexes.AssertConsistentAsync(other, $"{situation}, and the write was repeated", exactRows: false, operation == "AddAsync" ? [] : ["old"]);
    }

    [StorageTheory, MemberData(nameof(OperationNames))]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_cancels(string operation)
    {
        var host = await HostWithDataAsync();
        var before = Storage.Rows(Table);

        await Check.ThrowsAsync<OperationCanceledException>(() => Operations[operation](host, new CancellationToken(true)), $"{operation} with a cancelled token.");

        Check.Sequence(before.Select(r => (r.PartitionKey, r.RowKey, r.ETag)), Storage.Rows(Table).Select(r => (r.PartitionKey, r.RowKey, r.ETag)), $"{operation} with a cancelled token must write nothing.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task Cancelling_during_a_query_ends_it()
    {
        var host = Host<Note>(Note.Declare);
        for (var i = 0; i < 30; i++)
        {
            await host.Store<Note>().AddAsync(new Note("f", $"{i:D2}"));
        }

        host.Fake.Paging = new FakePaging(5);
        using var cancellation = new CancellationTokenSource();
        var seen = 0;

        await Check.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in host.Store<Note>().In("f").Query().AsAsyncEnumerable(cancellation.Token))
            {
                if (++seen == 3)
                {
                    await cancellation.CancelAsync();
                }
            }
        }, "The token was cancelled after three of 30 records; pages have 5 rows.");

        Assert.True(seen < 30, $"The query went on after the cancellation and returned {seen} records.");
    }

    private async Task<TestHost> HostWithDataAsync()
    {
        var host = Host<Member>(Member.Declare);
        await host.Store<Member>().AddAsync(new Member("t", "a") { City = "Ulm", Email = "a@x", Passport = "P" });
        host.Fake.ClearLog();
        return host;
    }
}
