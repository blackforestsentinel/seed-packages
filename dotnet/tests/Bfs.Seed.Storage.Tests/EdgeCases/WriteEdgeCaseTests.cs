namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC W and the reads of IPartition: ETags of other versions, keys that change only a little, many long keys.</summary>
[Trait("Area", "Writes")]
[Trait("Category", "EdgeCase")]
public abstract class WriteEdgeCaseTests(FakePaging? paging) : FakeStorageTest(paging)
{
    [StorageFact]
    [Trait("Rule", "W-1")]
    [Trait("Rule", "W-3")]
    public async Task The_ETag_of_a_ModifyAsync_that_writes_nothing_is_current()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var added = await store.AddAsync(new Note("f", "a", "1"));

        var read = Check.NotNull(await store.In("f").ModifyAsync("a", _ => null), "ModifyAsync of an existing record whose callback returns null.");
        var unchanged = Check.NotNull(await store.In("f").ModifyAsync("a", n => n), "ModifyAsync whose callback returns the record as it was.");

        Check.Equal(added, read, "A callback returning null writes nothing; the result is the record as read (W-3), with its current ETag.");
        var replaced = await store.ReplaceAsync(unchanged.Value with { Text = "2" }, unchanged.ETag);
        Check.Equal("2", (await store.In("f").GetAsync("a"))?.Value.Text, "The ETag returned by ModifyAsync can be used for the next write (W-1).");
        Check.Equal(true, await store.In("f").DeleteAsync("a", replaced.ETag), "The ETag of ReplaceAsync can be used for DeleteAsync.");
    }

    [StorageFact]
    [Trait("Rule", "W-1")]
    [Trait("Rule", "W-6")]
    public async Task An_ETag_of_another_record_or_of_an_earlier_life_of_this_one_is_a_conflict()
    {
        // The clock stands still: an ETag that only counted time would be the same for every version.
        var store = Host<Note>(Note.Declare).Store<Note>();
        var a = await store.AddAsync(new Note("f", "a", "1"));
        var b = await store.AddAsync(new Note("f", "b", "1"));
        var other = await store.AddAsync(new Note("g", "a", "1"));

        await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(a.Value with { Text = "x" }, b.ETag), "ReplaceAsync of a with the ETag of b.");
        await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(a.Value with { Text = "x" }, other.ETag), "ReplaceAsync of f/a with the ETag of g/a.");
        await Check.ThrowsAsync<ConcurrencyException>(() => store.In("f").DeleteAsync("a", b.ETag), "DeleteAsync of a with the ETag of b.");

        Check.Equal(true, await store.In("f").DeleteAsync("a"), "Deleting a.");
        var again = await store.AddAsync(new Note("f", "a", "2"));
        await Check.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(again.Value with { Text = "x" }, a.ETag), "ReplaceAsync of a with the ETag it had before it was deleted and added again.");
        await Check.ThrowsAsync<ConcurrencyException>(() => store.In("f").DeleteAsync("a", a.ETag), "DeleteAsync of a with the ETag it had before it was deleted and added again.");
        Check.Sequence(["2", "1"], (await store.In("f").GetManyAsync(["a", "b"])).Select(x => x.Value.Text), "Nothing was written by the rejected calls.");
    }

    [StorageTheory]
    [InlineData("A", "a")]
    [InlineData("a", "a ")]
    [InlineData("a", " a")]
    [InlineData("ä", "a\u0308")]
    [InlineData("k", "K")]
    [Trait("Rule", "W-3")]
    [Trait("Rule", "K-6")]
    public async Task ModifyAsync_that_changes_a_key_part_only_slightly_is_rejected(string before, string after)
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await store.AddAsync(new Note(before, before, "1"));
        var what = $"'{before}' changed to '{after}'";

        await Check.ThrowsAsync<InvalidOperationException>(() => store.In(before).ModifyAsync(before, n => n with { Id = after, Text = "2" }), $"ModifyAsync with the key {what}: another key (K-6), so W-3 forbids it.");
        await Check.ThrowsAsync<InvalidOperationException>(() => store.In(before).ModifyAsync(before, n => n with { Folder = after, Text = "2" }), $"ModifyAsync with the partition {what}.");

        Check.Equal(1, await store.QueryAllPartitions().AllowScan().CountAsync(), $"Nothing written after {what}.");
        Check.Equal("1", (await store.In(before).GetAsync(before))?.Value.Text, $"The record is unchanged after {what}.");
    }

    [StorageTheory]
    [InlineData('k', 1000)]
    [InlineData('ü', 200)]
    [InlineData('\'', 300)]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "K-1")]
    public async Task Many_long_keys_are_read_together(char unit, int length)
    {
        // 120 keys that together are far longer than a filter may be (B-3); GetManyAsync must read them anyway.
        var store = Host<Note>(Note.Declare).Store<Note>();
        string KeyOf(int i) => $"{i:D3}" + new string(unit, length - 3);
        var partition = store.In("f");
        await QueryTests.AddAllAsync(partition, Enumerable.Range(0, 120).Select(i => new Note("f", KeyOf(i), $"{i}")));
        var wanted = Enumerable.Range(0, 140).Select(i => (i * 37) % 140).Concat([5, 5, 119]).ToArray();
        var what = $"keys of {length} times '{unit}'";

        var read = await partition.GetManyAsync(wanted.Select(i => (Key)KeyOf(i)));

        Check.Sequence(wanted.Where(i => i < 120).Distinct().Select(i => $"{i}"), read.Select(x => x.Value.Text), $"GetManyAsync of 140 {what}, 20 of them missing, three repeated: in the order asked for, each once, missing ones left out.");
        string[] some = [.. Enumerable.Range(0, 60).Select(i => KeyOf(i * 2))];
        Check.Sequence(Enumerable.Range(0, 60).Select(i => $"{i * 2}"), (await partition.Query().Where(x => some.Contains(x.Id)).ToListAsync()).Select(x => x.Value.Text), $"60 {what} contain Id, in key order.");
    }
}

public sealed class WriteEdgeCaseTests_Fake() : WriteEdgeCaseTests(null);

public sealed class WriteEdgeCaseTests_FakeWithShortPages() : WriteEdgeCaseTests(FakePaging.ShortAndEmpty);
