namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC K: keys, their order, and what is reserved.</summary>
[Trait("Area", "Keys")]
public abstract class KeyTests(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>Texts that invite collisions in an encoding. None is whitespace only (K-1).</summary>
    private static readonly string[] Awkward =
    [
        "a", "A", "a b", " a", "a ", "a/b", "a%2Fb", "a%2fb", "a%252Fb", "a\\b", "a%5Cb", "a#b", "a?b", "a%b", "a%", "%", "%25", "a'b", "a''b", "a|b", "a||b", "|", "||",
        "~", "~a", "~~", "a~", "~0", "_", "a_b", "a_2Fb", "__", "-", ".", "..", "@", "+", "a+b", "=", "a=b", "a,b", "a;b", "a:b", "!", "a!b", "\"", "{a}", "a\nb", "a\r\nb", "a\tb", "a\0b",
        "ä", "ä", "ß", "ss", "ẞ", "😀", "😀😀", " a", "￮", "1", "01", "1.0", "-1", "true", "null", "x00", "0x2F", "$", "a$b", "€", "CON", "a\u007fb", "a\u0085b",
    ];

    public static TheoryData<string> InvalidText => ["", " ", "\t\r\n", " "];

    // K-1

    [StorageTheory, MemberData(nameof(InvalidText))]
    [Trait("Rule", "K-1")]
    public async Task Empty_and_whitespace_key_parts_are_rejected(string text)
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        var because = $"A key part '{text}' ({text.Length} whitespace characters) is an ArgumentException in ";

        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note("f", text)), because + "AddAsync as the key.");
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note(text, "k")), because + "AddAsync as the partition.");
        await Check.ThrowsAsync<ArgumentException>(() => store.UpsertAsync(new Note("f", text)), because + "UpsertAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").GetAsync(text), because + "GetAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").GetManyAsync(["k", text]), because + "GetManyAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").DeleteAsync(text), because + "DeleteAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").ModifyAsync(text, n => n), because + "ModifyAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In(text).GetAsync("k"), because + "In.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").BeginUnitOfWork().Delete<Note>(text).CommitAsync(), because + "a unit of work.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written.");
    }

    [StorageFact]
    [Trait("Rule", "K-1")]
    public async Task Null_key_parts_are_rejected()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();

        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note("f", null!)), "A null key property is an ArgumentException.");
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note(null!, "k")), "A null partition property is an ArgumentException.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").GetAsync(Key.Of([null!])), "A null key part is an ArgumentException.");
    }

    [StorageFact]
    [Trait("Rule", "K-1")]
    public async Task Keys_with_the_wrong_number_or_type_of_parts_are_rejected()
    {
        var bookings = Host<Booking>(s => s.Partition(x => x.Room).Key(x => x.Day, x => x.Slot)).Store<Booking>();
        var day = new DateOnly(2026, 1, 1);

        await Check.ThrowsAsync<ArgumentException>(() => bookings.In("r").GetAsync(Key.Of(day)), "The key has two parts, one was given.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In("r").GetAsync(Key.Of(day, 1, 2)), "The key has two parts, three were given.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In("r").GetAsync(default), "default(Key) has no parts.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In(default).GetAsync(Key.Of(day, 1)), "default(Key) has no parts, the partition has one.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In(Key.Of("r", "s")).GetAsync(Key.Of(day, 1)), "The partition has one part, two were given.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In("r").GetAsync(Key.Of(1, day)), "The parts are in the wrong order.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In("r").GetAsync(Key.Of(day, "1")), "A string does not fit an int.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In(5).GetAsync(Key.Of(day, 1)), "An int does not fit the string partition.");
        await Check.ThrowsAsync<ArgumentException>(() => bookings.In(Guid.Empty).GetAsync(Key.Of(day, 1)), "A Guid does not fit the string partition.");
    }

    [StorageFact]
    [Trait("Rule", "K-1")]
    public async Task An_int_is_accepted_for_a_long_key()
    {
        var store = Host<ById<long>>(s => s.SinglePartition("all").Key(x => x.Id)).Store<ById<long>>();
        var added = await store.AddAsync(new ById<long>(-7));

        Check.Equal(added, await store.In("all").GetAsync(-7), "GetAsync with an int for the long key -7.");
    }

    [StorageFact]
    [Trait("Rule", "K-1")]
    public async Task A_key_over_1024_characters_is_rejected()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();

        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note("f", new string('k', 1025))), "A key of 1,025 characters.");
        await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Note(new string('p', 1025), "k")), "A partition of 1,025 characters.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("f").GetAsync(new string('k', 1025)), "GetAsync with a key of 1,025 characters.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing may be written.");
    }

    [StorageFact]
    [Trait("Rule", "K-1")]
    [Trait("Rule", "K-3")]
    public async Task Keys_of_exactly_1024_plain_characters_work()
    {
        // Azurite allows keys of 512 characters only, the service 1,024.
        var length = Env is FakeEnvironment ? 1024 : 512;
        var (partition, key) = (new string('p', length), new string('k', length - 1));
        var store = Host<Note>(Note.Declare).Store<Note>();

        var one = await store.AddAsync(new Note(partition, key + "1", "one"));
        await store.AddAsync(new Note(partition, key + "2", "two"));

        Check.NotNull(await Raw.GetRowAsync(Table, partition, key + "1"), $"Partition and key of {length} letters each are stored verbatim (K-3), so they are within the limit and the row has exactly these keys.");
        Check.Equal("two", (await store.In(partition).GetAsync(key + "2"))?.Value.Text, "GetAsync of the second of two keys that differ in the last character only.");
        Check.Sequence(["one", "two"], (await store.In(partition).Query().ToListAsync()).Select(x => x.Value.Text), "Both records of the partition.");
        Check.Sequence(["two"], (await store.In(partition).Query().Where(x => x.Id == key + "2").ToListAsync()).Select(x => x.Value.Text), "A condition on the long key.");
        await store.ReplaceAsync(one.Value with { Text = "changed" }, one.ETag);
        Check.Equal(true, await store.In(partition).DeleteAsync(key + "2"), "DeleteAsync of the second record.");
        Check.Sequence(["changed"], (await store.QueryAllPartitions().AllowScan().ToListAsync()).Select(x => x.Value.Text), "Records left after replacing one and deleting the other.");
    }

    // K-2, K-6

    [StorageFact]
    [Trait("Rule", "K-2")]
    public async Task Any_text_works_as_a_key_and_no_two_collide()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var text in Awkward)
        {
            var exception = await Check.Capture(() => store.AddAsync(new Note("f", text, $"text of {text}")));
            Check.Null(exception, $"Adding a record with the key '{Escape(text)}' next to the others; a DuplicateKeyException means that two keys collide.");
        }

        foreach (var text in Awkward)
        {
            Check.Equal(new Note("f", text, $"text of {text}"), (await store.In("f").GetAsync(text))?.Value, $"Record with the key '{Escape(text)}'.");
        }

        Check.Sequence(Awkward.Order(StringComparer.Ordinal), (await store.In("f").Query().ToListAsync()).Select(n => n.Value.Id).Order(StringComparer.Ordinal), "All records are in the partition.");
    }

    [StorageFact]
    [Trait("Rule", "K-2")]
    public async Task Any_text_works_as_a_partition_and_no_two_collide()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var text in Awkward)
        {
            var exception = await Check.Capture(() => store.AddAsync(new Note(text, "k")));
            Check.Null(exception, $"Adding a record to the partition '{Escape(text)}' next to the others; a DuplicateKeyException means that two partitions collide.");
        }

        foreach (var text in Awkward)
        {
            Check.Sequence([text], (await store.In(text).Query().ToListAsync()).Select(n => n.Value.Folder), $"Records in the partition '{Escape(text)}'.");
        }

        Check.Equal(Awkward.Length, await store.QueryAllPartitions().AllowScan().CountAsync(), "Partitions with awkward names, like '~a', are not mistaken for reserved ones.");
    }

    [StorageFact]
    [Trait("Rule", "K-2")]
    public async Task Parts_of_different_keys_do_not_run_together()
    {
        string[] parts = ["a", "b", "ab", "a|b", "b|c", "|", "a|", "|b", "a%7Cb", "~", "a~", "a!", "!b", "a b", "a-", "-b", "a_", "_b", "a.b", "c"];
        var pairs = parts.SelectMany(a => parts.Select(b => (a, b))).ToArray();
        var store = Host<Pair>(s => s.SinglePartition("all").Key(x => x.A, x => x.B)).Store<Pair>();
        foreach (var chunk in pairs.Chunk(100))
        {
            var unit = store.In("all").BeginUnitOfWork();
            foreach (var (a, b) in chunk)
            {
                unit.Upsert(new Pair(a, b));
            }

            await unit.CommitAsync();
        }

        var read = (await store.In("all").Query().ToListAsync()).Select(p => (p.Value.A, p.Value.B));

        Check.Sequence(pairs.Order(), read.Order(), "Every combination of two parts must be a record of its own, e.g. (a|b, c) and (a, b|c).");
        Check.Equal(new Pair("a|b", "c"), (await store.In("all").GetAsync(Key.Of("a|b", "c")))?.Value, "Key (a|b, c).");
        Check.Equal(new Pair("a", "b|c"), (await store.In("all").GetAsync(Key.Of("a", "b|c")))?.Value, "Key (a, b|c).");
    }

    [StorageFact]
    [Trait("Rule", "K-2")]
    public async Task Partitions_of_several_parts_do_not_run_together()
    {
        var store = Host<Pair>(s => s.Partition(x => x.A, x => x.B).Key(x => x.C)).Store<Pair>();
        await store.AddAsync(new Pair("a|b", "c"));
        await store.AddAsync(new Pair("a", "b|c"));

        Check.Sequence([new Pair("a|b", "c")], (await store.In(Key.Of("a|b", "c")).Query().ToListAsync()).Select(p => p.Value), "Partition (a|b, c).");
        Check.Sequence([new Pair("a", "b|c")], (await store.In(Key.Of("a", "b|c")).Query().ToListAsync()).Select(p => p.Value), "Partition (a, b|c).");
    }

    [StorageFact]
    [Trait("Rule", "K-6")]
    public async Task String_keys_are_case_sensitive()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await store.AddAsync(new Note("f", "key", "lower"));
        await store.AddAsync(new Note("f", "KEY", "upper"));
        await store.AddAsync(new Note("F", "key", "other partition"));

        Check.Equal("lower", (await store.In("f").GetAsync("key"))?.Value.Text, "Key 'key'.");
        Check.Equal("upper", (await store.In("f").GetAsync("KEY"))?.Value.Text, "Key 'KEY'.");
        Check.Null(await store.In("f").GetAsync("Key"), "Key 'Key' does not exist.");
        Check.Equal("other partition", (await store.In("F").GetAsync("key"))?.Value.Text, "Partition 'F'.");
    }

    // K-3

    [StorageTheory]
    [InlineData("abc", "XYZ")]
    [InlineData("user@example.com", "2026-01-01_a.b-c")]
    [InlineData("-", ".")]
    [InlineData("_", "007")]
    [Trait("Rule", "K-3")]
    public async Task Simple_text_keys_are_stored_verbatim(string partition, string key)
    {
        var added = await Host<Note>(Note.Declare).Store<Note>().AddAsync(new Note(partition, key, "x"));

        var row = Check.NotNull(await Raw.GetRowAsync(Table, partition, key), $"The row must have PartitionKey '{partition}' and RowKey '{key}'.");
        Check.Equal(added.ETag, row.ETag, "ETag of the record and of its row.");
    }

    [StorageFact]
    [Trait("Rule", "K-3")]
    public async Task Rows_from_before_the_library_are_adopted()
    {
        await WriteRawAsync("user@example.com", "note-1", ("Text", "old"), ("Count", 3), ("Legacy", true));
        var store = Host<Note>(Note.Declare).Store<Note>();

        var read = Check.NotNull(await store.In("user@example.com").GetAsync("note-1"), "The row exists under its verbatim key.");

        Check.Equal(new Note("user@example.com", "note-1", "old", 3), read.Value, "A row without the columns Folder and Id.");
        Check.Sequence([read], await store.In("user@example.com").Query().ToListAsync(), "It shows up in queries too.");
        await store.ReplaceAsync(read.Value with { Count = 4 }, read.ETag);
        Check.Equal(4, (await store.In("user@example.com").GetAsync("note-1"))?.Value.Count, "It can be replaced.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(read.Value), "Its key is taken.");
    }

    // K-4

    [StorageFact]
    [Trait("Rule", "K-4")]
    public async Task Records_order_by_the_value_of_their_key()
    {
        await OrdersAsync([int.MinValue, -1000, -999, -10, -9, -1, 0, 1, 9, 10, 99, 100, 1000, int.MaxValue]);
        await OrdersAsync([long.MinValue, int.MinValue - 1L, -10, -9, -1, 0, 1, 9, 10, int.MaxValue + 1L, long.MaxValue]);
        await OrdersAsync([false, true]);
        await OrdersAsync([DateOnly.MinValue, new DateOnly(999, 12, 31), new DateOnly(1600, 1, 1), new DateOnly(2025, 12, 31), new DateOnly(2026, 1, 1), DateOnly.MaxValue]);
        var utc = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await OrdersAsync([utc, utc.AddTicks(1), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)]);
        await OrdersAsync([new DateTimeOffset(utc), Start.AddTicks(-1), Start, Start.AddSeconds(1), DateTimeOffset.MaxValue]);
        await OrdersAsync([Status.Archived, Status.Closed, Status.Open]);
        await OrdersAsync(["-", "-a", ".", "0", "00", "1", "10", "2", "@", "A", "A-", "AA", "B", "_", "a", "a-", "a.", "a1", "aa", "b"]);

        async Task OrdersAsync<T>(T[] inOrder)
        {
            var store = Host<ById<T>>(b => b.SinglePartition(typeof(T).Name).Key(x => x.Id)).Store<ById<T>>();
            var shuffled = inOrder.ToArray();
            new Random(7).Shuffle(shuffled);
            foreach (var id in shuffled)
            {
                await store.AddAsync(new ById<T>(id));
            }

            var partition = store.In(typeof(T).Name);
            Check.Sequence(inOrder, (await partition.Query().ToListAsync()).Select(r => r.Value.Id), $"Order of keys of type {typeof(T).Name}.");
            foreach (var id in inOrder)
            {
                Check.NotNull(await partition.GetAsync(Key.Of(id!)), $"Record with the {typeof(T).Name} key {id}.");
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "K-4")]
    public async Task Keys_of_several_parts_order_by_the_first_part_then_the_next()
    {
        string[] names = ["-", "a", "a-", "a-a", "a.", "a0", "aa", "b"];
        int[] numbers = [-100, -1, 0, 5, 50];
        var expected = names.SelectMany(n => numbers.SelectMany(i => names.Select(m => new Triple(n, i, m)))).ToArray();
        var shuffled = expected.ToArray();
        new Random(7).Shuffle(shuffled);
        var store = Host<Triple>(s => s.SinglePartition("all").Key(x => x.A, x => x.N, x => x.B)).Store<Triple>();
        foreach (var chunk in shuffled.Chunk(100))
        {
            var unit = store.In("all").BeginUnitOfWork();
            foreach (var triple in chunk)
            {
                unit.Add(triple);
            }

            await unit.CommitAsync();
        }

        Check.Sequence(expected, (await store.In("all").Query().ToListAsync()).Select(t => t.Value), "Keys (string, int, string) order part by part; a shorter text comes before a longer one that starts with it.");
    }

    [StorageFact]
    [Trait("Rule", "K-4")]
    public async Task The_same_instant_is_the_same_key()
    {
        var store = Host<ById<DateTimeOffset>>(s => s.SinglePartition("all").Key(x => x.Id)).Store<ById<DateTimeOffset>>();
        var local = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(2));
        await store.AddAsync(new ById<DateTimeOffset>(local));

        Check.NotNull(await store.In("all").GetAsync(Key.Of(local)), "The record is found with the value it was added with.");
        Check.NotNull(await store.In("all").GetAsync(Key.Of(local.ToUniversalTime())), "Dates are keys by value, so the same instant in UTC finds it too.");
    }

    // K-5

    [StorageFact]
    [Trait("Rule", "K-5")]
    public async Task Kinds_in_one_table_do_not_see_each_other()
    {
        var host = Host(s => s.AddShop(Table));
        var order = await host.Store<Order>().AddAsync(new Order("c", "o1", "ref"));
        var invoice = await host.Store<Invoice>().AddAsync(new Invoice("c", "i1", "ref"));

        Check.Sequence([order], await host.Store<Order>().In("c").Query().ToListAsync(), "Orders of the partition.");
        Check.Sequence([invoice], await host.Store<Invoice>().In("c").Query().ToListAsync(), "Invoices of the partition.");
        Check.Sequence([order], await host.Store<Order>().QueryAllPartitions().AllowScan().ToListAsync(), "All orders.");
        Check.Sequence([invoice], await host.Store<Invoice>().QueryAllPartitions().AllowScan().ToListAsync(), "All invoices.");
        Check.Null(await host.Store<Order>().In("c").GetAsync("i1"), "The key of an invoice is no order.");
        Check.Null(await host.Store<Invoice>().In("c").GetAsync("o1"), "The key of an order is no invoice.");
        Check.Sequence([order], await host.Store<Order>().In("c").GetManyAsync(["i1", "o1"]), "GetManyAsync of orders.");
        Check.Equal(order, await host.Store<Order>().In("c").FindByUniqueAsync("Reference", "ref"), "Both kinds have an index Reference with the same value; it is unique per kind.");
        Check.Equal(invoice, await host.Store<Invoice>().In("c").FindByUniqueAsync("Reference", "ref"), "Both kinds have an index Reference with the same value.");
    }

    [StorageFact]
    [Trait("Rule", "K-5")]
    public async Task Index_rows_and_rows_with_reserved_keys_are_never_results()
    {
        var store = Host<Member>(Member.Declare).Store<Member>();
        var member = await store.AddAsync(new Member("t", "a") { City = "Ulm", Score = 1, Email = "a@x", Badge = "1", Passport = "P" });
        await WriteRawAsync("t", "~something", ("Id", "x"), ("Team", "t"), ("City", "Ulm"), ("Badge", "2"));
        await WriteRawAsync("t", "~", ("Id", "y"), ("Team", "t"), ("City", "Ulm"));

        Check.Sequence([member], await store.In("t").Query().ToListAsync(), "A partition query.");
        Check.Sequence([member], await store.QueryAllPartitions().AllowScan().ToListAsync(), "A table scan; claims of the global index are in partitions of their own.");
        Check.Equal(1, await store.In("t").Query().CountAsync(), "CountAsync.");
        Check.Sequence([member], (await store.In("t").Query().PageAsync(10)).Items, "PageAsync.");
        Check.Sequence([member], await store.In("t").Query().Where(x => x.Visits == 0).ToListAsync(), "A condition without an index.");
        Check.Sequence([member], await store.In("t").Query().Where(x => x.Id != "q").ToListAsync(), "A condition on the key.");
    }

    private static string Escape(string text) => string.Concat(text.Select(c => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString()));

    public sealed record ById<T>(T Id);

    public sealed record Pair(string A, string B, string C = "c");

    public sealed record Triple(string A, int N, string B);
}

public sealed class KeyTests_Fake() : KeyTests(new FakeEnvironment());

public sealed class KeyTests_FakeWithShortPages() : KeyTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class KeyTests_Azurite() : KeyTests(new AzuriteEnvironment());
