using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC K: keys at their limits, with adversarial text, dates and case.</summary>
[Trait("Area", "Keys")]
[Trait("Category", "EdgeCase")]
public abstract class KeyEdgeCaseTests(FakePaging? paging) : FakeStorageTest(paging)
{
    /// <summary>Units a long key is made of: plain, reserved in keys of Table Storage, escaped by URLs or JSON, multibyte, half a pair.</summary>
    public static TheoryData<string> Units => ["k", "@", "~", "|", "%", "/", "\\", "#", "?", "'", "\n", "\0", "ü", "€", "😀", "\ud800", "%2F"];

    // K-1: what is whitespace

    [StorageTheory]
    [InlineData("\u2003")]
    [InlineData("\u3000")]
    [InlineData("\u2028")]
    [InlineData("\u0085")]
    [InlineData("\u1680")]
    [InlineData("\u00a0 \u2003\t\u3000")]
    [Trait("Rule", "K-1")]
    public async Task Key_parts_of_other_whitespace_only_are_rejected(string text)
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var what = $"A key part of whitespace only ({string.Join(" ", text.Select(c => $"U+{(int)c:X4}"))})";

        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note("f", text)), $"{what} as the key.");
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note(text, "k")), $"{what} as the partition.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").GetAsync(text), $"{what} in GetAsync.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written.");
    }

    [StorageFact]
    [Trait("Rule", "K-1")]
    [Trait("Rule", "K-2")]
    public async Task Invisible_characters_that_are_not_whitespace_are_keys_of_their_own()
    {
        string[] keys = ["\u200b", "\u200b\u200b", "\ufeff", "\0", "\0\0", "\u00ad", "\u2060", "\u200b\0"];
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var key in keys)
        {
            var exception = await Check.Capture(() => store.AddAsync(new Note("f", key, Escape(key))));
            Assert.True(exception is null, $"The key '{Escape(key)}' has no whitespace-only text (K-1), so it must work (K-2); a DuplicateKeyException means that it collides with another one: {exception}");
        }

        foreach (var key in keys)
        {
            Check.Equal(Escape(key), (await store.In("f").GetAsync(key))?.Value.Text, $"GetAsync of the key '{Escape(key)}'.");
            Check.Sequence([Escape(key)], (await store.In("f").Query().Where(x => x.Id == key).ToListAsync()).Select(x => x.Value.Text), $"Where(Id == '{Escape(key)}').");
        }
    }

    // K-2: half surrogate pairs

    [StorageFact]
    [Trait("Rule", "K-2")]
    public async Task Unpaired_surrogates_are_keys_of_their_own()
    {
        // A lossy conversion to UTF-8 turns every half pair into U+FFFD, so all of these would become one key.
        string[] keys = ["\ud800", "\udbff", "\udc00", "\udfff", "\ufffd", "\ud800\udc00", "\udc00\ud800", "a\ud800", "a\ufffd", "\ud800a", "?", "\ud83d", "😀"];
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var key in keys)
        {
            var exception = await Check.Capture(() => store.AddAsync(new Note("f", key, Escape(key))));
            Assert.True(exception is null, $"Adding the key '{Escape(key)}': any string that is not whitespace only works as a key part (K-2); a DuplicateKeyException means that it collides with another one: {exception}");
        }

        foreach (var key in keys)
        {
            var read = Check.NotNull(await store.In("f").GetAsync(key), $"GetAsync of the key '{Escape(key)}'.");
            Check.Equal(Escape(key), Escape(read.Value.Id), $"The key property of the record with the key '{Escape(key)}' (M-8).");
            Check.Equal(Escape(key), read.Value.Text, $"The record with the key '{Escape(key)}'.");
            Check.Sequence([Escape(key)], (await store.In("f").Query().Where(x => x.Id == key).ToListAsync()).Select(x => x.Value.Text), $"Where(Id == '{Escape(key)}').");
        }

        Check.Equal(keys.Length, await store.In("f").Query().CountAsync(), "All records are in the partition.");
    }

    [StorageFact]
    [Trait("Rule", "K-2")]
    public async Task Unpaired_surrogates_are_partitions_of_their_own()
    {
        string[] partitions = ["\ud800", "\udc00", "\ufffd", "\ud800\udc00", "\udc00\ud800"];
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var partition in partitions)
        {
            var exception = await Check.Capture(() => store.AddAsync(new Note(partition, "k", Escape(partition))));
            Assert.True(exception is null, $"Adding to the partition '{Escape(partition)}' (K-2): {exception}");
        }

        foreach (var partition in partitions)
        {
            Check.Sequence([Escape(partition)], (await store.In(partition).Query().ToListAsync()).Select(x => x.Value.Text), $"Records of the partition '{Escape(partition)}'.");
        }
    }

    // K-1: the limit of 1,024 characters after encoding

    [StorageTheory, MemberData(nameof(Units))]
    [Trait("Rule", "K-1")]
    [Trait("Rule", "B-3")]
    public async Task A_long_key_of_any_text_works_or_is_an_ArgumentException(string unit)
    {
        var host = Host(s => s
            .AddStore<Note>(Table, Note.Declare)
            .AddStore<KeyTests.Pair>(Env.OtherTable, b => b.Kind("pair").SinglePartition("all").Key(x => x.A, x => x.B)));
        var notes = host.Store<Note>();
        var pairs = host.Store<KeyTests.Pair>();
        foreach (var length in new[] { 2, 171, 172, 205, 206, 256, 257, 341, 342, 343, 512, 513, 1023, 1024, 1025 })
        {
            var text = "x" + string.Concat(Enumerable.Repeat(unit, (length - 1) / unit.Length));
            var what = $"{text.Length} characters of '{Escape(unit)}'";

            await ExpectAsync($"the key of {what}", () => notes.AddAsync(new Note("f", text)), async () =>
            {
                Check.Equal(text, (await notes.In("f").GetAsync(text))?.Value.Id, $"GetAsync of the key of {what}.");
                Check.Equal(1, await notes.In("f").Query().Where(x => x.Id == text).CountAsync(), $"Where(Id == the key of {what}).");
                Check.Equal(true, await notes.In("f").DeleteAsync(text), $"DeleteAsync of the key of {what}.");
            }, () => notes.In("f").GetAsync(text));

            await ExpectAsync($"the partition of {what}", () => notes.AddAsync(new Note(text, "k")), async () =>
            {
                Check.Equal(1, await notes.In(text).Query().CountAsync(), $"A query of the partition of {what}.");
                Check.Equal(true, await notes.In(text).DeleteAsync("k"), $"DeleteAsync in the partition of {what}.");
            }, () => notes.In(text).GetAsync("k"));

            var half = text[..(text.Length / 2)];
            await ExpectAsync($"a key of two parts of {half.Length} characters of '{Escape(unit)}' in a store with a kind", () => pairs.AddAsync(new KeyTests.Pair(half, half)), async () =>
            {
                Check.Equal(new KeyTests.Pair(half, half), (await pairs.In("all").GetAsync(Key.Of(half, half)))?.Value, $"GetAsync of the key of two parts of {what}.");
                Check.Equal(true, await pairs.In("all").DeleteAsync(Key.Of(half, half)), $"DeleteAsync of the key of two parts of {what}.");
            }, () => pairs.In("all").GetAsync(Key.Of(half, half)));
        }

        Check.Equal(0, (await RawRowsAsync()).Count + (await RawRowsAsync(Env.OtherTable)).Count, "Every record that was added was deleted again, and nothing else was written.");

        // K-1: a key is either accepted and works everywhere, or it is an ArgumentException everywhere; never a request the backend rejects.
        static async Task ExpectAsync(string what, Func<Task> add, Func<Task> works, Func<Task> read)
        {
            var exception = await Check.Capture(add);
            if (exception is null)
            {
                await works();
                return;
            }

            Assert.True(exception is ArgumentException, $"Adding a record with {what}: K-1 allows only an ArgumentException for a key that is too long after encoding. It threw: {exception}");
            await Check.ThrowsAsync<ArgumentException>(read, $"GetAsync with {what}, which AddAsync rejected as too long, must be rejected the same way (K-1).");
        }
    }

    [StorageTheory, MemberData(nameof(Units))]
    [Trait("Rule", "I-2")]
    [Trait("Rule", "K-1")]
    [Trait("Rule", "N-6")]
    public async Task The_longest_key_a_store_accepts_works_with_every_index_and_TrackAdded(string unit)
    {
        // The longest key of this text that the store accepts without indexes, found by bisection.
        var plain = Host(s => s.AddStore<Member>(Env.OtherTable, b => Member.DeclareWithoutIndexes(b))).Store<Member>();
        string KeyOf(int times) => "x" + string.Concat(Enumerable.Repeat(unit, times));
        async Task<bool> AcceptsAsync(int times)
        {
            if (await Check.Capture(() => plain.AddAsync(new Member("t", KeyOf(times)))) is { } exception)
            {
                Assert.True(exception is ArgumentException, $"Adding a record with a key of {KeyOf(times).Length} characters of '{Escape(unit)}' to a store without indexes threw: {exception}");
                return false;
            }

            await plain.In("t").DeleteAsync(KeyOf(times));
            return true;
        }

        var (accepted, rejected) = (0, 1100 / unit.Length);
        Assert.True(await AcceptsAsync(accepted), $"The key 'x' must be accepted.");
        if (await AcceptsAsync(rejected))
        {
            accepted = rejected;
        }

        while (rejected - accepted > 1)
        {
            var middle = (accepted + rejected) / 2;
            (accepted, rejected) = await AcceptsAsync(middle) ? (middle, rejected) : (accepted, middle);
        }

        var host = Host<Member>(s =>
        {
            Member.Declare(s);
            s.TrackAdded(acrossPartitions: true);
        });
        var store = host.Store<Member>();
        var partition = store.In("t");
        string[] keys = [KeyOf(accepted), KeyOf(accepted - 1)];
        var added = new List<Stored<Member>>();
        for (var i = 0; i < keys.Length; i++)
        {
            var member = new Member("t", keys[i]) { City = "Ulm", Score = i, Email = $"m{i}@x", Badge = $"b{i}", Passport = $"p{i}" };
            var exception = await Check.Capture(async () => added.Add(await store.AddAsync(member)));
            Assert.True(exception is null, $"A key of {keys[i].Length} characters of '{Escape(unit)}', which a store without indexes accepts, must work with every index and with TrackAdded (I-2): {exception}");
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        var because = $"Records whose keys of {keys[0].Length} and {keys[1].Length} characters of '{Escape(unit)}' are the longest a store accepts";
        Check.Sequence(added.OrderBy(x => x.Value.Id, StringComparer.Ordinal), (await partition.Query().Where(x => x.City == "Ulm").ToListAsync()).OrderBy(x => x.Value.Id, StringComparer.Ordinal), $"{because}: City == Ulm, by the index.");
        Check.Sequence(added.AsEnumerable().Reverse(), await partition.Query().OrderByDescending(x => x.Score).ToListAsync(), $"{because}: by the descending index Score.");
        Check.Sequence(added.AsEnumerable().Reverse(), (await store.LatestAsync(10)).Items, $"{because}: LatestAsync of the store.");
        Check.Sequence(added.AsEnumerable().Reverse(), (await partition.LatestAsync(10)).Items, $"{because}: LatestAsync of the partition.");
        for (var i = 0; i < keys.Length; i++)
        {
            Check.Equal(added[i], await partition.FindByUniqueAsync("Email", $"M{i}@X"), $"{because}: by the unique index Email.");
            Check.Equal(added[i], await partition.FindByUniqueAsync("Badge", $"b{i}"), $"{because}: by the unique index Badge.");
            Check.Equal(added[i], await store.FindByUniqueAsync("Passport", $"p{i}"), $"{because}: by the global unique index Passport.");
        }

        await partition.ModifyAsync(keys[0], m => m with { City = "Bonn", Badge = "new", Passport = "new" });
        Check.Equal(true, await partition.DeleteAsync(keys[1]), $"{because}: DeleteAsync.");
        Check.Sequence([keys[0]], (await partition.Query().Where(x => x.City == "Bonn").ToListAsync()).Select(x => x.Value.Id), $"{because}: City == Bonn after ModifyAsync.");
        Check.Null(await store.FindByUniqueAsync("Passport", "p1"), $"{because}: the global value of the deleted record is free.");
        Check.Null(await partition.FindByUniqueAsync("Badge", "b0"), $"{because}: the old badge of the changed record is free.");
        Check.Sequence([keys[0]], (await partition.Query().OrderBy(x => x.City).ToListAsync()).Select(x => x.Value.Id), $"{because}: by the index City after the changes; no index row of the deleted record is left.");
    }

    // K-4, M-3: dates as keys

    [StorageFact]
    [Trait("Rule", "K-4")]
    [Trait("Rule", "M-3")]
    public async Task A_DateTime_key_means_its_instant_whatever_its_kind()
    {
        var store = Host<KeyTests.ById<DateTime>>(s => s.SinglePartition("all").Key(x => x.Id)).Store<KeyTests.ById<DateTime>>();
        var partition = store.In("all");
        var noon = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        var local = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Local);

        await store.AddAsync(new KeyTests.ById<DateTime>(DateTime.SpecifyKind(noon, DateTimeKind.Unspecified)));
        await store.AddAsync(new KeyTests.ById<DateTime>(local));

        Check.NotNull(await partition.GetAsync(Key.Of(noon)), "A record added with 12:00 of kind Unspecified, which is taken as UTC (M-3), is found by 12:00 UTC.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(new KeyTests.ById<DateTime>(noon)), "12:00 UTC is the key of the record added with 12:00 of kind Unspecified.");
        var read = Check.NotNull(await partition.GetAsync(Key.Of(local.ToUniversalTime())), "A record added with a local time is found by its instant in UTC.").Value.Id;
        Check.Equal((local.ToUniversalTime(), DateTimeKind.Utc), (read, read.Kind), "The key property of a record added with a local time reads as UTC (M-3).");
        Check.NotNull(await partition.GetAsync(Key.Of(read)), "The record is found by the key it reads with.");
        Check.NotNull(await partition.GetAsync(Key.Of(local)), "The record is found by the local time it was added with: the same instant.");
    }

    [StorageFact]
    [Trait("Rule", "K-4")]
    public async Task DateTimeOffset_keys_order_by_their_instant_whatever_their_offset()
    {
        var store = Host<KeyTests.ById<DateTimeOffset>>(s => s.SinglePartition("all").Key(x => x.Id)).Store<KeyTests.ById<DateTimeOffset>>();
        DateTimeOffset[] added =
        [
            new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero),
            new(2026, 3, 1, 12, 0, 0, TimeSpan.FromHours(5)),
            new(2026, 3, 1, 9, 30, 0, TimeSpan.FromHours(2)),
            new(2026, 2, 28, 22, 15, 0, TimeSpan.FromHours(-9)),
            new DateTimeOffset(2026, 3, 1, 7, 59, 59, TimeSpan.FromMinutes(-1)).AddTicks(9_999_999),
        ];
        foreach (var date in added)
        {
            await store.AddAsync(new KeyTests.ById<DateTimeOffset>(date));
        }

        DateTimeOffset[] inOrder =
        [
            new(2026, 3, 1, 7, 0, 0, TimeSpan.Zero),
            new(2026, 3, 1, 7, 15, 0, TimeSpan.Zero),
            new(2026, 3, 1, 7, 30, 0, TimeSpan.Zero),
            new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 1, 8, 0, 59, TimeSpan.Zero).AddTicks(9_999_999),
        ];
        Check.Sequence(
            inOrder.Select(x => x.UtcTicks),
            (await store.In("all").Query().ToListAsync()).Select(x => x.Value.Id.UtcTicks),
            "Keys at 07:00, 07:15, 07:30, 08:00 and 08:00:59.9999999 UTC, given at +05:00, -09:00 (the day before), +02:00, 00:00 and -00:01, order by their instant (K-4).");
        await Check.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(new KeyTests.ById<DateTimeOffset>(new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.FromHours(1)))), "09:00 at +01:00 is 08:00 UTC, the key of a record.");
    }

    // K-5, K-6

    [StorageFact]
    [Trait("Rule", "K-5")]
    [Trait("Rule", "K-2")]
    public async Task Keys_of_a_kind_that_start_with_a_tilde_are_records_like_any_other()
    {
        var host = Host(s => s.AddShop(Table));
        string[] keys = ["~", "~~", "~a", "~0", "a~"];
        foreach (var key in keys)
        {
            await host.Store<Order>().AddAsync(new Order("~c", key, $"o{key}"));
            await host.Store<Invoice>().AddAsync(new Invoice("~c", key, $"i{key}"));
        }

        Check.Sequence(keys.Order(StringComparer.Ordinal), (await host.Store<Order>().In("~c").Query().ToListAsync()).Select(x => x.Value.Number).Order(StringComparer.Ordinal), "Orders with keys that start with ~ in the partition ~c; invoices with the same keys are another kind (K-5).");
        Check.Equal(keys.Length, await host.Store<Invoice>().QueryAllPartitions().AllowScan().CountAsync(), "Invoices over all partitions; the partition ~c is not mistaken for a reserved one.");
        Check.Equal("o~~", (await host.Store<Order>().In("~c").FindByUniqueAsync("Reference", "o~~"))?.Value.Reference, "FindByUniqueAsync of the order with the key ~~.");
        Check.Sequence(["~", "~0"], (await host.Store<Order>().In("~c").Query().Where(x => x.Number == "~" || x.Number == "~0").ToListAsync()).Select(x => x.Value.Number).Order(StringComparer.Ordinal), "A condition on keys that start with ~.");
    }

    [StorageFact]
    [Trait("Rule", "K-6")]
    public async Task Encoded_keys_and_partitions_are_case_sensitive_too()
    {
        string[] keys = ["ä|x", "Ä|x", "a|x", "A|x", "ß~", "SS~", "ss~", "%2f", "%2F", "Ω/", "ω/"];
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var partition in new[] { "p/ü", "P/ü", "p/Ü" })
        {
            foreach (var key in keys)
            {
                await store.AddAsync(new Note(partition, key, $"{partition} {key}"));
            }
        }

        var part = store.In("P/ü");
        foreach (var key in keys)
        {
            Check.Equal($"P/ü {key}", (await part.GetAsync(key))?.Value.Text, $"GetAsync of '{key}' in partition 'P/ü'.");
        }

        Check.Sequence(["P/ü Ä|x", "P/ü ä|x", "P/ü a|x"], (await part.GetManyAsync(["Ä|x", "ä|x", "a|x", "Ä|X"])).Select(x => x.Value.Text), "GetManyAsync keeps the order of the keys; 'Ä|X' does not exist.");
        Check.Sequence(["Ä|x"], (await part.Query().Where(x => x.Id.StartsWith("Ä")).ToListAsync()).Select(x => x.Value.Id), "Id starts with 'Ä'.");
        Check.Sequence(["SS~"], (await part.Query().Where(x => x.Id == "SS~").ToListAsync()).Select(x => x.Value.Id), "Id == 'SS~'.");
        Check.Equal(keys.Length, await part.Query().Where(x => x.Folder == "P/ü").CountAsync(), "Folder == 'P/ü' within the partition.");
        Check.Equal(keys.Length, await store.QueryAllPartitions().AllowScan().Where(x => x.Folder == "p/Ü").CountAsync(), "Folder == 'p/Ü' over all partitions.");
    }

    private static string Escape(string text) => string.Concat(text.Select(c => char.IsControl(c) || char.IsSurrogate(c) || c > '\u007e' ? $"\\u{(int)c:x4}" : c.ToString()));
}

public sealed class KeyEdgeCaseTests_Fake() : KeyEdgeCaseTests(null);

public sealed class KeyEdgeCaseTests_FakeWithShortPages() : KeyEdgeCaseTests(FakePaging.ShortAndEmpty);
